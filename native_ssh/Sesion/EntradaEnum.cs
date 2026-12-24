namespace NativeSsh.Sesion
{
    // Qué hizo la sesión con una entrada de ssh_input (SesionShell.EnviarEntrada). Un fallo de la escritura en el canal no es
    // ninguno de estos: lanza su propio error (pudo llegar una parte).
    public enum EntradaEnum
    {
        // Escrita entera en el canal del shell.
        Enviada,

        // No se escribió nada: la petición no admite entrada en este momento (HerramientasSsh.MensajeEntradaNoEnviada).
        NoAdmitida,

        // No se escribió nada: el conjunto de solo lectura activado en la sesión cambió desde que quien llama lo comprobó
        // (ssh_set_readonly respondió mientras la entrada esperaba el candado de escritura). Hay que volver a comprobarlo.
        SoloLecturaCambiado
    }
}
