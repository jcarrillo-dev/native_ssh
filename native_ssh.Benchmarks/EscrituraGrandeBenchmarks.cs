using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BenchmarkDotNet.Attributes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Transferencia;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Transporte;

namespace NativeSsh.Benchmarks
{
    // ESC: lo que hace native_ssh en local con el mensaje de un ssh_write_file, desde la línea ya leída hasta lo que se envía
    // (sin la red). Por el shell: el SDK deserializa el mensaje (copias P/W/E y el string del contenido, S), la herramienta
    // crea sus bytes UTF-8, sus huellas (sha256 y cksum) y el script con el base64 del contenido en sus datos
    // (ScriptEscritura), y el protocolo del PTY escribe lo que evalúa el shell (E, V, el lanzador y T) y las líneas del
    // script, sus argumentos y sus datos (EscribirComando con la herramienta). Con volcado: por encima del umbral, el
    // transporte vuelca el contenido al archivo efímero de la bandeja, el SDK deserializa un mensaje pequeño y la subida lee
    // el archivo para sus sha256 (TrozosTransferencia.Calcular); por debajo, el camino por el shell. Los tamaños por encima
    // del umbral por el shell son solo la referencia: el producto ya no los manda por ahí.
    // El texto: líneas ASCII con '\n' (escapado como \n en JSON), como un archivo de configuración o código.
    [WarmupCount(2)]
    [IterationCount(8)]
    public class EscrituraGrandeBenchmarks
    {
        private static readonly Guid Id = Guid.Parse("0123456789abcdef0123456789abcdef");
        private static readonly Guid Centinela = Guid.Parse("fedcba9876543210fedcba9876543210");
        private static readonly IdentidadShell Identidad = new(123456, 789, Guid.Parse("fedcba9876543210fedcba9876543210"));
        private static readonly RutasShell Rutas = new("/usr/bin/bash", "/usr/bin/env", "/usr/bin/base64", "/usr/bin/stty", "500:5:bf:8a3b:3:1c:7f:15:4:0:1:0:11:13:1a:0:12:f:17:16:0:0:0");

        private readonly ArrayBufferWriter<byte> _pty = new(1024 * 1024);
        private byte[] _linea = [];
        private byte[] _trabajo = [];
        private string _bandeja = "";
        private ContenidosEntrantes _contenidos = null!;

        [Params(1024, 64 * 1024, 700 * 1024, 5 * 1024 * 1024, 50 * 1024 * 1024)]
        public int Bytes { get; set; }

        [GlobalSetup]
        public void Preparar()
        {
            StringBuilder texto = new(Bytes + 64);
            while (texto.Length < Bytes)
                _ = texto.Append("linea de prueba 0123456789 abcdefghijklmnopqrstuvwxyz\n");
            texto.Length = Bytes;
            JsonObject mensaje = new()
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 7,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "ssh_write_file",
                    ["arguments"] = new JsonObject { ["destino"] = "ana@servidor", ["ruta"] = "/srv/app/config.txt", ["contenido"] = texto.ToString(), ["overwrite"] = true }
                }
            };
            _linea = Encoding.UTF8.GetBytes(mensaje.ToJsonString());
            _trabajo = GC.AllocateArray<byte>(_linea.Length, pinned: true);
            _bandeja = Directory.CreateTempSubdirectory("ns_bench_esc_").FullName;
            _contenidos = new ContenidosEntrantes(() => BandejaLocal.Crear(_bandeja, Path.GetTempPath(), Environment.UserName));
        }

        [GlobalCleanup]
        public void Limpiar() => Directory.Delete(_bandeja, recursive: true);

        // El camino por el shell (antes de ESC, y después por debajo del umbral). Devuelve lo escrito en el PTY.
        [Benchmark(Baseline = true)]
        public int PorElShell() => PorElShell(_linea);

        // Lo que hace ahora el producto: volcado por encima del umbral, el shell por debajo.
        [Benchmark]
        public long ConVolcado()
        {
            _linea.CopyTo(_trabajo, 0);
            int longitud = _trabajo.Length;
            ContenidoVolcado? volcado = _contenidos.Volcar(_trabajo, ref longitud);
            if (volcado is null)
                return PorElShell(_trabajo);

            try
            {
                JsonRpcMessage? deserializado = (JsonRpcMessage?)JsonSerializer.Deserialize(_trabajo.AsSpan(0, longitud), McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(JsonRpcMessage)));
                string marca = ((JsonRpcRequest)deserializado!).Params!["arguments"]!["contenido"]!.GetValue<string>();
                HuellaArchivo huella = TrozosTransferencia.Calcular(volcado.Archivo, volcado.Longitud, 8 * 1024 * 1024, static _ => { }, CancellationToken.None);
                return huella.Tamano + marca.Length;
            }
            finally
            {
                _contenidos.Soltar(volcado);
            }
        }

        private int PorElShell(byte[] linea)
        {
            JsonRpcMessage? deserializado = (JsonRpcMessage?)JsonSerializer.Deserialize(linea, McpJsonUtilities.DefaultOptions.GetTypeInfo(typeof(JsonRpcMessage)));
            // Como el SDK al enlazar el argumento: el string del contenido.
            string contenido = ((JsonRpcRequest)deserializado!).Params!["arguments"]!["contenido"]!.GetValue<string>();
            byte[] bytes = Encoding.UTF8.GetBytes(contenido);
            // Como al enviarlo SesionShell: el script por el lanzador y el base64 del contenido en sus líneas de datos.
            ScriptHerramienta herramienta = HerramientasSsh.ScriptEscritura("'/srv/app/config.txt'", bytes, isSudo: false, isSobrescribir: true, "0123456789abcdef0123456789abcdef");
            _pty.ResetWrittenCount();
            ConstructorComando.EscribirComando(herramienta.Script, Id, Centinela, _pty, Identidad, Rutas, "/srv/app", herramienta, new EntornoHerramienta(EntornoHerramienta.PathPorDefecto, "/home/ana"), isHerramienta: true);
            return _pty.WrittenCount;
        }
    }
}
