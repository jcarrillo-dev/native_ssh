using System.Globalization;
using System.Reflection;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Herramientas
{
    // Si gestor.Ejecutar lanza antes de crear la Peticion (p. ej. GestorSesiones dispuesto justo antes de encolar), el catch de
    // HerramientasSsh.EjecutarHerramientaAsync ejecuta script?.Borrar() y pone a cero los argumentos y datos del script.
    public sealed class BorradoScriptEnCatchTests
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

        [Fact]
        public async Task EjecutarHerramientaAsync_CuandoGestorEjecutarLanza_PoneACeroScriptHerramienta()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(_ => new RespuestaFalsa("ok\n", 0));
            GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);
            SesionDeLlamada llamada = gestor.Atar("servidor");
            await gestor.DisposeAsync();

            ScriptHerramienta script = ScriptHerramienta.Crear("true", isSudo: false, "'/ruta/secreta/7d'", "contenido_secreto_catch_7d"u8);
            MethodInfo metodo = typeof(HerramientasSsh).GetMethod("EjecutarHerramientaAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

            // Act
            Func<Task> invocar = async () =>
            {
                Task tarea = (Task)metodo.Invoke(herramientas, [llamada, script.Script, "ssh_write_file", "[ssh_write_file] /tmp/x", Guid.NewGuid(), 10, null, CancellationToken.None, "ssh_write_file", null, true, false, script, null, false])!;
                await tarea;
            };

            // Assert
            _ = await invocar.Should().ThrowAsync<ObjectDisposedException>();
            _ = script.IsBorrado.Should().BeTrue();
            _ = script.Argumentos.AsSpan().ContainsAnyExcept((byte)0).Should().BeFalse();
            _ = script.Datos.AsSpan().ContainsAnyExcept((byte)0).Should().BeFalse();
        }

        [SupportedOSPlatform("linux")]
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public async Task ReemplazarContenidoArchivoAsync_SiGestorSeCierraAntesDeEncolarEscritura_BorraDatosBase64DelScriptEnLoh()
        {
            // Arrange: bloque alineado a 3 bytes (48 B) para que su base64 (64 B) aparezca exacto dentro de scriptEscritura.Datos (~128 KiB, LOH).
            byte[] bloqueCrudo = "7D_CATCH_CANARIO_BASE64_EXACTO_BLOQUE_48_BYTES!!"u8.ToArray();
            _ = bloqueCrudo.Length.Should().Be(48);
            byte[] bloqueBase64 = Encoding.ASCII.GetBytes(Convert.ToBase64String(bloqueCrudo));
            byte[] mitad1B64 = bloqueBase64[..32];
            byte[] mitad2B64 = bloqueBase64[32..];
            CryptographicOperations.ZeroMemory(bloqueBase64);

            byte[] original = new byte[BytesLoh];
            original.AsSpan().Fill((byte)'x');
            original[BytesLoh - 1] = (byte)'\n';
            "OBJETIVO_7D"u8.CopyTo(original.AsSpan(300));
            string base64Lectura = Convert.ToBase64String(original);
            int longitudLectura = original.Length;
            CryptographicOperations.ZeroMemory(original);

            string reemplazo = Encoding.ASCII.GetString(bloqueCrudo);
            CryptographicOperations.ZeroMemory(bloqueCrudo);

            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(comando =>
            {
                if (comando.Contains("cat -- \"$ruta\" | base64", StringComparison.Ordinal))
                {
                    int pos = comando.IndexOf("INICIO ", StringComparison.Ordinal) + "INICIO ".Length;
                    string id = comando[pos..(pos + 32)];
                    return new RespuestaFalsa($"__NS_B64_INICIO_{id}__\n{base64Lectura}\n__NS_B64_FIN_{id}__ {longitudLectura}\n", 0);
                }

                return new RespuestaFalsa("ok\n", 0);
            }, tamanoTrozo: 65536);

            GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones)
            {
                AntesDeEncolarReemplazoPrueba = async fase =>
                {
                    if (fase == "escritura")
                        await gestor.DisposeAsync();
                }
            };

            try
            {
                // Act
                _ = await FluentActions.Awaiting(() => herramientas.ReemplazarContenidoArchivoAsync("servidor", "/tmp/catch_7d.txt", "OBJETIVO_7D", reemplazo))
                    .Should().ThrowAsync<ObjectDisposedException>();

                // Assert
                int restos = ContarSecuenciaContiguaEnMemoriaPropia(mitad1B64, mitad2B64);
                _ = restos.Should().Be(0, "el catch de EjecutarHerramientaAsync borra scriptEscritura.Datos aunque nunca se cree la Peticion");
            }
            finally
            {
                await gestor.DisposeAsync();
            }
        }
    }
}
