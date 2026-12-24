using System.Buffers;
using System.Linq;
using System.Text;
using NativeSsh.Herramientas;
using NativeSsh.Protocolo.Comando;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // Lo que analiza y ejecuta el shell de la sesión, compuesto por los constructores reales (no los scripts de los procesos
    // limpios, que van entre comillas simples): las líneas de la apertura tras el 'exec bash' (las dos primeras las ejecuta el
    // shell de login), la red y G, la línea de un comando (de ssh_exec con directorio y sin él, de una herramienta, de la
    // fijación de ssh_set_cwd y de guardarSalida) con lo que imprime E (el 'cd' al directorio, V y el comando) y la
    // recuperación tras Ctrl+C.
    // El texto del cliente es ComandoCliente: no es del protocolo.
    internal static partial class TextosDelShell
    {
        internal const string ComandoCliente = "__CLIENTE__";

        private static readonly RutasShell Rutas = new("/usr/bin/bash", "/usr/bin/env", "/usr/bin/base64", "/usr/bin/stty", "500:5:bf:8a3b:3:1c:7f:15:4:0:1:0:11:13:1a:0:12:f:17:16:0:0:0", "/usr/bin/sudo", "ana");
        private static readonly IdentidadShell Identidad = new(4242, 4241, IdentidadShell.NuevoTestigo());

        private static string Escrito(Action<IBufferWriter<byte>> escribir)
        {
            ArrayBufferWriter<byte> escritor = new();
            escribir(escritor);
            return Encoding.UTF8.GetString(escritor.WrittenSpan);
        }

        // La línea del envío y, detrás, lo que E imprime para que el shell lo evalúe: lo de la carga (el 'cd' al directorio,
        // si lo hay, y V y el "eval" del comando), que viaja en base64 en las líneas de datos.
        private static string Comando(string comando, string? esperado, bool isHerramienta = false) => Comando(comando, null, esperado, isHerramienta);

        // El script de una herramienta va por el lanzador, como al enviarlo SesionShell.
        private static string Comando(ScriptHerramienta herramienta, string? esperado) => Comando(herramienta.Script, herramienta, esperado, isHerramienta: true);

        private static string Comando(string comando, ScriptHerramienta? herramienta, string? esperado, bool isHerramienta)
        {
            string envio = Escrito(e => ConstructorComando.EscribirComando(comando, Guid.NewGuid(), Guid.NewGuid(), e, Identidad, Rutas, esperado, herramienta, new EntornoHerramienta("/usr/bin:/bin", "/home/ana"), isHerramienta));
            string[] lineas = envio.Split('\n');
            string nonce = lineas.First(l => l.Length > 34 && l[33] == ':')[1..33];
            string carga = Encoding.UTF8.GetString(Convert.FromBase64String(string.Concat(lineas.Where(l => l.Length > 34 && l[33] == ':').Select(l => l[34..]))));
            string separador = $"\n{nonce}\n";
            int inicio = carga.IndexOf(separador, StringComparison.Ordinal) + separador.Length;
            return $"{envio}\n{carga[inicio..^(nonce.Length + 1)].Replace(separador, "\n", StringComparison.Ordinal)}";
        }

        internal static string LineaInicializacion() => Escrito(e => ConstructorComando.EscribirLineaInicializacion(Guid.NewGuid(), e));

        internal static string LineaCaptura() => Escrito(e => ConstructorComando.EscribirCapturaPath(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), e, "ana"));

        // Lo que corre antes de la captura (la inicialización y la sincronización): solo cuentan las funciones que quita la
        // línea de inicialización, y en modo POSIX (lo deja así hasta la captura).
        internal static bool IsAntesDeLaCaptura(string origen) => origen is "Inicializacion" or "ReenvioInicializacion" or "Sincronizacion";

        internal static IEnumerable<(string Origen, string Texto)> Todos()
        {
            Guid centinela = Guid.NewGuid();
            string inicializacion = Escrito(e => ConstructorComando.EscribirInicializacion(Guid.NewGuid(), e));
            yield return ("Inicializacion", inicializacion[(inicializacion.IndexOf(" exec env", StringComparison.Ordinal) + 1)..].Split('\n', 2)[1]);
            yield return ("ReenvioInicializacion", Escrito(e => ConstructorComando.EscribirReenvioInicializacion(Guid.NewGuid(), centinela, e)));
            yield return ("Sincronizacion", Escrito(e => ConstructorComando.EscribirSincronizacion(Guid.NewGuid(), centinela, e)));
            yield return ("CapturaPath", Escrito(e => ConstructorComando.EscribirCapturaPath(Guid.NewGuid(), Guid.NewGuid(), centinela, e, "ana")));
            yield return ("CapturaPathSinUsuario", Escrito(e => ConstructorComando.EscribirCapturaPath(Guid.NewGuid(), Guid.NewGuid(), centinela, e, null)));
            yield return ("Rutas", Escrito(e => ConstructorComando.EscribirRutas(Guid.NewGuid(), centinela, e, RutasShell.CandidatasSudo)));
            string red = TextoRed(centinela);
            yield return ("Red", Escrito(e => ConstructorComando.EscribirRed(Guid.NewGuid(), centinela, e, Identidad, Rutas, red)));
            yield return ("G", red);
            yield return ("Recuperacion", Escrito(e => ConstructorComando.EscribirRecuperacion(Guid.NewGuid(), centinela, e, Identidad, Rutas)));
            string exec = Comando(ComandoCliente, "/srv/app");
            yield return ("Comando", exec);
            yield return ("ComandoSinDirectorio", Comando(ComandoCliente, null));
            yield return ("Escritura", Comando(HerramientasSsh.ScriptEscritura("'/srv/app/.env'", "x\n"u8.ToArray(), isSudo: true, isSobrescribir: true, Guid.NewGuid().ToString("N")), "/srv/app"));
            yield return ("FijacionDirectorio", Comando("(( 1 ))", "/srv/app", isHerramienta: true));
            foreach ((string origen, string texto) in Guardados())
                yield return (origen, texto);
        }
    }
}
