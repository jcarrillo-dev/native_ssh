using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Buffers;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Sesion;
using NativeSsh.Ssh;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Buffers
{
    // Los buffers que llevan un comando, la salida remota, secretos o el contenido de un archivo salen del pool de arrays
    // fijados (PoolFijado: el recolector no los mueve mientras tienen datos) y vuelven a él puestos a cero.
    public sealed class PoolACeroTests
    {
        // ConstructorComando (el comando y lo tecleado) y PaginadorSalida (una página de la salida) usan BufferAlquilado.
        [Fact]
        public void BufferAlquilado_AlLiberar_VuelveAlPoolACero()
        {
            // Act
            List<(int Longitud, bool IsACero, bool IsFijado)> devueltos = DevolucionesPoolFijado.CapturarDetallado(() =>
            {
                using BufferAlquilado buffer = new(100);
                "echo PIN=4711"u8.CopyTo(buffer.Span);
            });

            // Assert
            _ = devueltos.Should().Equal([(1024, true, true)], "BufferAlquilado debe alquilar un array fijado de PoolFijado y devolverlo a cero");
        }

        // La ventana que junta lo retenido (el principio de una marca) con lo que llega después lleva salida del comando.
        [Fact]
        public void FiltroMarcasGuardado_VentanaDeLoRetenido_VuelveAlPoolACero()
        {
            // Arrange
            FiltroMarcasGuardado filtro = new(Guid.Parse("0123456789abcdef0123456789abcdef"), new BufferSalida(1 << 20, TimeProvider.System));
            filtro.Escribir("texto __NSG_0123"u8);
            byte[] resto = Encoding.ASCII.GetBytes(new string('s', 80));

            // Act
            List<(int Longitud, bool IsACero, bool IsFijado)> devueltos = DevolucionesPoolFijado.CapturarDetallado(() => filtro.Escribir(resto));

            // Assert
            _ = devueltos.Should().Equal([(1024, true, true)], "la ventana de FiltroMarcasGuardado debe ser fijada y volver a cero a PoolFijado");
        }

        // La ventana que busca secretos entre dos escrituras de BufferSalida lleva secretos y salida del canal.
        [Fact]
        public void BufferSalida_EnmascararSecretos_VentanaVuelveAlPoolFijadoACero()
        {
            // Arrange
            BufferSalida buffer = new(1 << 20, TimeProvider.System);
            _ = buffer.RegistrarSecreto("SECRETO_EN_VENTANA_4711"u8);

            // Act
            List<(int Longitud, bool IsACero, bool IsFijado)> devueltos = DevolucionesPoolFijado.CapturarDetallado(() => buffer.Escribir("prefijo SECRETO_EN_VENTANA_4711 sufijo\n"u8));
            buffer.Liberar();

            // Assert
            _ = devueltos.Should().Equal([(1024, true, true)], "la ventana de EnmascararSecretos debe ser fijada y volver a cero a PoolFijado");
        }

        // El trozo de 64 KiB con que ContenidosEntrantes vuelca un contenido grande a la bandeja local.
        [Fact]
        public void ContenidosEntrantes_Volcar_TrozoVuelveAlPoolFijadoACero()
        {
            // Arrange
            string raiz = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_volcar_pool_{Guid.NewGuid():N}")).FullName;
            try
            {
                string rutaBandeja = Path.Combine(raiz, "bandeja");
                BandejaLocal bandeja = BandejaLocal.Crear(rutaBandeja, raiz, Environment.UserName);
                bandeja.Asegurar();
                ContenidosEntrantes contenidos = new(() => BandejaLocal.Crear(rutaBandeja, raiz, Environment.UserName), umbral: 1024);
                string texto = new('K', 2048);
                byte[] mensaje = Encoding.UTF8.GetBytes($"{{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"tools/call\",\"params\":{{\"name\":\"ssh_write_file\",\"arguments\":{{\"destino\":\"x\",\"ruta\":\"y\",\"contenido\":{JsonSerializer.Serialize(texto)}}}}}}}");
                int longitud = mensaje.Length;
                ContenidoVolcado? volcado = null;

                // Act
                List<(int Longitud, bool IsACero, bool IsFijado)> devueltos = DevolucionesPoolFijado.CapturarDetallado(() => volcado = contenidos.Volcar(mensaje, ref longitud));
                try
                {
                    // Assert
                    _ = volcado.Should().NotBeNull();
                    _ = volcado!.Rechazo.Should().BeNull();
                    _ = devueltos.Should().Equal([(64 * 1024, true, true)], "el trozo de 64 KiB de ContenidosEntrantes debe salir de PoolFijado (fijado) y volver a cero");
                }
                finally
                {
                    if (volcado is not null)
                        contenidos.Soltar(volcado);
                }
            }
            finally
            {
                Directory.Delete(raiz, recursive: true);
            }
        }

        // El bloque con el que el canal exec lee stdout y stderr del comando (CanalExecSshNet.Leer, privado: por reflexión).
        [Fact]
        public void CanalExec_BloqueDeLectura_VuelveAlPoolACero()
        {
            // Arrange
            MethodInfo leer = typeof(CanalExecSshNet).GetMethod("Leer", BindingFlags.NonPublic | BindingFlags.Static)!;
            Type tipoControl = typeof(CanalExecSshNet).GetNestedType("ControlLectura", BindingFlags.NonPublic)!;
            object control = Activator.CreateInstance(tipoControl, 1 << 20)!;
            using MemoryStream flujo = new(Encoding.ASCII.GetBytes("contenido del archivo: PIN=4711\n"));
            object? lectura = null;

            // Act: el bloque sale del pool de arrays fijados (PoolFijado) y vuelve a él.
            List<(int Longitud, bool IsACero)> devueltos = DevolucionesPoolFijado.Capturar(() => lectura = leer.Invoke(null, [flujo, control, false]));
            using FlujoBorrable leido = (FlujoBorrable)lectura!.GetType().GetProperty("Bytes")!.GetValue(lectura)!;

            // Assert
            _ = leido.Length.Should().Be(flujo.Length);
            _ = devueltos.Should().Contain(d => d.Longitud == 16 * 1024, "el bloque de lectura vuelve al pool");
            _ = devueltos.Should().OnlyContain(d => d.IsACero);
        }

        // El bloque con que se cuentan los saltos de un contenido volcado (HerramientasSsh.ContarSaltosArchivo, privado: por
        // reflexión) lleva el contenido del archivo: el de un ssh_write_file grande, p. ej. un .env.
        [Fact]
        public void ContarSaltosArchivo_BloqueDelContenido_VuelveAlPoolACero()
        {
            // Arrange
            MethodInfo contar = typeof(NativeSsh.Herramientas.HerramientasSsh).GetMethod("ContarSaltosArchivo", BindingFlags.NonPublic | BindingFlags.Static)!;
            byte[] contenido = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("DB_PASSWORD=4711\n", 4000)));
            string ruta = Path.Combine(Path.GetTempPath(), $"ns_saltos_{Guid.NewGuid():N}");
            File.WriteAllBytes(ruta, contenido);

            // Act
            List<(int Longitud, bool IsACero, bool IsFijado)> devueltos;
            try
            {
                using Microsoft.Win32.SafeHandles.SafeFileHandle archivo = File.OpenHandle(ruta);
                devueltos = DevolucionesPoolFijado.CapturarDetallado(() => _ = contar.Invoke(null, [archivo, (long)contenido.Length, CancellationToken.None]));
            }
            finally
            {
                File.Delete(ruta);
            }

            // Assert
            _ = devueltos.Should().Equal([(1024 * 1024, true, true)], "el bloque de 1 MiB de ContarSaltosArchivo debe ser fijado y volver a cero a PoolFijado");
        }

        // Sin secretos registrados, los segmentos de la salida también vuelven a cero: llevan la salida remota.
        [Fact]
        public void BufferSalida_SinSecretos_SegmentoDescartadoPorElTope_VuelveAlPoolACero()
        {
            // Arrange
            BufferSalida buffer = new(64, TimeProvider.System);
            buffer.Escribir("contenido del archivo"u8);
            FieldInfo campo = typeof(BufferSalida).GetField("_segmentos", BindingFlags.NonPublic | BindingFlags.Instance)!;
            byte[] primero = ((List<byte[]>)campo.GetValue(buffer)!)[0];

            // Act
            List<(int Longitud, bool IsACero)> devueltos = DevolucionesPoolFijado.Capturar(() => buffer.Escribir(new byte[BufferSalida.TamanoSegmento * 2]));

            // Assert: el segmento vuelve a cero al pool de arrays fijados.
            _ = ((List<byte[]>)campo.GetValue(buffer)!).Should().NotContain(primero, "el tope lo descartó");
            _ = devueltos.Should().NotBeEmpty().And.OnlyContain(d => d.Longitud == BufferSalida.TamanoSegmento && d.IsACero);
        }

        [Fact]
        public void BufferSalida_SinSecretos_Liberar_VuelveAlPoolACero()
        {
            // Arrange
            BufferSalida buffer = new(1 << 20, TimeProvider.System);
            buffer.Escribir("contenido del archivo"u8);
            FieldInfo campo = typeof(BufferSalida).GetField("_segmentos", BindingFlags.NonPublic | BindingFlags.Instance)!;
            byte[] primero = ((List<byte[]>)campo.GetValue(buffer)!)[0];

            // Act
            List<(int Longitud, bool IsACero)> devueltos = DevolucionesPoolFijado.Capturar(buffer.Liberar);

            // Assert
            _ = primero.Length.Should().Be(BufferSalida.TamanoSegmento);
            _ = devueltos.Should().ContainSingle().Which.Should().Be((BufferSalida.TamanoSegmento, true));
        }

        // El búfer UTF-8 con que ssh_input codifica 'texto' cuando no viene apartado por el transporte.
        [Fact]
        public async Task EnviarEntradaAsync_SinApartado_BuferUtf8VuelveAlPoolFijadoACero()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(comando => comando == "pregunta"
                ? new RespuestaFalsa("¿Nombre? ", 0, ComportamientoFalsoEnum.PideEntrada)
                : new RespuestaFalsa("ok\n", 0));
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);
            ResultadoComando pregunta = await herramientas.EjecutarAsync("servidor", "pregunta", 30, 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => gestor.BuscarPeticion(pregunta.Id).Salida.Longitud > 0);
            string entradaLarga = new('E', 1500);

            // Act: 1500 bytes UTF-8 -> array fijado de 2 KiB en PoolFijado (distinto de los de 1 KiB o 16 KiB del shell).
            List<(int Longitud, bool IsACero, bool IsFijado)> devueltos = await DevolucionesPoolFijado.CapturarDetalladoAsync(async () =>
                _ = await herramientas.EnviarEntradaAsync(pregunta.Id, entradaLarga, enter: true, esperarSegundos: 5, secreto: false));

            // Assert
            _ = devueltos.Should().Contain((2048, true, true), "el búfer UTF-8 de EnviarEntradaAsync debe ser fijado y volver a cero a PoolFijado");
            _ = devueltos.Should().OnlyContain(d => d.IsACero && d.IsFijado);
        }
    }
}
