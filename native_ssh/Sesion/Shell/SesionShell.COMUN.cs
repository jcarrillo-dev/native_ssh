namespace NativeSsh.Sesion.Shell
{
    public sealed partial class SesionShell
    {
        private static string DescribirShellNuevoTrasCierre(IConexionSsh? conexion) => conexion is { IsConectada: true }
            ? "El siguiente comando abrirá un shell nuevo sobre la misma conexión: las variables exportadas y el resto del estado del shell (funciones, alias, opciones) se perderán; el directorio fijado con ssh_set_cwd se conserva."
            : "El siguiente comando reconectará y abrirá un shell nuevo: las variables exportadas y el resto del estado del shell (funciones, alias, opciones) se perderán; el directorio fijado con ssh_set_cwd se conserva.";

        // Cómo quedó el canal cerrado porque otro shell ejecutó una línea del protocolo (sin mayúscula inicial ni punto).
        private static string DescribirCierreTrasShellAjeno(CierreCanalEnum cierre) => cierre switch
        {
            CierreCanalEnum.Confirmado => "se cerró el canal del shell de ssh_exec: al perder su terminal, lo que siguiera dentro recibe SIGHUP y normalmente termina (no lo que ignore esa señal, como lo de nohup si el programa no la restablece, ni lo que se haya separado del terminal, como tmux, screen o setsid)",
            CierreCanalEnum.SinConfirmar => $"se cerró el canal del shell de ssh_exec, aunque el servidor no confirmó el cierre en {EsperaCierreCanalShell.TotalSeconds:0.#} s: puede que lo de dentro siga vivo sin terminal",
            CierreCanalEnum.YaCerrado => "el canal del shell de ssh_exec ya se había cerrado (desde el servidor o al perderse la conexión)",
            _ => throw new ArgumentOutOfRangeException(nameof(cierre), cierre, null)
        };

        private static string? Unir(string? primero, string? segundo) =>
            primero is null ? segundo : segundo is null ? primero : $"{primero} {segundo}";
    }
}
