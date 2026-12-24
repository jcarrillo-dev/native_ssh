namespace NativeSsh.Herramientas.Exec
{
    // Lo que se ve del shell de una petición en ejecución cuya entrada se rechazó (HerramientasSsh.EnviarEntradaAsync). Junto
    // con la señal de la sesión (Peticion.IsComandoEnviado) da una sola causa (HerramientasSsh.MensajeEntradaNoEnviada).
    internal enum ShellEntradaEnum
    {
        // Sin sesión del destino, el comando ya no es el que ocupa el shell o su timeout ya venció: causas generales.
        Indeterminado,

        // La sesión no tiene el shell activo: se está abriendo (conexión, canal) o su canal se acaba de cerrar.
        Inactivo,

        // Canal abierto pero sin inicializar, el comando es el que ocupa el shell y su timeout no ha vencido: sin el comando
        // enviado, el shell aún se inicializa; con él enviado, se está interrumpiendo o cerrando.
        ActivoConElComando,

        // Como ActivoConElComando, pero con el shell ya inicializado (SesionShell.IsShellInicializado): sin el comando
        // enviado, el comando acaba de empezar y su envío está en curso (bajo carga puede durar algo).
        InicializadoConElComando
    }
}
