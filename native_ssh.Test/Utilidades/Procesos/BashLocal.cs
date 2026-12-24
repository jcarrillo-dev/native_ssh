using System.Diagnostics;

namespace NativeSsh.Test.Utilidades.Procesos
{
    // Comandos de bash en la máquina local, que es también el servidor de las pruebas de integración.
    public static class BashLocal
    {
        // stdout sin los blancos de los extremos. Si el comando termina con un código distinto de 0, una excepción con el
        // comando, el código, stdout y stderr: antes se descartaban stderr y el código, y un comando que fallaba (un 'kill' de
        // un proceso que ya no estaba, un 'ss' que no pudo leer) devolvía una salida vacía o a medias sin decir nada. Un
        // comando que puede fallar a propósito lo dice él ('|| true', '; true') o usa EjecutarConCodigo. El stderr de un
        // comando que termina bien va a la traza interna.
        public static string Ejecutar(string comando)
        {
            (int codigo, string salida, string errores) = EjecutarConCodigo(comando);
            return codigo == 0
                ? salida.Trim()
                : throw new InvalidOperationException($"El comando de bash falló con el código {codigo}: {comando}\nstdout: {salida}\nstderr: {errores}");
        }

        // El código de salida, stdout y stderr tal cual.
        public static (int Codigo, string Salida, string Errores) EjecutarConCodigo(string comando)
        {
            NativeSsh.Comun.DepuracionInterna.Escribir(comando);
            ProcessStartInfo inicio = new("bash", ["-c", comando]) { RedirectStandardOutput = true, RedirectStandardError = true };
            using Process proceso = Process.Start(inicio)!;
            Task<string> errores = proceso.StandardError.ReadToEndAsync();
            string salida = proceso.StandardOutput.ReadToEnd();
            proceso.WaitForExit();
            string textoErrores = errores.Result;
            if (textoErrores.Length > 0)
                NativeSsh.Comun.DepuracionInterna.Escribir($"código {proceso.ExitCode}, stderr: {textoErrores}");
            return (proceso.ExitCode, salida, textoErrores);
        }
    }
}
