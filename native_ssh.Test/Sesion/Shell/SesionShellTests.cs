using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Sesion.Shell
{
    public partial class SesionShellTests
    {
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(5);
        private static readonly DestinoSsh Destino = CrearDestino();

        private static DestinoSsh CrearDestino()
        {
            _ = DestinoSsh.TryParse("prueba@servidor", "x", out DestinoSsh destino);
            return destino;
        }

        private static RespuestaFalsa Guion(string comando) => comando switch
        {
            "colgado" => new("empezando\n", 0, ComportamientoFalsoEnum.Colgado),
            "terco" => new("", 0, ComportamientoFalsoEnum.IgnoraCtrlC),
            "pregunta" => new("¿Nombre? ", 0, ComportamientoFalsoEnum.PideEntrada),
            "acaba" => new("empezando\n", 7, ComportamientoFalsoEnum.AcabaConCtrlC),
            "cola-viva" => new("empezando\n", 7, ComportamientoFalsoEnum.ColaVivaJuntoALaRed),
            "cola-huerfana" => new("empezando\n", 7, ComportamientoFalsoEnum.ColaHuerfana),
            "abandona" => new("antes\n", 0, ComportamientoFalsoEnum.AbandonaLaLinea),
            "sin-inicio" => new("", 0, ComportamientoFalsoEnum.ColgadoSinInicio),
            "otro-shell" => new("empezando\n", 0, ComportamientoFalsoEnum.OtroShellTrasElPrompt),
            "acaba-en-otro" => new("empezando\n", MarcadorFin.CodigoShellAnidado, ComportamientoFalsoEnum.AcabaConCtrlC),
            "exit" => new("", 0, ComportamientoFalsoEnum.Salir),
            "sudo -i" => new("root# ", 0, ComportamientoFalsoEnum.AbreShellAnidado),
            "termina-anidado" => new("dentro\n", 0, ComportamientoFalsoEnum.TerminaEnShellAnidado),
            "ssh -tt gemelo" => new("gemelo$ ", 0, ComportamientoFalsoEnum.AbreShellSinTestigo),
            "falla" => new("error\n", 3),
            // V rechaza el directorio con su causa (no se ejecuta nada); '-set-e': con 'set -e', V sale con 1 y bash cierra el shell.
            "fuera" => new("", 0, CodigoInicio: MarcadorFin.CodigoFueraDelDirectorio),
            "fuera-set-e" => new("", 0, ComportamientoFalsoEnum.Salir, CodigoInicio: MarcadorFin.CodigoFueraDelDirectorio),
            "sin-paso" => new("", 0, CodigoInicio: MarcadorFin.CodigoDirectorioSinPaso),
            "sin-paso-set-e" => new("", 0, ComportamientoFalsoEnum.Salir, CodigoInicio: MarcadorFin.CodigoDirectorioSinPaso),
            "inexistente" => new("", 0, CodigoInicio: MarcadorFin.CodigoDirectorioInexistente),
            "inexistente-set-e" => new("", 0, ComportamientoFalsoEnum.Salir, CodigoInicio: MarcadorFin.CodigoDirectorioInexistente),
            _ => new($"eco:{comando}\n")
        };

        private static OpcionesNativeSsh Opciones(int maxConexiones = 4, double timeoutInicializacionSegundos = 3) => new()
        {
            EsperaTrasCtrlC = TimeSpan.FromMilliseconds(300),
            TimeoutInicializacionShell = TimeSpan.FromSeconds(timeoutInicializacionSegundos),
            TimeoutConexion = TimeSpan.FromSeconds(3),
            MaxConexionesPorVentana = maxConexiones
        };

        private static SesionShell Crear(FabricaFalsa fabrica, OpcionesNativeSsh? opciones = null, ILogger? logger = null)
        {
            opciones ??= Opciones();
            return new SesionShell(Destino, fabrica, new LimitadorConexiones(opciones, TimeProvider.System), opciones, logger ?? NullLogger.Instance);
        }

        private static Peticion Nueva(string comando, double timeoutSegundos = 10) =>
            new(Destino, comando, TimeSpan.FromSeconds(timeoutSegundos), 1 << 20, TimeProvider.System);

        private static async Task<Peticion> EjecutarAsync(SesionShell sesion, string comando, double timeoutSegundos = 10)
        {
            Peticion peticion = Nueva(comando, timeoutSegundos);
            sesion.Encolar(peticion);
            await peticion.Finalizacion.WaitAsync(Limite);
            return peticion;
        }

        private static string Texto(Peticion peticion)
        {
            byte[] destino = new byte[(int)peticion.Salida.Longitud];
            LecturaSalida lectura = peticion.Salida.Leer(0, destino);
            return Encoding.UTF8.GetString(destino, 0, lectura.Copiados);
        }
    }
}
