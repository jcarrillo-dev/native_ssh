using System.Linq;
using System.Reflection;
using System.Text;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // La clase de cada herramienta registrada detrás de cada llamada que cambia el estado y no se completa (un ssh_reset_shell o
    // un ssh_disconnect de su destino, un ssh_set_readonly), de una llamada a una herramienta que no existe y de una línea que el
    // transporte rechaza sin leerla: falla sin llamar a su herramienta y con qué texto, espera y llama a su herramienta (lo que no
    // envía nada al servidor ni corre en una conexión: ssh_status y ssh_set_readonly), o no espera y sigue. La tabla es la del
    // contrato (docs/herramientas.md, «Llamadas del mismo turno»), escrita aquí a mano, sin leer los predicados del filtro, y
    // recorre todas las herramientas registradas: una muestra dejaba entrar en IsSinServidor cinco herramientas con destino sin
    // que nada lo viera, y una herramienta nueva sin fila hace fallar la prueba en lugar de tomar una clase por defecto.
    public sealed partial class LlegadasPeticionesTests
    {
        // Lo que pasa con la llamada de detrás: Falla (sin llamar a su herramienta, con el texto de la de delante), EsperaYLlama
        // (espera a que la de delante termine y llama a su herramienta) o Sigue (no la espera: se llama con la de delante en curso).
        private enum DesenlaceClaseEnum
        {
            Falla,
            EsperaYLlama,
            Sigue
        }

        // Una herramienta registrada: los argumentos con que se la llama (rutas absolutas: el directorio de trabajo no cuenta aquí)
        // y su desenlace detrás de cada una de las de delante.
        private sealed record ClaseHerramienta(string Argumentos, DesenlaceClaseEnum TrasReset, DesenlaceClaseEnum TrasDesconexion, DesenlaceClaseEnum TrasSoloLectura, DesenlaceClaseEnum TrasErrata, DesenlaceClaseEnum TrasLineaSinLeer);

        private const string FraseIlegibleSetCwd = "No se ha enviado nada: una llamada lanzada antes que esta no se pudo leer y podía ser un ssh_set_cwd de ana@servidor que no se fijó";

        private const DesenlaceClaseEnum Falla = DesenlaceClaseEnum.Falla;
        private const DesenlaceClaseEnum Llama = DesenlaceClaseEnum.EsperaYLlama;
        private const DesenlaceClaseEnum Sigue = DesenlaceClaseEnum.Sigue;

        // La tabla del contrato, por herramienta (ssh_logs, dos: depende de la marca según su fuente). Sin destino (ssh_input,
        // ssh_output, ssh_cancel, ssh_guide) no espera al reset ni al ssh_disconnect de nadie. Detrás de la errata y de la línea sin
        // leer, lo que no espera a nada (ssh_reset_shell, ssh_cancel, ssh_output, ssh_guide) y lo que no envía nada al servidor
        // (ssh_status, ssh_set_readonly) sigue; la errata no se espera nunca (no se completa), y la línea sin leer ya terminó.
        private static readonly Dictionary<string, ClaseHerramienta> ClasesDelContrato = new(StringComparer.Ordinal)
        {
            ["ssh_exec"] = new($"{{\"destino\":\"{Destino}\",\"comando\":\"ls\"}}", Falla, Falla, Falla, Falla, Falla),
            ["ssh_input"] = new("{\"id\":\"abc\",\"texto\":\"s\"}", Sigue, Sigue, Falla, Falla, Falla),
            ["ssh_output"] = new("{\"id\":\"abc\"}", Sigue, Sigue, Sigue, Sigue, Llama),
            ["ssh_cancel"] = new("{\"id\":\"abc\"}", Sigue, Sigue, Sigue, Sigue, Llama),
            ["ssh_status"] = new($"{{\"destino\":\"{Destino}\"}}", Llama, Llama, Sigue, Sigue, Llama),
            ["ssh_set_cwd"] = new($"{{\"destino\":\"{Destino}\",\"ruta\":\"/srv\"}}", Falla, Falla, Falla, Falla, Falla),
            ["ssh_reset_shell"] = new($"{{\"destino\":\"{Destino}\"}}", Sigue, Sigue, Sigue, Sigue, Llama),
            ["ssh_disconnect"] = new($"{{\"destino\":\"{Destino}\"}}", Falla, Sigue, Falla, Falla, Falla),
            ["ssh_set_readonly"] = new($"{{\"destino\":\"{Destino}\"}}", Llama, Sigue, Sigue, Sigue, Llama),
            ["ssh_read_file"] = new($"{{\"destino\":\"{Destino}\",\"ruta\":\"/etc/f.txt\"}}", Falla, Falla, Sigue, Falla, Falla),
            ["ssh_write_file"] = new($"{{\"destino\":\"{Destino}\",\"ruta\":\"/srv/f.txt\",\"contenido\":\"x\"}}", Falla, Falla, Falla, Falla, Falla),
            ["ssh_replace_file_content"] = new($"{{\"destino\":\"{Destino}\",\"ruta\":\"/srv/f.txt\",\"targetContent\":\"a\",\"replacementContent\":\"b\"}}", Falla, Falla, Falla, Falla, Falla),
            ["ssh_search"] = new($"{{\"destino\":\"{Destino}\",\"patron\":\"x\",\"ruta\":\"/srv\"}}", Falla, Falla, Sigue, Falla, Falla),
            ["ssh_find"] = new($"{{\"destino\":\"{Destino}\",\"patron\":\"*.txt\",\"ruta\":\"/srv\"}}", Falla, Falla, Sigue, Falla, Falla),
            ["ssh_list_dir"] = new($"{{\"destino\":\"{Destino}\",\"ruta\":\"/srv\"}}", Falla, Falla, Sigue, Falla, Falla),
            ["ssh_stat"] = new($"{{\"destino\":\"{Destino}\",\"ruta\":\"/srv/f.txt\"}}", Falla, Falla, Sigue, Falla, Falla),
            ["ssh_upload_file"] = new($"{{\"destino\":\"{Destino}\",\"nombreLocal\":\"a\",\"ruta\":\"/srv/a.bin\"}}", Falla, Falla, Falla, Falla, Falla),
            ["ssh_download_file"] = new($"{{\"destino\":\"{Destino}\",\"ruta\":\"/srv/a.bin\",\"nombreLocal\":\"a\"}}", Falla, Falla, Sigue, Falla, Falla),
            ["ssh_logs"] = new($"{{\"destino\":\"{Destino}\",\"fuente\":\"podman\",\"nombre\":\"web\"}}", Falla, Falla, Falla, Falla, Falla),
            ["ssh_logs systemd"] = new($"{{\"destino\":\"{Destino}\",\"fuente\":\"systemd\",\"nombre\":\"nginx\"}}", Falla, Falla, Sigue, Falla, Falla),
            ["ssh_info"] = new($"{{\"destino\":\"{Destino}\"}}", Falla, Falla, Falla, Falla, Falla),
            ["ssh_guide"] = new("{}", Sigue, Sigue, Sigue, Sigue, Llama)
        };

        // Las herramientas registradas (sus [McpServerTool], las de tools/list), leídas aquí: una nueva entra en la teoría sin
        // tocar la prueba y falla hasta que tenga su fila.
        private static string[] Registradas() =>
            [.. typeof(HerramientasSsh).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static).Select(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name).OfType<string>().Order(StringComparer.Ordinal)];

        // Cada fila de la tabla detrás de cada una de las de delante; y cada registrada sin fila, para que falle.
        public static TheoryData<string, string> FilasClase()
        {
            TheoryData<string, string> filas = [];
            string[] claves = [.. Registradas().Concat(ClasesDelContrato.Keys.Where(clave => clave.Contains(' ', StringComparison.Ordinal))).Distinct(StringComparer.Ordinal)];
            foreach (string delante in (string[])["ssh_reset_shell", "ssh_disconnect", "ssh_set_readonly", "errata", "sin_leer"])
                foreach (string clave in claves)
                    filas.Add(delante, clave);
            return filas;
        }

        [Fact]
        public void ClasesDelContrato_TienenUnaFilaPorCadaHerramientaRegistrada()
        {
            // Arrange
            string[] registradas = Registradas();
            string[] conFila = [.. ClasesDelContrato.Keys.Select(clave => clave.Split(' ')[0]).Distinct(StringComparer.Ordinal)];

            // Act & Assert
            _ = registradas.Should().NotBeEmpty();
            _ = conFila.Should().BeEquivalentTo(registradas, "cada herramienta registrada tiene su clase en la tabla, y ninguna de más");
        }

        [Theory]
        [MemberData(nameof(FilasClase))]
        public async Task CambioDeEstadoQueNoSeCompleta_CadaHerramientaRegistradaSeClasificaComoDiceElContrato(string delante, string clave)
        {
            // Arrange
            _ = ClasesDelContrato.TryGetValue(clave, out ClaseHerramienta? clase).Should().BeTrue($"'{clave}' no tiene fila en la tabla del contrato: dale su clase");
            string herramienta = clave.Split(' ')[0];
            string argumentos = clase!.Argumentos;
            (DesenlaceClaseEnum esperado, string frase) = delante switch
            {
                "ssh_reset_shell" => (clase.TrasReset, FraseResetFallido),
                "ssh_disconnect" => (clase.TrasDesconexion, FraseDesconexionFallida),
                "ssh_set_readonly" => (clase.TrasSoloLectura, FraseSoloLecturaFallido),
                "errata" => (clase.TrasErrata, FraseInexistente),
                // ssh_exec e ssh_info dependen siempre del directorio: lo que no se pudo leer podía ser un ssh_set_cwd de su destino,
                // y falla antes por eso (SinFijar), con su texto.
                _ => (clase.TrasLineaSinLeer, herramienta is "ssh_exec" or "ssh_info" ? FraseIlegibleSetCwd : FraseSinLeer)
            };
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource llamado = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<CallToolResult>? enCurso = null;
            if (delante == "sin_leer")
            {
                // Como TransporteStdio: la lectura que trae las dos líneas y, al procesarlas, el rechazo de la primera antes de
                // anotar la segunda.
                long lectura = InstantesLlamadas.Siguiente();
                llegadas.AnotarRechazada();
                llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, herramienta, argumentos)), lectura);
            }
            else
            {
                string primera = delante == "errata" ? "ssh_set_read_only" : delante;
                string argumentosPrimera = $"{{\"destino\":\"{Destino}\"}}";
                llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, primera, argumentosPrimera)));
                llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, herramienta, argumentos)));
                enCurso = llegadas.Filtro(Rechazado(soltar.Task, isExcepcion: false))(Contexto(new RequestId(1), primera, argumentosPrimera), default).AsTask();
            }

            // Act
            Task<CallToolResult> detras = llegadas.Filtro(Inmediato(llamado))(Contexto(new RequestId(2), herramienta, argumentos), default).AsTask();
            if (esperado == Sigue)
                _ = await Record.ExceptionAsync(() => llamado.Task.WaitAsync(TimeSpan.FromSeconds(5)));
            bool isLlamadoConLaPrimeraEnCurso = llamado.Task.IsCompleted;
            soltar.SetResult();
            if (enCurso is not null)
                _ = await enCurso.WaitAsync(TimeSpan.FromSeconds(5));
            CallToolResult resultado = await detras.WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            string porque = $"{herramienta} detrás de {delante} que no se completa: '{Texto(resultado)}'";
            switch (esperado)
            {
                case DesenlaceClaseEnum.Falla:
                    _ = llamado.Task.IsCompleted.Should().BeFalse($"no se llama a su herramienta: {porque}");
                    _ = resultado.IsError.Should().BeTrue(porque);
                    _ = Texto(resultado).Should().StartWith(frase, porque);
                    if (delante == "ssh_reset_shell")
                        _ = Texto(resultado).Should().EndWith(ColasTrasResetDelContrato[clave], $"el texto dice lo que pasó con {herramienta}: {porque}");
                    break;
                case DesenlaceClaseEnum.EsperaYLlama:
                    if (delante != "sin_leer")
                        _ = isLlamadoConLaPrimeraEnCurso.Should().BeFalse($"espera a la de delante: {porque}");
                    _ = llamado.Task.IsCompleted.Should().BeTrue($"no envía nada al servidor: se llama a su herramienta: {porque}");
                    _ = resultado.IsError.Should().NotBe(true, porque);
                    break;
                case DesenlaceClaseEnum.Sigue:
                    _ = isLlamadoConLaPrimeraEnCurso.Should().BeTrue($"no la espera: se llama con la de delante en curso: {porque}");
                    _ = resultado.IsError.Should().NotBe(true, porque);
                    break;
                default:
                    throw new InvalidOperationException($"desenlace sin comprobar: {esperado}");
            }

            _ = llegadas.Pendientes.Should().Be(0);
        }
    }
}
