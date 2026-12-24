using System.ComponentModel;
using NativeSsh.Comun;

namespace NativeSsh.Herramientas.Core
{
    // Respuesta de ssh_exec, ssh_output, ssh_input y ssh_cancel. No se serializa entera: va en dos bloques de texto MCP
    // (HerramientasSsh.DosBloques), primero el control (ControlComando, todo menos la salida) y después la salida tal cual.
    public sealed record ResultadoComando(
        string Id,
        string Destino,
        EstadoPeticionEnum Estado,
        int? CodigoSalida,
        string Salida,
        long DesdeByte,
        long SiguienteByte,
        bool HasMasSalida,
        bool HasSalidaDescartada,
        double SegundosEjecucion,
        double? SegundosSinSalida,
        string? Aviso,
        string? Archivo = null,
        long? Lineas = null,
        long? Bytes = null)
    {
        public ControlComando Control() => new(Id, Destino, Estado, CodigoSalida, DesdeByte, SiguienteByte, HasMasSalida, HasSalidaDescartada, SegundosEjecucion, SegundosSinSalida, Archivo, Lineas, Bytes, Aviso);
    }

    // Bloque 1 (control) de la respuesta de ssh_exec, ssh_output, ssh_input y ssh_cancel: JSON compacto en una sola línea, que
    // va primero para que sea la primera línea del archivo cuando el cliente vuelca la respuesta a disco. La salida va en el
    // bloque 2, sin escapar: dentro del JSON el cliente veía '\n', '\"' y '\\', y las tablas anchas llegaban en una línea.
    // Archivo, Lineas y Bytes: solo con ssh_exec y guardarSalida=true (la salida está en ese archivo del servidor; el bloque 2
    // lleva sus primeras líneas); null (no se escriben) en el resto o mientras no se conocen.
    public sealed record ControlComando(
        string Id,
        string Destino,
        EstadoPeticionEnum Estado,
        int? CodigoSalida,
        long DesdeByte,
        long SiguienteByte,
        bool HasMasSalida,
        bool HasSalidaDescartada,
        double SegundosEjecucion,
        double? SegundosSinSalida,
        string? Archivo,
        long? Lineas,
        long? Bytes,
        string? Aviso);

    // ssh_status: una sesión. EscrituraBloqueada: el aviso de una escritura a su shell que lleva UmbralAvisoEscrituraBloqueada
    // sin que el servidor la acepte, la del shell vigente o la de una entrada que sigue dentro de un shell anterior
    // (SesionShell.AvisoEscrituraBloqueada); null (no se escribe) si no la hay. UnaSesionPorConexion: que el servidor solo
    // admite una sesión por conexión y la ocupa el shell (SesionShell.AvisoUnaSesionPorConexion); null si no se ha visto.
    public sealed record EstadoSesion(
        string Destino,
        bool IsConectada,
        bool IsShellActivo,
        long ComandosEjecutados,
        int ConexionesAbiertas,
        int ComandosEnCola,
        string? PeticionActual,
        int CanalesExecActivos,
        string[]? Alias = null,
        string[]? IdentityFile = null,
        bool? IsSoloLectura = null,
        bool? IsSinPerfil = null,
        string[]? TemporalesSubida = null,
        string? EscrituraBloqueada = null,
        string? UnaSesionPorConexion = null);

    public sealed record ResumenPeticion(
        string Id,
        string Destino,
        EstadoPeticionEnum Estado,
        int? CodigoSalida,
        string Comando,
        double SegundosEjecucion);

    // Aviso: con un alias, sus sesiones para otro usuario o puerto y las de sesiones llenas que no lo guardaron, con qué
    // destino cerrarlas y qué más cerraría cada uno (null si no hay). SoloLectura: las entradas de NATIVE_SSH_SOLO_LECTURA
    // (null si no hay). En cada sesión, IsSoloLectura es true o false si ya se sabe sin esperar al DNS y null si aún no (o
    // si no hay modo solo lectura). ResolucionesSinTerminar: los procesos de resolución de nombres de esa comprobación que no
    // murieron con SIGKILL y siguen vivos (Linux: ResolutorEnProceso; null si no hay).
    // SoloLecturaEnSesion: las entradas que activó el cliente con ssh_set_readonly (null si no hay); IsSoloLectura de cada
    // sesión cuenta las dos listas.
    // Transferencias: las de ssh_upload_file y ssh_download_file en curso o recientes (null si no hay).
    // AvisosSeguridad: lo de la configuración local que no impide trabajar pero hay que decir al usuario (un known_hosts que
    // otros pueden modificar; en WSL2, claves en el disco de Windows), mientras siga siendo cierto (null si no hay).
    public sealed record ResultadoEstado(EstadoSesion[] Sesiones, ResumenPeticion[] Peticiones, string? Aviso = null, string[]? SoloLectura = null, string[]? ResolucionesSinTerminar = null, string[]? SoloLecturaEnSesion = null, string? SoloLecturaDesactivado = null, ResumenTransferencia[]? Transferencias = null, string[]? AvisosSeguridad = null);

    // ssh_status: una transferencia de ssh_upload_file o ssh_download_file en curso o reciente (Peticion.Transferencia).
    // Bytes: los que ya están en su sitio (también los reaprovechados al reanudar, BytesReanudados); las velocidades, en
    // bytes por segundo de lo transferido ahora (media desde que empezó a moverse y de los últimos 5 s); SegundosRestantes, a
    // la velocidad reciente. Verificacion y Resultado, al terminar.
    public sealed record ResumenTransferencia(
        string Id,
        string Destino,
        string Direccion,
        string Origen,
        string DestinoArchivo,
        EstadoPeticionEnum Estado,
        string Fase,
        long Bytes,
        long? BytesTotales,
        double? Porcentaje,
        double? BytesPorSegundoMedia,
        double? BytesPorSegundoReciente,
        double? SegundosRestantes,
        string? Via,
        long? BytesReanudados,
        string? Verificacion,
        string? Resultado,
        double SegundosEjecucion);

    public sealed record ResultadoAccion(string Destino, bool IsHecho, string Mensaje);

    // ssh_stat. Existe: null solo en una entrada de 'rutas' que falló (Error lleva el motivo).
    public sealed record ResultadoMetadatos(
        string Ruta,
        bool? Existe,
        string? Mensaje = null,
        string? Tipo = null,
        long? TamanoBytes = null,
        string? TamanoHumano = null,
        string? Permisos = null,
        string? UltimaModificacion = null,
        string? Propietario = null,
        string? Grupo = null,
        string? DestinoEnlace = null,
        string? Error = null);

    // ssh_stat con 'rutas': una entrada por ruta, en el orden pedido.
    public sealed record ResultadoMetadatosVarios(ResultadoMetadatos[] Entradas);

    // ssh_write_file y ssh_replace_file_content. Bytes: tamaño escrito (anexado, o archivo final en un reemplazo).
    // Reemplazos: solo ssh_replace_file_content. IsAtomica: false si se sobrescribió en el sitio o se anexó.
    public sealed record ResultadoEscritura(string Ruta, long Bytes, int? Reemplazos, bool IsAtomica, string Mensaje);

    // Una edición de ssh_replace_file_content con 'ediciones' (CI5): se busca en todo el archivo, tras aplicar las anteriores.
    // ReplacementContent es obligatorio (está en 'required' del esquema), pero el JSON del cliente puede omitirlo o traerlo
    // nulo: la herramienta lo rechaza antes de enviar nada.
    [Description("Sin rango de líneas: las ediciones se aplican en orden, cada una buscada en todo el archivo tras aplicar las anteriores")]
    public sealed record EdicionTexto(
        [property: Description("Texto exacto a reemplazar (incluyendo espacios e indentación). No puede estar vacío.")] string TargetContent,
        [property: Description("Nuevo texto que reemplazará a targetContent. Obligatorio (\"\" para borrar targetContent).")] string? ReplacementContent,
        [property: Description("Si es true, reemplaza todas las apariciones de targetContent; por defecto false (falla si aparece más de una vez).")] bool AllowMultiple = false);

    // ssh_set_cwd. Directorio: ruta absoluta fijada, o null si se restableció a $HOME.
    public sealed record ResultadoDirectorioTrabajo(string Destino, string? Directorio, string Mensaje);
}
