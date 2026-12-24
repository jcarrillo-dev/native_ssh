using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Win32.SafeHandles;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Buffers
{
    // Puesta a cero verificable de los seis búferes de edición y escritura:
    // - TextoBorrable.Dispose en el pool de arrays fijados (PoolFijado), mirado al devolver;
    // - ExtraerArchivoEntreMarcadores y LeerArchivoDeLaLectura en el pool de arrays fijados (PoolFijado), mirado al devolver;
    // - bytesLeidos y bytesModificados en ssh_replace_file_content, y bytesUtf8 en ssh_write_file,
    //   alojados en el LOH (>= 96 KiB) y comprobados leyendo /proc/self/mem sin coincidencias con la propia aguja.
    public sealed class BorradoEscrituraYReemplazoTests
    {
        private const int BytesLoh = 96 * 1024;
        private const int BloqueLecturaMemoria = 1 << 20;

        [SupportedOSPlatform("linux")]
        private static int ContarSecuenciaContiguaEnMemoriaPropia(ReadOnlySpan<byte> mitad1, ReadOnlySpan<byte> mitad2)
        {
            int pid = Environment.ProcessId;
            int totalAguja = mitad1.Length + mitad2.Length;
            byte[] bufer = new byte[BloqueLecturaMemoria + totalAguja];
            int apariciones = 0;
            using FileStream memoria = new($"/proc/{pid}/mem", FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, useAsync: false);
            foreach (string linea in File.ReadAllLines($"/proc/{pid}/maps"))
            {
                string[] partes = linea.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                string region = partes.Length > 5 ? partes[5] : "[anon]";
                if (!partes[1].StartsWith("rw", StringComparison.Ordinal) || region.StartsWith("[vvar", StringComparison.Ordinal) || region.StartsWith("[vsyscall", StringComparison.Ordinal))
                    continue;

                string[] rango = partes[0].Split('-');
                long inicio = long.Parse(rango[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                long fin = long.Parse(rango[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                for (long posicion = inicio; posicion < fin; posicion += BloqueLecturaMemoria)
                {
                    int pedir = (int)Math.Min(BloqueLecturaMemoria + totalAguja, fin - posicion);
                    int leidos;
                    try
                    {
                        memoria.Position = posicion;
                        leidos = memoria.Read(bufer, 0, pedir);
                    }
                    catch (IOException)
                    {
                        break;
                    }

                    ReadOnlySpan<byte> vista = bufer.AsSpan(0, leidos);
                    int desde = 0;
                    int indice;
                    while ((indice = vista[desde..].IndexOf(mitad1)) >= 0)
                    {
                        int absoluto = desde + indice;
                        if (absoluto < BloqueLecturaMemoria && absoluto + totalAguja <= leidos && vista.Slice(absoluto + mitad1.Length, mitad2.Length).SequenceEqual(mitad2))
                            apariciones++;
                        desde = absoluto + 1;
                    }

                    if (leidos < pedir)
                        break;
                }
            }

            CryptographicOperations.ZeroMemory(bufer);
            return apariciones;
        }

        private static RespuestaFalsa ResponderEscrituraExitosa(string comando)
        {
            const string Asignacion = "\nmarca=";
            int posicion = comando.IndexOf(Asignacion, StringComparison.Ordinal) + Asignacion.Length;
            string marca = $"__NS_W_{comando[posicion..(posicion + 32)]}__ ";
            return new($"{marca}fase colocando\n{marca}fase colocado\n{marca}limpio colocado - - - - 23\n", 0);
        }

        private static RespuestaFalsa ResponderLecturaBase64(string comando, string base64, int longitudBytes)
        {
            int posicion = comando.IndexOf("INICIO ", StringComparison.Ordinal) + "INICIO ".Length;
            string id = comando[posicion..(posicion + 32)];
            return new($"__NS_B64_INICIO_{id}__\n{base64}\n__NS_B64_FIN_{id}__ {longitudBytes}\n", 0);
        }

        private static void BorrarDatosRecibidosDelFalso(FabricaFalsa fabrica)
        {
            if (fabrica.Ultima?.CanalActual is not { } canal)
                return;

            while (canal.DatosRecibidos.TryDequeue(out byte[]? recibido))
                CryptographicOperations.ZeroMemory(recibido);
        }

        [Fact]
        public void TextoBorrable_Dispose_PoneACeroElTramoAntesDeDevolverAlPool()
        {
            // Arrange
            const int Longitud = 4000;

            // Act
            List<(int Longitud, bool IsACero, bool IsFijado)> devueltos = DevolucionesPoolFijado.CapturarCaracteresDetallado(() =>
            {
                using TextoBorrable texto = new(Longitud);
                texto.Span.Fill('S');
            });

            // Assert
            _ = devueltos.Should().Equal([(4096, true, true)], "TextoBorrable alquila un array fijado de PoolFijado y lo devuelve a cero");
        }

        [Fact]
        public void ExtraerArchivoEntreMarcadores_AlTerminar_PoneACeroElBuferBase64DelPool()
        {
            // Arrange: 180 bytes -> 240 caracteres de base64 + '\n' = 241 bytes: el búfer del base64 es el array fijado de 1 KiB
            // del pool (PoolFijado), el menor que da.
            byte[] original = new byte[180];
            original.AsSpan().Fill((byte)'M');
            string idMarcas = "0123456789abcdef0123456789abcdef";
            string textoSalida = $"__NS_B64_INICIO_{idMarcas}__\n{Convert.ToBase64String(original)}\n__NS_B64_FIN_{idMarcas}__ {original.Length}\n";
            byte[] salidaBytes = Encoding.ASCII.GetBytes(textoSalida);
            byte[]? extraido = null;

            // Act
            List<(int Longitud, bool IsACero)> devueltos = DevolucionesPoolFijado.Capturar(() => extraido = HerramientasSsh.ExtraerArchivoEntreMarcadores(salidaBytes, idMarcas, "/tmp/z3.txt"));
            int longitudExtraida = extraido!.Length;
            CryptographicOperations.ZeroMemory(extraido);

            // Assert
            _ = longitudExtraida.Should().Be(original.Length);
            _ = devueltos.Should().Equal([(1024, true)], "el base64 extraído entre marcadores vuelve a cero al pool de arrays fijados");
        }

        [Fact]
        public async Task LeerArchivoDeLaLectura_AlTerminar_PoneACeroElBuferDeSalidaDelPool()
        {
            // Arrange: contenido pequeño (30 B -> 41 B entre marcadores, array de 1 KiB) dentro de una salida de ~1650 B (array de
            // 2 KiB), para que el búfer de ExtraerArchivoEntreMarcadores y el de LeerArchivoDeLaLectura se distingan por su tamaño.
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(_ => new RespuestaFalsa("ok\n", 0));
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);
            MethodInfo metodo = typeof(HerramientasSsh).GetMethod("LeerArchivoDeLaLectura", BindingFlags.Instance | BindingFlags.NonPublic)!;

            byte[] contenido = Encoding.UTF8.GetBytes("secreto_corto_en_lectura_z4!!\n");
            string idMarcas = "fedcba9876543210fedcba9876543210";
            string prefacio = new string('p', 1520) + "\n";
            byte[] salidaCompleta = Encoding.ASCII.GetBytes($"{prefacio}__NS_B64_INICIO_{idMarcas}__\n{Convert.ToBase64String(contenido)}\n__NS_B64_FIN_{idMarcas}__ {contenido.Length}\n");
            int longitudSalida = salidaCompleta.Length;

            _ = DestinoSsh.TryParse("servidor", "ana", out DestinoSsh destino);
            Peticion peticion = new(destino, "true", TimeSpan.FromSeconds(10), opciones.MaxBytesSalidaPorPeticion, TimeProvider.System);
            peticion.Salida.Escribir(salidaCompleta);
            CryptographicOperations.ZeroMemory(salidaCompleta);

            // Act
            List<(int Longitud, bool IsACero)> devueltos;
            try
            {
                byte[]? leido = null;
                devueltos = DevolucionesPoolFijado.Capturar(() => leido = (byte[])metodo.Invoke(herramientas, [peticion, idMarcas, "/tmp/z4.txt", null])!);
                CryptographicOperations.ZeroMemory(leido);
            }
            finally
            {
                peticion.Salida.Liberar();
            }

            // Assert: primero el búfer del base64 (1 KiB) y después el de la salida leída (2 KiB), los dos a cero.
            _ = longitudSalida.Should().BeInRange(1025, 2048);
            _ = devueltos.Should().Equal([(1024, true), (2048, true)], "LeerArchivoDeLaLectura devuelve a cero al pool de arrays fijados el búfer de la salida leída");
        }

        [SupportedOSPlatform("linux")]
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public async Task ReemplazarContenidoArchivoAsync_PoneACeroBytesLeidosEnLoh()
        {
            // Arrange: la secuencia UTF-8 mitad1+mitad2 lleva '€€€' (no coincide con UTF-16) e incluye '_CORTAR_' en medio en
            // bytesLeidos; al reemplazar 'CORTAR' por 'SEPARADO', deja de ser contigua en bytesModificados, así que solo existió
            // contigua en bytesLeidos (LOH, 96 KiB).
            byte[] mitad1 = "€€€_CANARIO_Z1_LEIDOS_A_CORT"u8.ToArray();
            byte[] mitad2 = "AR_CANARIO_Z1_LEIDOS_B_8811€€€"u8.ToArray();
            byte[] temporal = new byte[BytesLoh];
            temporal.AsSpan().Fill((byte)'a');
            temporal[BytesLoh - 1] = (byte)'\n';
            mitad1.CopyTo(temporal.AsSpan(4096));
            mitad2.CopyTo(temporal.AsSpan(4096 + mitad1.Length));
            string base64Original = Convert.ToBase64String(temporal);
            int longitudOriginal = temporal.Length;
            CryptographicOperations.ZeroMemory(temporal);

            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(comando =>
                comando.Contains("cat -- \"$ruta\" | base64", StringComparison.Ordinal)
                    ? ResponderLecturaBase64(comando, base64Original, longitudOriginal)
                    : comando.Contains("base64 -d", StringComparison.Ordinal)
                        ? ResponderEscrituraExitosa(comando)
                        : new RespuestaFalsa("ok\n", 0),
                tamanoTrozo: 65536);
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);

            // Act
            _ = await herramientas.ReemplazarContenidoArchivoAsync("servidor", "/tmp/z1_loh.txt", "CORTAR", "SEPARADO");
            BorrarDatosRecibidosDelFalso(fabrica);

            // Assert
            int restos = ContarSecuenciaContiguaEnMemoriaPropia(mitad1, mitad2);
            _ = restos.Should().Be(0, "bytesLeidos se pone a cero en el finally de ReemplazarContenidoArchivoAsync");
        }

        [SupportedOSPlatform("linux")]
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public async Task ReemplazarContenidoArchivoAsync_PoneACeroBytesModificadosEnLoh()
        {
            // Arrange: en el original mitad1 y mitad2 están separadas por 'QUITAR_'; tras reemplazar 'QUITAR_' por vacío, solo
            // quedan contiguas en bytesModificados (UTF-8 en LOH, 96 KiB).
            byte[] mitad1 = "€€€_CANARIO_Z2_MODIFICADOS_A_"u8.ToArray();
            byte[] mitad2 = "CANARIO_Z2_MODIFICADOS_B_7722€€€"u8.ToArray();
            byte[] separador = "QUITAR_"u8.ToArray();
            byte[] temporal = new byte[BytesLoh];
            temporal.AsSpan().Fill((byte)'b');
            temporal[BytesLoh - 1] = (byte)'\n';
            mitad1.CopyTo(temporal.AsSpan(8192));
            separador.CopyTo(temporal.AsSpan(8192 + mitad1.Length));
            mitad2.CopyTo(temporal.AsSpan(8192 + mitad1.Length + separador.Length));
            string base64Original = Convert.ToBase64String(temporal);
            int longitudOriginal = temporal.Length;
            CryptographicOperations.ZeroMemory(temporal);

            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(comando =>
                comando.Contains("cat -- \"$ruta\" | base64", StringComparison.Ordinal)
                    ? ResponderLecturaBase64(comando, base64Original, longitudOriginal)
                    : comando.Contains("base64 -d", StringComparison.Ordinal)
                        ? ResponderEscrituraExitosa(comando)
                        : new RespuestaFalsa("ok\n", 0),
                tamanoTrozo: 65536);
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);

            // Act
            _ = await herramientas.ReemplazarContenidoArchivoAsync("servidor", "/tmp/z2_loh.txt", "QUITAR_", string.Empty);
            BorrarDatosRecibidosDelFalso(fabrica);

            // Assert
            int restos = ContarSecuenciaContiguaEnMemoriaPropia(mitad1, mitad2);
            _ = restos.Should().Be(0, "bytesModificados se pone a cero en el finally de ReemplazarContenidoArchivoAsync");
        }

        [SupportedOSPlatform("linux")]
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public async Task EscribirArchivoAsync_PoneACeroBytesUtf8EnLoh()
        {
            // Arrange: el string de entrada vive en UTF-16; la secuencia UTF-8 de '€€€...' (>= 96 KiB -> LOH) solo se materializa
            // en bytesUtf8 dentro de EscribirArchivoAsync (y temporalmente en DatosRecibidos del falso, que limpiamos antes de medir).
            const string ParteA = "€€€_CANARIO_Z5_ESCRITURA_UTF8_A_";
            const string ParteB = "CANARIO_Z5_ESCRITURA_UTF8_B_6633€€€";
            byte[] mitad1 = Encoding.UTF8.GetBytes(ParteA);
            byte[] mitad2 = Encoding.UTF8.GetBytes(ParteB);
            string contenido = new string('c', 4096) + ParteA + ParteB + new string('c', BytesLoh) + "\n";

            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(comando =>
                comando.Contains("base64 -d", StringComparison.Ordinal)
                    ? ResponderEscrituraExitosa(comando)
                    : new RespuestaFalsa("ok\n", 0),
                tamanoTrozo: 65536);
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);

            // Act
            _ = await herramientas.EscribirArchivoAsync("servidor", "/tmp/z5_loh.txt", contenido, overwrite: true);
            BorrarDatosRecibidosDelFalso(fabrica);

            // Assert
            int restos = ContarSecuenciaContiguaEnMemoriaPropia(mitad1, mitad2);
            _ = restos.Should().Be(0, "bytesUtf8 se pone a cero en el finally de EscribirArchivoAsync");
        }

        [SupportedOSPlatform("linux")]
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public void ExtraerArchivoEntreMarcadores_ConBase64InvalidoTrasPrefijo_PoneACeroBytesEnLoh()
        {
            // Arrange: prefijo de 96 KiB (múltiplo de 3 -> sin '=' intermedio) seguido de '==AA' (caracteres del alfabeto base64,
            // así que pasa ContainsAnyExcept y Base64.DecodeFromUtf8 decodifica el prefijo en 'bytes' del LOH antes de devolver InvalidData).
            byte[] mitad1 = "€€€_CANARIO_Z6_B64INVALIDO_A_"u8.ToArray();
            byte[] mitad2 = "CANARIO_Z6_B64INVALIDO_B_5544€€€"u8.ToArray();
            byte[] temporal = new byte[BytesLoh];
            temporal.AsSpan().Fill((byte)'d');
            mitad1.CopyTo(temporal.AsSpan(4096));
            mitad2.CopyTo(temporal.AsSpan(4096 + mitad1.Length));
            string prefijoBase64 = Convert.ToBase64String(temporal);
            CryptographicOperations.ZeroMemory(temporal);

            string idMarcas = "11223344556677889900aabbccddeeff";
            byte[] salidaBytes = Encoding.ASCII.GetBytes($"__NS_B64_INICIO_{idMarcas}__\n{prefijoBase64}==AA\n__NS_B64_FIN_{idMarcas}__ {BytesLoh}\n");

            // Act
            Exception? capturada = Record.Exception(() => _ = HerramientasSsh.ExtraerArchivoEntreMarcadores(salidaBytes, idMarcas, "/tmp/z6_inv.txt"));
            CryptographicOperations.ZeroMemory(salidaBytes);

            // Assert
            _ = capturada.Should().BeOfType<NativeSshException>()
                .Which.Message.Should().Contain("no devolvió base64 válido");
            int restos = ContarSecuenciaContiguaEnMemoriaPropia(mitad1, mitad2);
            _ = restos.Should().Be(0, "el array bytes decodificado parcialmente se pone a cero cuando DecodeFromUtf8 no termina en Done");
        }

        [SupportedOSPlatform("linux")]
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public void ExtraerArchivoEntreMarcadores_ConRellenoBase64_PoneACeroBytesSobredimensionadoEnLoh()
        {
            // Arrange: BytesLoh + 1 no es múltiplo de 3, por lo que el base64 termina en '==' y GetMaxDecodedFromUtf8Length reserva
            // BytesLoh + 3 bytes en el LOH mientras DecodeFromUtf8 escribe BytesLoh + 1: entra en 'escritos != bytes.Length',
            // copia a 'justo' y pone a cero el 'bytes' sobredimensionado original.
            byte[] mitad1 = "€€€_CANARIO_Z7_RELLENO_B64_A_"u8.ToArray();
            byte[] mitad2 = "CANARIO_Z7_RELLENO_B64_B_4455€€€"u8.ToArray();
            int longitudReal = BytesLoh + 1;
            byte[] temporal = new byte[longitudReal];
            temporal.AsSpan().Fill((byte)'e');
            mitad1.CopyTo(temporal.AsSpan(4096));
            mitad2.CopyTo(temporal.AsSpan(4096 + mitad1.Length));
            string base64ConRelleno = Convert.ToBase64String(temporal);
            CryptographicOperations.ZeroMemory(temporal);

            string idMarcas = "ffeeddccbbaa00998877665544332211";
            byte[] salidaBytes = Encoding.ASCII.GetBytes($"__NS_B64_INICIO_{idMarcas}__\n{base64ConRelleno}\n__NS_B64_FIN_{idMarcas}__ {longitudReal}\n");

            // Act
            byte[] extraido = HerramientasSsh.ExtraerArchivoEntreMarcadores(salidaBytes, idMarcas, "/tmp/z7_pad.txt");
            int longitudExtraida = extraido.Length;
            CryptographicOperations.ZeroMemory(extraido);
            CryptographicOperations.ZeroMemory(salidaBytes);

            // Assert
            _ = longitudExtraida.Should().Be(longitudReal);
            int restos = ContarSecuenciaContiguaEnMemoriaPropia(mitad1, mitad2);
            _ = restos.Should().Be(0, "el array bytes sobredimensionado se pone a cero tras copiar los bytes reales a justo");
        }

        [SupportedOSPlatform("linux")]
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public void ExtraerArchivoEntreMarcadores_ConTamanoDistintoDeStat_PoneACeroBytesEnLoh()
        {
            // Arrange: BytesLoh es múltiplo exacto de 3 (escritos == bytes.Length, así que no entra en :474), pero el marcador
            // final anuncia BytesLoh + 5 bytes: entra en 'bytes.LongLength != tamanoEsperado' (:481) y pone a cero 'bytes'.
            byte[] mitad1 = "€€€_CANARIO_Z8_TAMANO_STAT_A_"u8.ToArray();
            byte[] mitad2 = "CANARIO_Z8_TAMANO_STAT_B_3366€€€"u8.ToArray();
            byte[] temporal = new byte[BytesLoh];
            temporal.AsSpan().Fill((byte)'f');
            mitad1.CopyTo(temporal.AsSpan(4096));
            mitad2.CopyTo(temporal.AsSpan(4096 + mitad1.Length));
            string base64Exacto = Convert.ToBase64String(temporal);
            CryptographicOperations.ZeroMemory(temporal);

            string idMarcas = "abcdef0123456789abcdef0123456789";
            byte[] salidaBytes = Encoding.ASCII.GetBytes($"__NS_B64_INICIO_{idMarcas}__\n{base64Exacto}\n__NS_B64_FIN_{idMarcas}__ {BytesLoh + 5}\n");

            // Act
            Exception? capturada = Record.Exception(() => _ = HerramientasSsh.ExtraerArchivoEntreMarcadores(salidaBytes, idMarcas, "/tmp/z8_stat.txt"));
            CryptographicOperations.ZeroMemory(salidaBytes);

            // Assert
            _ = capturada.Should().BeOfType<NativeSshException>()
                .Which.Message.Should().Contain("pero stat indicó");
            int restos = ContarSecuenciaContiguaEnMemoriaPropia(mitad1, mitad2);
            _ = restos.Should().Be(0, "el array bytes decodificado se pone a cero cuando su longitud no coincide con el tamaño de stat");
        }

        [Fact]
        public async Task SubirPorElShellAsync_AlTerminar_PoneACeroElTrozoDelPool()
        {
            // Arrange
            const int TrozoPorElShell = 512 * 1024;
            const string AgujaPreparar = "printf 'D %s %s\\n' '";
            byte[] marca = Encoding.ASCII.GetBytes($"SECRETO_VOLCADO_SHELL_{Guid.NewGuid():N}\n");
            string rutaLocal = Path.Combine(Path.GetTempPath(), $"ns_subir_shell_{Guid.NewGuid():N}.bin");
            File.WriteAllBytes(rutaLocal, marca);

            bool isOrdenEjecutada = false;
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(comando =>
            {
                if (comando.Contains(AgujaPreparar, StringComparison.Ordinal))
                {
                    int pos = comando.IndexOf(AgujaPreparar, StringComparison.Ordinal) + AgujaPreparar.Length;
                    return new RespuestaFalsa($"D {comando.Substring(pos, 32)} /tmp/ns-ana/subidas\n", 0);
                }

                return new RespuestaFalsa("ok\n", 0);
            }, tamanoTrozo: 65536);

            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones)
            {
                AntesDeOrdenPorElShellPrueba = (_, _) =>
                {
                    isOrdenEjecutada = true;
                    return Task.CompletedTask;
                }
            };
            MethodInfo metodo = typeof(HerramientasSsh).GetMethod("SubirPorElShellAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Type tipoPlazo = typeof(HerramientasSsh).GetNestedType("PlazoLlamada", BindingFlags.NonPublic)!;
            object plazo = Activator.CreateInstance(tipoPlazo, TimeSpan.FromSeconds(60), CancellationToken.None)!;
            SesionDeLlamada llamada = gestor.Atar("servidor");
            EstadoTransferencia estado = new("ssh_write_file", "(contenido de la llamada)", "/tmp/z9_volcado.txt", TimeProvider.System);
            StrongBox<Peticion?> preparacion = new();

            List<(int Longitud, bool IsACero, bool IsFijado)> devueltos;
            try
            {
                using SafeFileHandle archivo = File.OpenHandle(rutaLocal, FileMode.Open, FileAccess.Read);

                // Act
                devueltos = await DevolucionesPoolFijado.CapturarDetalladoAsync(async () =>
                    _ = await (Task<string>)metodo.Invoke(herramientas, [llamada, "/tmp/z9_volcado.txt", null, archivo, (long)marca.Length, "z9.parcial", null, Guid.NewGuid(), estado, preparacion, plazo, (Action<string>)(_ => { }), CancellationToken.None])!);
            }
            finally
            {
                File.Delete(rutaLocal);
            }

            // Assert
            _ = isOrdenEjecutada.Should().BeTrue("SubirPorElShellAsync lee el archivo local y envía el trozo por el shell");
            _ = devueltos.Should().Contain((TrozoPorElShell, true, true), "SubirPorElShellAsync alquila el trozo de 512 KiB en PoolFijado y lo devuelve a cero");
            _ = devueltos.Should().OnlyContain(d => d.IsACero && d.IsFijado);
        }
    }
}
