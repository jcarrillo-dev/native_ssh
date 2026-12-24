using System.ComponentModel;
using JCarrillo.AOT.Core.Colecciones.Pooled.Ref;
using ModelContextProtocol.Server;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;

namespace NativeSsh.Herramientas
{
    public sealed partial class HerramientasSsh
    {
        private const int MaxPeticionesEnEstado = 20;

        [McpServerTool(Name = "ssh_status", ReadOnly = true, Idempotent = true)]
        [Description("Estado de las sesiones abiertas y de los últimos comandos (como mucho los 20 más recientes, sin su salida; de las herramientas que van por el shell, «[herramienta] ruta», una entrada por llamada). isSinPerfil=true: los shells de esa sesión se abren sin ~/.profile ni ~/.bashrc (ssh_reset_shell con sinPerfil=true). 'escrituraBloqueada', si aparece en una sesión, dice que una escritura a su shell lleva segundos sin que el servidor la acepte y qué hacer (ssh_disconnect la libera). Si hay destinos en modo solo lectura, 'soloLectura' lista los configurados (origen: configurado; configuración local NATIVE_SSH_SOLO_LECTURA, que no se puede cambiar desde aquí) y 'soloLecturaEnSesion' los marcados con ssh_set_readonly (origen: activado en esta sesión; tampoco se quitan desde aquí); 'soloLecturaDesactivado', si aparece, dice que la lista configurada existe pero está DESACTIVADA (NATIVE_SSH_SOLO_LECTURA_ACTIVO=false: esos destinos admiten escrituras); 'resolucionesSinTerminar', si aparece, los procesos que resolvían sus nombres y no murieron al matarlos: díselo al usuario. Cada sesión lleva isSoloLectura: con true, ssh_exec, ssh_input, ssh_write_file, ssh_replace_file_content y ssh_upload_file se rechazan para ese destino, o al menos para el alias que lo hace de solo lectura, mientras la configuración de ssh de ese alias no cambie (usa las de lectura). Si cambió con la sesión abierta (otro HostName, User, Port o IdentityFile), una escritura con ese alias usa la sesión que corresponde a la configuración nueva y su resultado puede ser otro: vale lo que responda la herramienta de escritura, que lo comprueba en cada llamada. Si la configuración de ssh de ese alias pudo cambiar con la sesión abierta, NO te fíes de isSoloLectura para ese alias: atente a lo que responda la herramienta de escritura y, si la rechaza, no reintentes ni busques otra vía. Cuentan el destino de la sesión, la dirección a la que está conectada y sus alias (con un alias en 'destino', solo ese; sin 'destino', todos los alias con que se usó la sesión): una sesión conectada a una máquina de solo lectura lo sigue siendo aunque el nombre apunte ya a otra. Con usuario@servidor[:puerto] en 'destino' no cuenta ningún alias y solo lleva isSoloLectura la sesión que usaría una escritura con ese mismo texto (la de las claves de ese destino): dice exactamente si esa escritura se rechaza. Las otras sesiones listadas de ese destino son de otras claves (de un alias con otro IdentityFile): esa escritura no las usa y van sin isSoloLectura; para ellas, usa su alias en 'destino'. En los demás casos, sin isSoloLectura no se puede saber sin resolver un nombre y cada una de esas herramientas lo comprueba en cada llamada.")]
        public ResultadoEstado Estado(
            [Description("Filtrar por destino (opcional): un alias de ~/.ssh/config muestra solo las sesiones de ese alias con su usuario y puerto (usuario@alias o alias:puerto con otros son otro destino; 'aviso' nombra las suyas que siguen abiertas para otro usuario o puerto, con qué destino cerrarlas y qué más cerraría ese destino); usuario@servidor[:puerto], todas las de ese destino.")] string? destino = null,
            CancellationToken cancellationToken = default)
        {
            DepuracionInterna.Escribir($"destino={destino}");
            DestinoSsh? filtro = string.IsNullOrWhiteSpace(destino) ? null : gestor.ParsearDestino(destino);
            bool isSinFiltro = filtro is null;
            DestinosSoloLectura soloLectura = opciones.SoloLectura;
            DestinosSoloLectura enSesion = opciones.SoloLecturaEnSesion;
            bool hasSoloLectura = !soloLectura.IsVacio;
            bool hasEnSesion = !enSesion.IsVacio;
            SesionShell[] seleccionadas = isSinFiltro ? gestor.ListarSesiones() : gestor.Seleccionar(filtro!.Value);
            string[][] alias = new string[seleccionadas.Length][];
            bool?[] isSoloLectura;
            using (PooledListRef<ConsultaSinRed> consultas = new())
            {
                for (int i = 0; i < seleccionadas.Length; i++)
                {
                    SesionShell s = seleccionadas[i];
                    alias[i] = gestor.AliasDe(s);
                    // Como una escritura con el texto del filtro: con un alias, cuenta ese texto pedido; con usuario@servidor:puerto,
                    // ninguno (no los alias con que se ha usado la sesión). Sin filtro, los alias con que se ha usado la sesión.
                    string[] textosPedidos = isSinFiltro ? alias[i] : filtro!.Value.Alias is { } aliasFiltro ? [aliasFiltro] : [];
                    consultas.Add(new ConsultaSinRed(s.Destino, s.Extremo, textosPedidos));
                }

                // Las entradas se leen con la configuración de ssh una vez para todas las sesiones.
                isSoloLectura = hasSoloLectura ? soloLectura.IsSoloLecturaSinRed(consultas.Span) : new bool?[seleccionadas.Length];
                // Lo activado en esta sesión cuenta igual: true si alguna lista lo da por seguro; null si alguna no lo sabe aún.
                if (hasEnSesion)
                {
                    bool?[] delCliente = enSesion.IsSoloLecturaSinRed(consultas.Span);
                    for (int i = 0; i < isSoloLectura.Length; i++)
                        isSoloLectura[i] = !hasSoloLectura ? delCliente[i]
                            : isSoloLectura[i] == true || delCliente[i] == true ? true
                            : isSoloLectura[i] is null || delCliente[i] is null ? null
                            : false;
                }
            }

            EstadoSesion[] sesiones = new EstadoSesion[seleccionadas.Length];
            for (int i = 0; i < seleccionadas.Length; i++)
            {
                SesionShell s = seleccionadas[i];
                // Con usuario@servidor:puerto se listan las sesiones de ese destino con cualquier lista de claves, pero una
                // escritura con ese texto solo usa la de sus claves (ClaveSesion): las demás van sin isSoloLectura.
                bool isOtrasClaves = filtro is { Alias: null } porServidor && !string.Equals(s.Destino.ClaveSesion, porServidor.ClaveSesion, StringComparison.Ordinal);
                sesiones[i] = new EstadoSesion(s.Destino.Clave, s.IsConectada, s.IsShellActivo, s.ComandosEjecutados, s.ConexionesAbiertas, s.ComandosEnCola, s.PeticionActual?.IdTexto, s.CanalesExecActivos, alias[i].Length == 0 ? null : alias[i], s.Destino.Identidades, isOtrasClaves ? null : isSoloLectura[i], s.IsSinPerfil ? true : null, DescribirTemporalesSubida(s), s.AvisoEscrituraBloqueada, s.AvisoUnaSesionPorConexion);
            }

            // ListarPeticiones ya viene ordenada de más reciente a más antigua: basta un contador. De las peticiones de una misma
            // llamada a una herramienta (Peticion.Grupo) sale solo la más reciente, con su estado: una entrada por llamada.
            using PooledListRef<ResumenPeticion> peticiones = new();
            using PooledListRef<ResumenTransferencia> transferencias = new();
            HashSet<Guid> grupos = [];
            foreach (Peticion p in gestor.ListarPeticiones())
            {
                bool isDelFiltro = isSinFiltro || GestorSesiones.IsDelDestino(p, filtro!.Value);
                if (isDelFiltro && p.Transferencia is { } transferencia && transferencias.Tamaño < MaxPeticionesEnEstado)
                {
                    // Origen, destino y resultado los resolvió o escribió el servidor y no pasan por Recortar: con los secretos de
                    // la sesión de la petición también si ssh_status no la elige. IsDelDestino no es el criterio de Seleccionar:
                    // una petición hecha con un alias que la sesión ya no recuerda (pasado el tope) se lista por su alias, y la
                    // sesión no se elige si la configuración del alias cambió después. La pista del tope la elige (y la anota) por
                    // su usuario@servidor:puerto solo si un destino escrito admite ese texto: no con un User de la configuración
                    // que no admite ('ana+x'). Esta anotación no depende de ella.
                    ContextoTapado.Anotar(p.SecretosSesion);
                    transferencias.Add(ResumirTransferencia(p, transferencia));
                }

                // El estado y el código, del mismo instante (Codigo con el estado ya leído).
                if (isDelFiltro && peticiones.Tamaño < MaxPeticionesEnEstado && (p.Grupo is not { } grupo || grupos.Add(grupo)))
                {
                    // Antes de leer nada de ella, como las transferencias: si su sesión sigue abierta, su cierre espera a esta
                    // llamada (o la respuesta falla cerrada); si ya se liberó, lo que se lee ya está sellado.
                    ContextoTapado.Anotar(p.SecretosSesion);
                    EstadoPeticionEnum estado = p.Estado;
                    peticiones.Add(new ResumenPeticion(p.IdTexto, p.Destino.Clave, estado, Codigo(p, estado), RecortarDescripcion(p), Math.Round(p.TiempoEjecucion.TotalSeconds, 1)));
                }
            }

            string? aviso = filtro is { Alias: not null } conAlias ? TextoPistas(conAlias, gestor.BuscarPistasAlias(conAlias), gestor) : null;
            string[] sinTerminar = hasSoloLectura || hasEnSesion ? soloLectura.ResolucionesSinTerminar() : [];
            // Los known_hosts se vuelven a mirar aquí: el aviso sale (o se quita) también sin haber conectado.
            _permisos.RevisarKnownHosts(opciones.RutasKnownHosts, null, cancellationToken);
            return new ResultadoEstado(sesiones, peticiones.Span.ToArray(), aviso, hasSoloLectura ? soloLectura.Entradas.ToArray() : null, sinTerminar.Length > 0 ? sinTerminar : null, hasEnSesion ? enSesion.Entradas.ToArray() : null, opciones.SoloLecturaDesactivada is { Length: > 0 } desactivada ? DescribirSoloLecturaDesactivada(desactivada) : null, transferencias.Tamaño > 0 ? transferencias.Span.ToArray() : null, _permisos.Avisos.Listar());
        }

        internal static string DescribirSoloLecturaDesactivada(string[] entradas) =>
            $"solo lectura configurado para {string.Join(", ", entradas)} pero DESACTIVADO ({DestinosSoloLectura.VariableActivo}=false): esos destinos admiten escrituras; para volver a protegerlos, el usuario pone {DestinosSoloLectura.VariableActivo}=true y reconecta native_ssh.";

        // Las rutas, la verificación y el resultado los resolvió o los escribió el servidor: con la sesión para citarlos, tomada
        // antes de leerlos (Peticion.SesionParaCitar).
        private static ResumenTransferencia ResumirTransferencia(Peticion peticion, EstadoTransferencia estado)
        {
            SecretosSesion? sesion = peticion.SesionParaCitar();
            long total = estado.Total;
            return new ResumenTransferencia(
                peticion.IdTexto,
                peticion.Destino.Clave,
                estado.IsSubida ? "subida" : "bajada",
                Peticion.CitarEnJson(estado.Origen, sesion),
                Peticion.CitarEnJson(estado.Destino, sesion),
                peticion.Estado,
                estado.Fase,
                estado.Bytes,
                total < 0 ? null : total,
                estado.Porcentaje,
                peticion.IsFinalizada ? null : estado.BytesPorSegundoMedia,
                peticion.IsFinalizada ? null : estado.BytesPorSegundoReciente,
                peticion.IsFinalizada ? null : estado.SegundosRestantes,
                estado.Via,
                estado.Reutilizados > 0 ? estado.Reutilizados : null,
                Peticion.CitarEnJson(estado.Verificacion, sesion),
                Peticion.CitarEnJson(estado.Resultado, sesion),
                Math.Round(peticion.TiempoEjecucion.TotalSeconds, 1));
        }

        // ssh_status: los temporales de subida que la sesión sabe que siguen en el servidor (null si ninguno). Su ruta la dio el
        // servidor (el directorio y el nombre que lista el script de preparación): se tapa con los secretos de la sesión y de las
        // abiertas viéndolos a través de un control o de una secuencia de escape (FiltroTapado.TaparCon) antes de que el JSON la
        // escape; después, la respuesta ya no reconocería un secreto partido por ellos y salían sus trozos.
        private static string[]? DescribirTemporalesSubida(SesionShell sesion)
        {
            ParcialRemoto[] parciales = sesion.ParcialesRemotos;
            if (parciales.Length == 0)
                return null;

            string[] textos = new string[parciales.Length];
            for (int i = 0; i < parciales.Length; i++)
                textos[i] = NativeSsh.Transporte.FiltroTapado.TaparCon(parciales[i].Bytes >= 0 ? $"{parciales[i].Ruta} ({parciales[i].Bytes} bytes; {parciales[i].Destino})" : $"{parciales[i].Ruta} ({parciales[i].Destino})", sesion.Secretos);
            return textos;
        }
    }
}
