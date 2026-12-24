using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Utilidades
{
    // Las herramientas que van por canales exec con su script de verdad, que ejecuta el bash de esta máquina detrás de un canal
    // falso: su respuesta entera, sin sshd ni contenedores. 'programas': un directorio con programas falsos, delante en el PATH.
    // SIGPIPE le llega al script como se pida (isSigpipeIgnorada), y no como la tenga el proceso de pruebas (.NET la ignora y sus
    // hijos la heredan así).
    [SupportedOSPlatform("linux")]
    internal sealed class HerramientasEnBashLocal : IAsyncDisposable
    {
        public const string Destino = "ana@127.0.0.1";

        private readonly GestorSesiones _gestor;
        private readonly HerramientasSsh _herramientas;
        private readonly string _senal;
        private readonly string? _programas;
        private readonly (string Nombre, string Valor)[] _entorno;

        public HerramientasEnBashLocal(string? programas = null, bool isSigpipeIgnorada = false, params (string Nombre, string Valor)[] entorno)
        {
            _programas = programas;
            _senal = isSigpipeIgnorada ? "--ignore-signal=PIPE" : "--default-signal=PIPE";
            _entorno = entorno;
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            _gestor = new GestorSesiones(new FabricaFalsa(Ejecutar), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            _herramientas = new HerramientasSsh(_gestor, opciones);
        }

        // La respuesta de una herramienta o, si da error, su texto con «ERROR: » delante.
        public async Task<string> PedirAsync(Func<HerramientasSsh, Task<string>> pedir)
        {
            try
            {
                return await pedir(_herramientas);
            }
            catch (NativeSshException ex)
            {
                return $"ERROR: {ex.Message}";
            }
        }

        public ValueTask DisposeAsync() => _gestor.DisposeAsync();

        private RespuestaFalsa Ejecutar(string script)
        {
            ProcessStartInfo inicio = new("/usr/bin/env", [_senal, "/usr/bin/bash", "--noprofile", "--norc", "-c", script]) { RedirectStandardOutput = true, RedirectStandardError = true };
            if (_programas is not null)
                inicio.Environment["PATH"] = $"{_programas}:{Environment.GetEnvironmentVariable("PATH")}";
            foreach ((string nombre, string valor) in _entorno)
                inicio.Environment[nombre] = valor;

            using Process proceso = Process.Start(inicio)!;
            Task<string> errores = proceso.StandardError.ReadToEndAsync();
            using MemoryStream salida = new();
            proceso.StandardOutput.BaseStream.CopyTo(salida);
            proceso.WaitForExit();
            return new RespuestaFalsa(errores.Result, proceso.ExitCode, Bytes: salida.ToArray(), IsSinMarcaLectura: true);
        }
    }
}
