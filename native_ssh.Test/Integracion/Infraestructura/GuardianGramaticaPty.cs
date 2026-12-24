using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using NativeSsh.Sesion.Shell;
using Xunit.Abstractions;
using Xunit.Sdk;

[assembly: Xunit.TestFramework("NativeSsh.Test.Integracion.Infraestructura.MarcoConGuardianPty", "native_ssh.Test")]

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // El guardián de la gramática de la cola en toda la suite: cada escritura al terminal de un shell (el único sitio,
    // SesionShell.TryEnviarBajoCandado) pasa por GramaticaPty. No se lanza nada dentro de la escritura (el producto lo tomaría
    // por un envío fallido): se apunta en la lista de la prueba en curso (un AsyncLocal que el marco de pruebas pone al
    // empezar cada caso; el bucle de la sesión no hereda contexto, así que viaja en la petición que la prueba creó,
    // Peticion.EtiquetaPrueba) y, si la prueba pasó, el
    // marco cambia su resultado por un fallo con la lista. Lo que se escribe sin el contexto de ninguna prueba (una sesión que
    // abrió un fixture de clase) va al registro común. Todas, también a NATIVE_SSH_GUARDIAN_PTY (un archivo) si está definida.
    // xUnit 2 no aplica un BeforeAfterTestAttribute de ensamblado: por eso un marco propio (MarcoConGuardianPty).
    internal static class GuardianGramaticaPty
    {
        private static readonly AsyncLocal<ConcurrentQueue<GramaticaPty.Violacion>?> DeLaPrueba = new();
        private static readonly Lock CandadoArchivo = new();

        internal static ConcurrentQueue<GramaticaPty.Violacion> Huerfanas { get; } = new();

        [ModuleInitializer]
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2255:The 'ModuleInitializer' attribute should not be used in libraries", Justification = "El guardián tiene que estar puesto antes de la primera prueba de cualquier clase.")]
        internal static void Instalar()
        {
            SesionShell.ObservadorEscrituraPtyPrueba = Observar;
            NativeSsh.Sesion.Peticion.CapturaEtiquetaPrueba = () => DeLaPrueba.Value;
        }

        internal static ConcurrentQueue<GramaticaPty.Violacion> Empezar() => DeLaPrueba.Value = new ConcurrentQueue<GramaticaPty.Violacion>();

        private static void Observar(SesionShell.EscrituraEnum? origen, ReadOnlySpan<byte> bytes, string? comandoCliente, object? etiqueta)
        {
            List<GramaticaPty.Violacion> violaciones = GramaticaPty.Comprobar(origen, bytes, comandoCliente);
            if (violaciones.Count == 0)
                return;

            ConcurrentQueue<GramaticaPty.Violacion>? propias = etiqueta as ConcurrentQueue<GramaticaPty.Violacion> ?? DeLaPrueba.Value;
            ConcurrentQueue<GramaticaPty.Violacion> destino = propias ?? Huerfanas;
            foreach (GramaticaPty.Violacion violacion in violaciones)
                destino.Enqueue(violacion);
            foreach (GramaticaPty.Violacion violacion in violaciones)
            {
                string clave = $"{(propias is null ? "huerfana" : "prueba")} [{violacion.Origen}] {violacion.Sitio}: {violacion.Regla}";
                if (Recuento.TryAdd(clave, 1))
                    Ejemplos[clave] = violacion.Fragmento;
                else
                    _ = Recuento.AddOrUpdate(clave, 1, (_, n) => n + 1);
            }
        }

        private static readonly ConcurrentDictionary<string, int> Recuento = new(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, string> Ejemplos = new(StringComparer.Ordinal);

        // Al terminar la ejecución: el recuento por origen, sitio y regla, con un ejemplo de cada uno, en NATIVE_SSH_GUARDIAN_PTY.
        internal static void Volcar()
        {
            if (Environment.GetEnvironmentVariable("NATIVE_SSH_GUARDIAN_PTY") is not { Length: > 0 } archivo)
                return;
            lock (CandadoArchivo)
                File.WriteAllLines(archivo, Recuento.OrderByDescending(p => p.Value).Select(p => $"{p.Value,8} {p.Key} «{Ejemplos.GetValueOrDefault(p.Key, string.Empty).ReplaceLineEndings("⏎")[..Math.Min(200, Ejemplos.GetValueOrDefault(p.Key, string.Empty).Length)]}»"));
        }

        internal static string Describir(ConcurrentQueue<GramaticaPty.Violacion> violaciones) =>
            $"Guardián de la gramática del terminal: {violaciones.Count} violación(es) en lo que C# escribió al shell durante esta prueba. Sitios: {string.Join(", ", violaciones.Select(v => v.Sitio).Distinct().Order(StringComparer.Ordinal))}.\n{string.Join('\n', violaciones.GroupBy(v => v.Sitio).SelectMany(g => g.Select(v => v.ToString()).Distinct().Take(5)).Take(40))}";
    }

    // El marco de xUnit con el guardián: cada caso corre con su lista de violaciones y, si pasa con alguna, se da por fallido.
    public sealed class MarcoConGuardianPty(IMessageSink diagnostico) : XunitTestFramework(diagnostico)
    {
        protected override ITestFrameworkExecutor CreateExecutor(AssemblyName assemblyName) => new Ejecutor(assemblyName, SourceInformationProvider, DiagnosticMessageSink);

        private sealed class Ejecutor(AssemblyName ensamblado, ISourceInformationProvider fuentes, IMessageSink diagnostico) : XunitTestFrameworkExecutor(ensamblado, fuentes, diagnostico)
        {
            protected override async void RunTestCases(IEnumerable<IXunitTestCase> testCases, IMessageSink executionMessageSink, ITestFrameworkExecutionOptions executionOptions)
            {
                using EjecutorEnsamblado ejecutor = new(TestAssembly, testCases, DiagnosticMessageSink, executionMessageSink, executionOptions);
                _ = await ejecutor.RunAsync();
            }
        }

        internal sealed class EjecutorEnsamblado(
            ITestAssembly ensamblado,
            IEnumerable<IXunitTestCase> casos,
            IMessageSink diagnostico,
            IMessageSink mensajes,
            ITestFrameworkExecutionOptions opciones,
            ConcurrentQueue<GramaticaPty.Violacion>? huerfanas = null,
            bool isVolcarArchivo = true,
            Func<string?>? restosSubidas = null) : XunitTestAssemblyRunner(ensamblado, casos, diagnostico, mensajes, opciones)
        {
            private readonly ConcurrentQueue<GramaticaPty.Violacion> _huerfanas = huerfanas ?? GuardianGramaticaPty.Huerfanas;

            // El marco real mira el directorio de subidas de la cuenta (GuardianSubidas). Una prueba que corre un ejecutor
            // anidado a mitad de suite da el suyo: en ese momento otra prueba, o el native_ssh del usuario, puede tener una
            // subida en vuelo en ese directorio, que no es un resto de la ejecución anidada.
            private readonly Func<string?> _restosSubidas = restosSubidas ?? GuardianSubidas.Describir;

            // Antes del mensaje de fin del ensamblado (después, el proceso de pruebas puede terminar ya). Si alguna escritura al
            // PTY violó la gramática fuera del contexto de un caso (p. ej. un fixture de clase), el cierre del ensamblado falla.
            protected override async Task BeforeTestAssemblyFinishedAsync()
            {
                if (isVolcarArchivo)
                    GuardianGramaticaPty.Volcar();
                await base.BeforeTestAssemblyFinishedAsync();
                if (!_huerfanas.IsEmpty)
                    Aggregator.Add(new XunitException(GuardianGramaticaPty.Describir(_huerfanas)));
            }

            protected override Task<RunSummary> RunTestCollectionAsync(IMessageBus messageBus, ITestCollection testCollection, IEnumerable<IXunitTestCase> testCases, CancellationTokenSource cancellationTokenSource) =>
                new EjecutorColeccion(testCollection, testCases, DiagnosticMessageSink, messageBus, TestCaseOrderer, new ExceptionAggregator(Aggregator), cancellationTokenSource).RunAsync();

            // Tras la última colección: lo que las pruebas hayan dejado en el directorio de subidas de la cuenta es un error
            // del ensamblado (GuardianSubidas). Se manda aquí: el agregador se vacía antes del cierre.
            protected override async Task<RunSummary> RunTestCollectionsAsync(IMessageBus messageBus, CancellationTokenSource cancellationTokenSource)
            {
                RunSummary resumen = await base.RunTestCollectionsAsync(messageBus, cancellationTokenSource);
                if (_restosSubidas() is { } restos)
                    _ = messageBus.QueueMessage(new TestAssemblyCleanupFailure(TestCases.Cast<ITestCase>(), TestAssembly, new XunitException(restos)));
                return resumen;
            }
        }

        private sealed class EjecutorColeccion(ITestCollection coleccion, IEnumerable<IXunitTestCase> casos, IMessageSink diagnostico, IMessageBus bus, ITestCaseOrderer ordenador, ExceptionAggregator agregador, CancellationTokenSource cancelacion) : XunitTestCollectionRunner(coleccion, casos, diagnostico, bus, ordenador, agregador, cancelacion)
        {
            protected override Task<RunSummary> RunTestClassAsync(ITestClass testClass, IReflectionTypeInfo @class, IEnumerable<IXunitTestCase> testCases) =>
                new EjecutorClase(testClass, @class, testCases, DiagnosticMessageSink, MessageBus, TestCaseOrderer, new ExceptionAggregator(Aggregator), CancellationTokenSource, CollectionFixtureMappings).RunAsync();
        }

        private sealed class EjecutorClase(ITestClass clase, IReflectionTypeInfo tipo, IEnumerable<IXunitTestCase> casos, IMessageSink diagnostico, IMessageBus bus, ITestCaseOrderer ordenador, ExceptionAggregator agregador, CancellationTokenSource cancelacion, IDictionary<Type, object> fixtures) : XunitTestClassRunner(clase, tipo, casos, diagnostico, bus, ordenador, agregador, cancelacion, fixtures)
        {
            protected override Task<RunSummary> RunTestMethodAsync(ITestMethod testMethod, IReflectionMethodInfo method, IEnumerable<IXunitTestCase> testCases, object[] constructorArguments) =>
                new EjecutorMetodo(testMethod, Class, method, testCases, DiagnosticMessageSink, MessageBus, new ExceptionAggregator(Aggregator), CancellationTokenSource, constructorArguments).RunAsync();
        }

        private sealed class EjecutorMetodo(ITestMethod metodo, IReflectionTypeInfo clase, IReflectionMethodInfo info, IEnumerable<IXunitTestCase> casos, IMessageSink diagnostico, IMessageBus bus, ExceptionAggregator agregador, CancellationTokenSource cancelacion, object[] argumentos) : XunitTestMethodRunner(metodo, clase, info, casos, diagnostico, bus, agregador, cancelacion, argumentos)
        {
            private readonly IMessageSink _diagnostico = diagnostico;
            private readonly object[] _argumentos = argumentos;

            protected override async Task<RunSummary> RunTestCaseAsync(IXunitTestCase testCase)
            {
                ConcurrentQueue<GramaticaPty.Violacion> violaciones = GuardianGramaticaPty.Empezar();
                // Cada caso, con su ámbito de secretos (AmbitoSecretosPrueba): su log no ve los de otro, y al terminar se liberan
                // los que dejó sin liberar.
                object ambitoSecretos = AmbitoSecretosPrueba.Empezar();
                using BusConGuardian bus = new(MessageBus, violaciones);
                RunSummary resumen = await testCase.RunAsync(_diagnostico, bus, _argumentos, new ExceptionAggregator(Aggregator), CancellationTokenSource);
                resumen.Failed += bus.Convertidas;
                _ = AmbitoSecretosPrueba.Cerrar(ambitoSecretos);
                return resumen;
            }
        }

        // Cambia un «pasó» por un «falló» con la lista si la prueba dejó violaciones.
        private sealed class BusConGuardian(IMessageBus bus, ConcurrentQueue<GramaticaPty.Violacion> violaciones) : IMessageBus
        {
            public int Convertidas { get; private set; }

            public bool QueueMessage(IMessageSinkMessage message)
            {
                if (message is ITestPassed pasada && !violaciones.IsEmpty)
                {
                    Convertidas++;
                    return bus.QueueMessage(new TestFailed(pasada.Test, pasada.ExecutionTime, pasada.Output, new XunitException(GuardianGramaticaPty.Describir(violaciones))));
                }

                return bus.QueueMessage(message);
            }

            public void Dispose()
            {
            }
        }
    }
}
