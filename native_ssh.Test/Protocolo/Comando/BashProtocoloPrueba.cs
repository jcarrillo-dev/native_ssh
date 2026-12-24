using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Test.Integracion.Infraestructura;

namespace NativeSsh.Test.Protocolo.Comando
{
    // Lo que dice un bash real de un envío del protocolo: la marca de inicio (null si no llegó; 0 si el comando se ejecuta; si
    // no, la causa), el código del marcador final (null si no llegó: el shell se cerró antes), el recuento de lo tecleado que su cola descartó al llegar el envío
    // siguiente (null si no llegó) y la salida entre la última marca anterior y su marcador final.
    internal readonly record struct EnvioBash(int? Inicio, int? Final, int? Recuento, string Salida);

    // Un bash real de la máquina abierto como el shell de la sesión (ConstructorComando): la captura (testigo, identidad y
    // rutas, leídas con IdentidadShell.TryLeer y RutasShell.TryLeer) y la red, por una tubería; después, los envíos que
    // compone la prueba. Sin terminal, 'stty -g' no da nada: se pone un estado de terminal válido en su lugar (la cola lo
    // restaura con su error a /dev/null). Es 'bash -s' y no interactivo: con una tubería por entrada, un bash interactivo
    // lee de ella a bloques y los procesos que lanza (E, la cola) no ven las líneas que ya tiene en su búfer (en la sesión
    // es un terminal, que da una línea por lectura); el no interactivo lee una tubería byte a byte. Por eso aquí no corre la
    // red del prompt (PROMPT_COMMAND), que se prueba con un terminal real en las pruebas de integración.
    internal sealed partial class BashProtocoloPrueba : IDisposable
    {
        public const string SttyGPrueba = "500:5:bf:8a3b:3:1c:7f:15:4:0:1:0:11:13:1a:0:12:f:17:16:0:0:0";

        private readonly Process _bash;
        private readonly StringBuilder _errores = new();
        private readonly string _marcaSincronia = $"__NS_SINCRONIA_{Guid.NewGuid():N}";
        private readonly TaskCompletionSource _sincronizado = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private BashProtocoloPrueba(Process bash)
        {
            _bash = bash;
            _bash.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == _marcaSincronia)
                    _ = _sincronizado.TrySetResult();
                else if (e.Data is not null)
                    lock (_errores)
                        _ = _errores.AppendLine(e.Data);
            };
            _bash.BeginErrorReadLine();
        }

        public Guid Centinela { get; } = IdentidadShell.NuevoTestigo();
        public Guid Testigo { get; } = IdentidadShell.NuevoTestigo();
        public IdentidadShell Identidad { get; private set; }
        public RutasShell Rutas { get; private set; } = null!;
        public int CodigoRed { get; private set; }
        public string SalidaCaptura { get; private set; } = string.Empty;

        public string Errores
        {
            get
            {
                lock (_errores)
                    return _errores.ToString();
            }
        }

        public static async Task<BashProtocoloPrueba> AbrirAsync(string directorio, TimeSpan limite, IReadOnlyDictionary<string, string>? entorno = null)
        {
            ProcessStartInfo inicio = new("bash", ["--norc", "--noprofile", "-s"])
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                WorkingDirectory = directorio
            };
            inicio.Environment["HOME"] = directorio;
            inicio.Environment["PS1"] = string.Empty;
            inicio.Environment["PS2"] = string.Empty;
            _ = inicio.Environment.Remove("__NS_TESTIGO");
            _ = inicio.Environment.Remove("PROMPT_COMMAND");
            foreach ((string nombre, string valor) in entorno ?? new Dictionary<string, string>())
                inicio.Environment[nombre] = valor;
            BashProtocoloPrueba bash = new(Process.Start(inicio)!);
            // Lo que escriba bash por stderr al arrancar llega antes de que lea su entrada; la marca que escribe su primera orden
            // llega detrás, en el mismo flujo: al verla, ya está todo y se quita.
            await bash.EscribirAsync(Encoding.UTF8.GetBytes($"echo {bash._marcaSincronia} >&2\n"));
            await bash._sincronizado.Task.WaitAsync(limite);
            lock (bash._errores)
                _ = bash._errores.Clear();
            await bash.CapturarAsync(limite);
            return bash;
        }

        private async Task CapturarAsync(TimeSpan limite)
        {
            Guid id = Guid.NewGuid();
            await EscribirAsync(w => ConstructorComando.EscribirCapturaPath(id, Testigo, Centinela, w));
            (SalidaCaptura, int codigo) = await LeerHastaMarcadorAsync(id, limite);
            _ = codigo.Should().Be(0);
            _ = IdentidadShell.TryLeer(Encoding.UTF8.GetBytes(SalidaCaptura), id, Testigo, out IdentidadShell identidad).Should().BeTrue(SalidaCaptura);
            Identidad = identidad;
            Guid idRutas = Guid.NewGuid();
            // Un bash de esta máquina: sudo, solo en un stub de las pruebas, nunca el del sistema.
            string[] candidatasSudo = [Path.Combine(ArnesProgramas.NuevoDirectorio(), "sudo")];
            await EscribirAsync(w => ConstructorComando.EscribirRutas(idRutas, Centinela, w, candidatasSudo));
            (string salidaRutas, int codigoRutas) = await LeerHastaMarcadorAsync(idRutas, limite);
            _ = codigoRutas.Should().Be(0);
            // Sin terminal, 'stty -g' sale vacío (el quinto campo de los ocho): se pone el de la prueba.
            string inicioRutas = $"__NSE_{idRutas:N}_\n";
            int desde = salidaRutas.IndexOf(inicioRutas, StringComparison.Ordinal) + inicioRutas.Length;
            int hasta = salidaRutas.IndexOf($"\n__NSF_{idRutas:N}_", desde, StringComparison.Ordinal);
            string[] camposRutas = salidaRutas[desde..hasta].Split('\n');
            if (camposRutas.Length == 8 && camposRutas[4].Length == 0)
                camposRutas[4] = SttyGPrueba;
            string conTerminal = string.Concat(salidaRutas.AsSpan(0, desde), string.Join('\n', camposRutas), salidaRutas.AsSpan(hasta));
            _ = RutasShell.TryLeer(Encoding.UTF8.GetBytes(conTerminal), idRutas, candidatasSudo, out RutasShell? rutas, out string motivo).Should().BeTrue(motivo);
            Rutas = rutas!;
            Guid idRed = Guid.NewGuid();
            await EscribirAsync(w => ConstructorComando.EscribirRed(idRed, Centinela, w, Identidad, Rutas, ConstructorComando.TextoRed(Centinela, Guid.NewGuid(), Identidad, Rutas)));
            (_, int red) = await LeerHastaMarcadorAsync(idRed, limite);
            CodigoRed = red;
        }

        public async Task EscribirAsync(Action<ArrayBufferWriter<byte>> accion)
        {
            ArrayBufferWriter<byte> escritor = new();
            accion(escritor);
            await EscribirAsync(escritor.WrittenMemory);
        }

        public async Task EscribirAsync(ReadOnlyMemory<byte> datos)
        {
            await _bash.StandardInput.BaseStream.WriteAsync(datos);
            await _bash.StandardInput.BaseStream.FlushAsync();
        }

        public Task<string?> LeerLineaAsync(TimeSpan limite) => _bash.StandardOutput.ReadLineAsync().WaitAsync(limite);

        // Lee línea a línea hasta el marcador final de 'id'; devuelve lo anterior (sin quitar otras marcas) y su código.
        public async Task<(string Salida, int Codigo)> LeerHastaMarcadorAsync(Guid id, TimeSpan limite)
        {
            string cabecera = $"__NSX_{id:N}_";
            StringBuilder salida = new();
            while (true)
            {
                string linea = await _bash.StandardOutput.ReadLineAsync().WaitAsync(limite)
                    ?? throw new InvalidOperationException($"bash terminó sin dar el marcador. Salida: {salida} Errores: {Errores}");
                int posicion = linea.IndexOf(cabecera, StringComparison.Ordinal);
                if (posicion < 0)
                {
                    _ = salida.Append(linea).Append('\n');
                    continue;
                }

                _ = salida.Append(linea.AsSpan(0, posicion));
                return (salida.ToString(), int.Parse(linea[(posicion + cabecera.Length)..^2].Split('_')[0], CultureInfo.InvariantCulture));
            }
        }

        // Escribe 'resto' (con la línea que termina la espera de la última cola si isConCentinela), cierra la entrada y lee
        // toda la salida hasta que bash termina: la salida y su código de salida (137 si lo mató la cola: SIGKILL).
        public async Task<(string Salida, int CodigoSalida)> TerminarAsync(ReadOnlyMemory<byte> resto, bool isConCentinela, TimeSpan limite)
        {
            Task<string> salida = _bash.StandardOutput.ReadToEndAsync();
            try
            {
                await EscribirAsync(resto);
                if (isConCentinela)
                    await EscribirAsync(Encoding.ASCII.GetBytes($"\n#{Centinela:N}\n##{Centinela:N}\n"));
                _bash.StandardInput.Close();
            }
            catch (IOException ex)
            {
                // Flujo normal: el shell ya terminó (la cola lo cerró) y la tubería no admite más.
                NativeSsh.Comun.DepuracionInterna.Escribir($"entrada cerrada por bash: {ex.Message}");
            }

            string texto = await salida.WaitAsync(limite);
            await _bash.WaitForExitAsync().WaitAsync(limite);
            return (texto, _bash.ExitCode);
        }

        [GeneratedRegex("__NS([SXN])_([0-9a-f]{32})(?:_(\\d+))?__\n?")]
        private static partial Regex Marca();

        [GeneratedRegex("__NS[SNR]_[0-9a-f]{32}(?:_\\d+)?__\n?")]
        private static partial Regex MarcaNoFinal();

        // El texto sin las marcas de inicio, de recuento ni de la red.
        public static string SinMarcas(string texto) => MarcaNoFinal().Replace(texto, string.Empty);

        // Las marcas de cada envío de 'ids', en su orden (las que no llegaron, null: las pruebas comprueban cuáles esperan).
        public static EnvioBash[] Analizar(string salida, IReadOnlyList<Guid> ids)
        {
            MatchCollection marcas = Marca().Matches(salida);
            EnvioBash[] resultado = new EnvioBash[ids.Count];
            for (int i = 0; i < ids.Count; i++)
            {
                string id = ids[i].ToString("N");
                Match? final = marcas.FirstOrDefault(m => m.Groups[1].Value == "X" && m.Groups[2].Value == id);
                Match? inicio = marcas.FirstOrDefault(m => m.Groups[1].Value == "S" && m.Groups[2].Value == id);
                Match? recuento = marcas.FirstOrDefault(m => m.Groups[1].Value == "N" && m.Groups[2].Value == id);
                int desde = final is null ? 0 : marcas.Where(m => m.Index < final.Index).Select(m => m.Index + m.Length).DefaultIfEmpty(0).Max();
                resultado[i] = new EnvioBash(
                    inicio is null ? null : inicio.Groups[3].Success ? int.Parse(inicio.Groups[3].Value, CultureInfo.InvariantCulture) : 0,
                    final is null ? null : int.Parse(final.Groups[3].Value, CultureInfo.InvariantCulture),
                    recuento is null ? null : int.Parse(recuento.Groups[3].Value, CultureInfo.InvariantCulture),
                    final is null ? string.Empty : salida[desde..final.Index]);
            }

            return resultado;
        }

        public void Dispose()
        {
            try
            {
                if (!_bash.HasExited)
                    _bash.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Flujo normal: ya había terminado.
            }

            _bash.Dispose();
        }
    }
}
