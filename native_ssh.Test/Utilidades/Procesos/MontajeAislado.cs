using System.Diagnostics;
using System.Runtime.Versioning;

namespace NativeSsh.Test.Utilidades.Procesos
{
    // Un sistema de archivos propio de la prueba (un tmpfs con tope, para llenarlo, o un ramfs, que no dice su tamaño ni admite
    // reservar) sin privilegios: lo monta un proceso en un espacio de nombres de usuario y de montaje propio (unshare -r -m,
    // con mount(2) por ctypes y no con el binario setuid mount) y se queda esperando a que se cierre su entrada. Los demás
    // procesos del usuario, también el de las pruebas, lo alcanzan por /proc/<pid>/root/<directorio> (el que monta está en un
    // espacio de nombres de usuario hijo del suyo); fuera de esa ruta, el directorio sigue siendo el de siempre. Al cerrarlo,
    // el proceso termina y el montaje desaparece con su espacio de nombres, con lo que tuviera dentro.
    [SupportedOSPlatform("linux")]
    internal sealed class MontajeAislado : IAsyncDisposable
    {
        private const string Guion = "import ctypes,os,sys\n"
            + "l=ctypes.CDLL(None,use_errno=True)\n"
            + "t,o,d=sys.argv[1:4]\n"
            + "l.mount(t.encode(),d.encode(),t.encode(),0,o.encode() if o else None)==0 or sys.exit('mount '+t+': '+os.strerror(ctypes.get_errno()))\n"
            + "print('listo',flush=True)\n"
            + "sys.stdin.buffer.read()\n";

        private readonly Process _proceso;
        private readonly Task<string> _errores;

        private MontajeAislado(Process proceso, string directorio)
        {
            _proceso = proceso;
            _errores = proceso.StandardError.ReadToEndAsync();
            Ruta = $"/proc/{proceso.Id}/root{directorio}";
        }

        // La ruta del sistema de archivos montado, vista desde fuera de su espacio de nombres.
        public string Ruta { get; }

        // tipo: tmpfs o ramfs; opciones: las de mount (p. ej. "size=8m,mode=0700"); directorio: uno vacío y propio, que se
        // crea si no existe.
        public static async Task<MontajeAislado> MontarAsync(string tipo, string opciones, string directorio)
        {
            _ = Directory.CreateDirectory(directorio);
            ProcessStartInfo inicio = new("unshare", ["-r", "-m", "python3", "-I", "-c", Guion, tipo, opciones, directorio])
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            MontajeAislado montaje = new(Process.Start(inicio)!, directorio);
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(30));
            string? linea = await montaje._proceso.StandardOutput.ReadLineAsync(plazo.Token);
            if (linea == "listo")
                return montaje;

            await montaje.DisposeAsync();
            throw new InvalidOperationException($"No se pudo montar {tipo} ({opciones}) en {directorio}: dijo '{linea}', stderr: {await montaje._errores}");
        }

        public async ValueTask DisposeAsync()
        {
            // Cerrar su entrada lo termina; si no termina, se mata (es el proceso que lanzó esta prueba).
            _proceso.StandardInput.Close();
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(30));
            try
            {
                await _proceso.WaitForExitAsync(plazo.Token);
            }
            catch (OperationCanceledException)
            {
                _proceso.Kill(entireProcessTree: true);
                await _proceso.WaitForExitAsync(CancellationToken.None);
            }

            _ = await _errores;
            _proceso.Dispose();
        }
    }
}
