namespace NativeSsh.Seguridad
{
    // Al arrancar, en Linux marca el proceso como no volcable para impedir que otros procesos del mismo usuario lean su
    // memoria o su entorno por /proc y evitar volcados de memoria. En otros sistemas no hace nada: la implementación de cada
    // sistema se elige al compilar (ProteccionMemoria.<Sistema>.cs).
    internal static partial class ProteccionMemoria
    {
        // Interruptor solo para las pruebas que escanean la memoria o descriptores del binario: únicamente el valor exacto "1"
        // omite el bloqueo en Linux.
        internal const string VariablePermitirVolcadosPrueba = "NATIVE_SSH_PRUEBAS_PERMITIR_VOLCADOS";

        // null si se aplicó o si el sistema no tiene el mecanismo; con el interruptor de las pruebas o si el sistema lo rechazó
        // (p. ej. un filtro seccomp que no deja tocar ese atributo), el aviso que el servidor escribe en su salida de errores:
        // la protección falta y quien lo lanza tiene que saberlo (una configuración copiada de las pruebas no la deja apagada
        // sin que se vea).
        public static string? DesactivarVolcados() => DesactivarVolcadosDelSistema();

        internal const string AvisoInterruptorPruebas =
            $"{VariablePermitirVolcadosPrueba}=1 (el interruptor de las pruebas): native_ssh no se marca como no volcable, y otros procesos de este usuario pueden leer su memoria y su entorno, donde están las credenciales. Quítala si no estás pasando las pruebas.";

        internal static string AvisoSinProteccion(int error) =>
            $"No se pudo marcar el proceso de native_ssh como no volcable (prctl(PR_SET_DUMPABLE, 0) falló con errno {error}): otros procesos de este usuario pueden leer su memoria y su entorno, donde están las credenciales. native_ssh sigue arrancando.";

        private static partial string? DesactivarVolcadosDelSistema();
    }
}
