namespace NativeSsh.Protocolo.Comando
{
    // Solo para las pruebas (OpcionesNativeSsh.ProgramasPrueba y SesionShell.ProgramasPruebaPorDefecto, internos: nunca por
    // entorno, configuración ni argumento). Las pruebas abren shells en esta misma máquina (el sshd local, un bash local), y
    // lo que el producto lanza por la ruta medida al abrir (RutasShell) sería entonces el programa real del anfitrión: con
    // sudo=true, su sudo (pasó: pidió contraseña y dejó bloqueos de pam_faillock en la cuenta de quien pasaba las pruebas).
    // CandidatasSudo: donde se busca sudo en vez de RutasShell.CandidatasSudo (un stub de la prueba), al abrir el shell y en el
    // sondeo de ssh_info. IsServidorAjeno: el shell es de otra máquina (un contenedor) y se busca en las de siempre.
    // PathProcesos: el PATH de los procesos limpios (el lanzador de las herramientas y los de guardarSalida) en vez del del
    // login, para las pruebas que sustituyen un programa; null: el del login, como en producción. GrabadorEnv y GrabadorBash:
    // programas de la prueba que anotan sus argumentos y su entorno y ejecutan el env o el bash de verdad; cada uno sustituye
    // a su ruta medida (la de env o la de bash) por separado (SesionShell.CapturarRutasAsync), así que todo lo que el
    // producto lanza por ella (E, V, T, G, el lanzador de las herramientas, su cargador, los procesos de guardarSalida) pasa
    // por él: lo que no se busca por PATH también se ve. Se leen al abrir cada shell.
    internal sealed class ProgramasPrueba(string[] candidatasSudo, bool isServidorAjeno = false)
    {
        public string[] CandidatasSudo { get; } = candidatasSudo;

        public bool IsServidorAjeno { get; } = isServidorAjeno;

        public string? PathProcesos
        {
            get => Volatile.Read(ref field);
            set => Volatile.Write(ref field, value);
        }

        public string? GrabadorEnv
        {
            get => Volatile.Read(ref field);
            set => Volatile.Write(ref field, value);
        }

        public string? GrabadorBash
        {
            get => Volatile.Read(ref field);
            set => Volatile.Write(ref field, value);
        }
    }
}
