using System.Buffers;

namespace NativeSsh.Protocolo.Comando
{
    // Marcas del protocolo (ConstructorComando; las lee EscanerMarcador): "__NS" + una letra + "_" + id (32 hex minúsculas) +
    // ... + "__". La de fin, "__NSX_<id>_<código>__" (código de 1-3 dígitos; la línea de inicialización puede llevar además,
    // entre el código y el "__" final, "_" + un recuento de 1-6 dígitos); la de inicio, "__NSS_<id>__" o "__NSS_<id>_<código>__"
    // (no se ejecutó, por esa causa); el recuento de lo tecleado que descartó la cola anterior o la red, "__NSN_<id>_<n>__"
    // (como mucho MaxLineasDescartadas); y la vuelta al prompt de la red, "__NSR_<id de la red>__".
    public static class MarcadorFin
    {
        public const int LongitudCabecera = 6;
        public const int LongitudId = 32;
        public const int MaxDigitosCodigo = 3;
        public const int MaxDigitosDescartadas = 6;
        public const int MaxLineasDescartadas = 999_999;
        public const int MaxLongitud = LongitudCabecera + LongitudId + 1 + MaxDigitosCodigo + 1 + MaxDigitosDescartadas + 2;

        // Código con que termina la espera cuando bash abandonó la línea del comando (la red volvió al prompt tras la marca de
        // inicio, sin marcador final: EscanerMarcador). No lo imprime el shell: fuera de los códigos de los marcadores.
        public const int CodigoLineaAbandonada = 1000;

        // Código del marcador cuando la línea la ejecutó un shell distinto del de la sesión (IdentidadShell): fuera del rango
        // de los códigos de salida (0-255), así que ningún comando puede devolverlo.
        public const int CodigoShellAnidado = 999;

        // Código de C# (no lo imprime el shell) cuando llega el marcador final sin la marca de inicio: E no imprimió nada que
        // evaluar (la carga no llegó entera o era otra, o no la leyó el shell de la sesión), así que el comando no se ejecutó
        // (SesionShell.MensajeEnvioIncompleto).
        public const int CodigoEnvioIncompleto = 997;

        // Los de la marca de inicio (ConstructorComando: V), cuando el comando no se ejecutó.
        // El directorio esperado ya no existe (CodigoDirectorioInexistente) o existe pero no es un directorio o no se puede
        // atravesar (CodigoDirectorioSinPaso): SesionShell.MensajeDirectorioPerdido.
        public const int CodigoDirectorioInexistente = 995;
        public const int CodigoDirectorioSinPaso = 994;

        // El directorio existe y se puede atravesar pero el del shell (/proc/<pid>/cwd) no es él tras el 'cd' ('cd' desactivado
        // o sustituido): SesionShell.MensajeFueraDelDirectorio.
        public const int CodigoFueraDelDirectorio = 993;

        // V no es hijo directo del shell de la sesión: lo que evaluó el shell no lanzó V como lo envió native_ssh ('eval'
        // sustituido, o la línea la ejecuta otro proceso): SesionShell.MensajeEvalNoFiable.
        public const int CodigoEvalNoFiable = 992;

        // Código de C# (no lo imprime el shell) cuando un comando depende del directorio de trabajo, no hay ninguno fijado con
        // ssh_set_cwd y la conexión no tiene directorio de partida (SesionShell.MensajeSinDirectorioInicial): no se envía.
        public const int CodigoSinDirectorioInicial = 991;

        public static ReadOnlySpan<byte> Cabecera => "__NSX_"u8;

        // Lo común a todas las marcas, antes de su letra.
        public static ReadOnlySpan<byte> Prefijo => "__NS"u8;

        // El id de los recuentos de la red del prompt (ConstructorComando.IdRecuentoRed).
        public static ReadOnlySpan<byte> IdCeros => "00000000000000000000000000000000"u8;

        public static void EscribirId(Guid id, IBufferWriter<byte> escritor)
        {
            _ = id.TryFormat(escritor.GetSpan(LongitudId), out int escritos, "N");
            escritor.Advance(escritos);
        }
    }
}
