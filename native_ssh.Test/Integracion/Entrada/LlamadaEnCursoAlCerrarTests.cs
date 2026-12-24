using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Entrada
{
    // Una llamada que sigue esperando su respuesta (una subida con esperarSegundos largo) cuando su sesión se cierra, por
    // ssh_disconnect o al cerrarse native_ssh: su respuesta pasa por la frontera (FiltroTapado) con la sesión anotada, y el
    // cierre la espera (con su tope) antes de sellar y liberar los secretos, así que sale tapada con ellos: la ruta que dio el
    // modelo y el motivo real del corte, sin el secreto. Antes el cierre liberaba sin esperarla y la frontera, que ya no podía
    // buscar en la sesión, la tapaba entera (también la ruta del modelo). La carrera se fuerza con el gancho de las búsquedas,
    // solo en la de la frontera de esa llamada (no en la subida en segundo plano, que hereda el contexto de la llamada y cuyo
    // final se compone antes): espera a que la sesión libere sus secretos o a que el cierre empiece a esperar a sus llamadas
    // ('esperar').
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class LlamadaEnCursoAlCerrarTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        private const string Secreto = "EnCurso-9Kq2Wx7Lm";

        // true solo en el flujo de la frontera de la llamada de la subida (no dentro de la herramienta).
        private static readonly AsyncLocal<bool> EnLaFrontera = new();

        private readonly SshdPropio _sshd = new(string.Empty);
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_encurso_{Guid.NewGuid():N}")).FullName;
        private GestorSesiones? _gestor;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            try
            {
                if (_gestor is not null)
                    await _gestor.DisposeAsync();
            }
            finally
            {
                _sshd.Dispose();
                Directory.Delete(_directorio, recursive: true);
            }
        }

        // ssh_disconnect con la subida esperando su respuesta: la respuesta lleva la ruta del modelo y el motivo real (la sesión
        // se cerró durante la transferencia), no el texto del rezagado, y ssh_disconnect no nombra ninguna transferencia sin
        // terminar (la espera de las transferencias no venció: el final llegó por el camino normal).
        [Fact]
        public async Task SubidaQueEsperaSuRespuestaAlDesconectar_SaleTapadaConLosSecretosDeLaSesion()
        {
            // Arrange
            (HerramientasSsh herramientas, string destino, string rutaDelModelo, Task<string> respuesta, Action cerrando) = await PrepararAsync();

            // Act
            cerrando();
            ResultadoAccion desconexion = await herramientas.DesconectarAsync(destino);
            string texto = await respuesta.WaitAsync(EsperasPrueba.LimiteShell);
            salida.WriteLine($"ssh_disconnect: {desconexion.Mensaje}\nrespuesta de la subida en curso: {texto}");

            // Assert
            using AssertionScope condiciones = new();
            _ = desconexion.IsHecho.Should().BeTrue();
            _ = desconexion.Mensaje.Should().NotContain("no publicó su final", "la subida publicó su final dentro de la espera");
            _ = texto.Should().NotContain(Secreto).And.Contain(rutaDelModelo, "la ruta del modelo no se convierte en marca");
            // El de la vía que se cortó: «… durante la transferencia.» (sftp) o «… durante la operación; …» (canales exec).
            _ = texto.Should().Contain("se cerró (ssh_disconnect) durante la ", "sale el motivo real del corte");
            _ = texto.Should().NotContain("después de que ssh_disconnect cerrara su sesión", "no es un rezagado");
        }

        // Lo mismo al cerrarse native_ssh (el gestor de sesiones se dispone): el cierre del proceso también espera a la llamada.
        // La llamada tiene que responder dentro del tope real del cierre del proceso (2,5 s): carril de Tiempos.
        [Fact]
        [Trait("Categoria", "Tiempos")]
        public async Task SubidaQueEsperaSuRespuestaAlCerrarseElProceso_SaleTapadaConLosSecretosDeLaSesion()
        {
            // Arrange
            (_, _, string rutaDelModelo, Task<string> respuesta, Action cerrando) = await PrepararAsync();

            // Act
            cerrando();
            await _gestor!.DisposeAsync();
            string texto = await respuesta.WaitAsync(EsperasPrueba.LimiteShell);
            salida.WriteLine($"respuesta de la subida en curso: {texto}");

            // Assert
            using AssertionScope condiciones = new();
            _ = texto.Should().NotContain(Secreto).And.Contain(rutaDelModelo, "la ruta del modelo no se convierte en marca");
            _ = texto.Should().NotContain("después de que ssh_disconnect cerrara su sesión", "no es un rezagado");
            _ = texto.Should().NotStartWith(TapadoSecretos.Marca, "no sale entera como la marca");
        }

        // Una sesión con un secreto de ssh_input y una subida (200 000 bytes en trozos de 64 KiB, con una pausa larga entre
        // trozos) lanzada por la frontera con esperarSegundos largo, ya subiendo. Devuelve el texto de su respuesta (el de su
        // error si es un error) y lo que marca que empieza el cierre: desde entonces la búsqueda de la frontera de esa llamada
        // espera a que la sesión libere sus secretos o a que el cierre la espere.
        private async Task<(HerramientasSsh Herramientas, string Destino, string RutaDelModelo, Task<string> Respuesta, Action Cerrando)> PrepararAsync()
        {
            string bandeja = Path.Combine(_directorio, "bandeja");
            const UnixFileMode SoloDueno = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            foreach (string carpeta in (string[])[bandeja, Path.Combine(bandeja, "send")])
                File.SetUnixFileMode(Directory.CreateDirectory(carpeta).FullName, SoloDueno);
            string rutaDelModelo = Path.Combine(_directorio, "destino.bin");
            await File.WriteAllBytesAsync(Path.Combine(bandeja, "send", "datos.bin"), new byte[200_000]);
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with { RutaBandeja = bandeja, TamanoTrozoTransferencia = 65536 };
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(_gestor, opciones) { PausaEntreTrozos = TimeSpan.FromMinutes(5) };
            string destino = _sshd.Sshd.Destino.Clave;
            ResultadoComando lectura = await herramientas.EjecutarAsync(destino, "read -r PW; echo \"leida:${#PW}\"", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(_gestor, lectura.Id);
            _ = (await herramientas.EnviarEntradaAsync(lectura.Id, Secreto, esperarSegundos: 10, secreto: true).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);
            SesionShell sesion = _gestor.ListarSesiones().Single();
            bool isCerrando = false;
            bool isCierreEsperando = false;
            sesion.Secretos.ConsultaPrueba = consulta =>
            {
                if (consulta == "esperar")
                {
                    Volatile.Write(ref isCierreEsperando, true);
                    return;
                }

                if (consulta != "buscar" || !EnLaFrontera.Value || !Volatile.Read(ref isCerrando))
                    return;

                _ = SpinWait.SpinUntil(() => sesion.Secretos.IsLiberado || Volatile.Read(ref isCierreEsperando), EsperasPrueba.LimiteShell);
            };
            Task<string> respuesta = Task.Run(async () =>
            {
                EnLaFrontera.Value = true;
                try
                {
                    CallToolResult resultado = await FiltroTapado.Filtro(async (_, token) =>
                    {
                        // Dentro de la herramienta (y en la subida en segundo plano que lanza) ya no es la frontera.
                        EnLaFrontera.Value = false;
                        return await herramientas.SubirArchivoAsync(destino, "datos.bin", rutaDelModelo, esperarSegundos: 60, cancellationToken: token);
                    })(null!, CancellationToken.None);
                    return string.Join("\n", resultado.Content.OfType<TextContentBlock>().Select(b => b.Text));
                }
                catch (NativeSshException ex)
                {
                    return ex.Message;
                }
            });
            await EsperasPrueba.EsperarHastaAsync(() => herramientas.Estado().Transferencias?.Any(t => t.Fase == "subiendo") == true, EsperasPrueba.LimiteShell);
            return (herramientas, destino, rutaDelModelo, respuesta, () => Volatile.Write(ref isCerrando, true));
        }
    }
}
