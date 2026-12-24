using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Comun
{
    // La salida de errores (SalidaErrores, el Console.Error del servidor): ninguna escritura espera a que se lea stderr; cada una
    // sale entera y en orden; con su destino parado, lo que no cabe en la cola se descarta y, al poder escribir, se dice cuánto,
    // en su sitio. Con un destino de prueba que guarda lo escrito y que la prueba puede parar o hacer fallar.
    public sealed class SalidaErroresTests
    {
        // Un destino que guarda cada entrada; mientras está parado, la primera que le llega espera a que se suelte.
        private sealed class DestinoDePrueba
        {
            private readonly List<string> _escritas = [];

            // Completada mientras está suelto; Parar pone una sin completar.
            private volatile TaskCompletionSource _suelto = CompletadaYa();

            public Func<string, bool>? Fallar { get; set; }

            public TaskCompletionSource Parado { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public string[] Escritas
            {
                get
                {
                    lock (_escritas)
                        return [.. _escritas];
                }
            }

            public void Parar() => _suelto = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            public void Soltar() => _suelto.TrySetResult();

            private static TaskCompletionSource CompletadaYa()
            {
                TaskCompletionSource completada = new();
                completada.SetResult();
                return completada;
            }

            public void Escribir(string texto)
            {
                TaskCompletionSource suelto = _suelto;
                if (!suelto.Task.IsCompleted)
                    _ = Parado.TrySetResult();
                suelto.Task.Wait();
                if (Fallar?.Invoke(texto) is true)
                    throw new IOException("stderr cerrado (prueba)");
                lock (_escritas)
                    _escritas.Add(texto);
            }
        }

        // Hace 'accion' al liberarse (al salir del using, también si la prueba falla).
        private sealed class RegistroAlSalir(Action accion) : IDisposable
        {
            public void Dispose() => accion();
        }

        [Fact]
        public async Task CadaEscritura_SaleEnteraYEnOrden()
        {
            // Arrange
            DestinoDePrueba destino = new();
            SalidaErrores salida = new(destino.Escribir);

            // Act
            salida.Write("uno");
            salida.WriteLine("dos");
            salida.Write("tres-cuatro".ToCharArray(), 5, 6);
            salida.WriteLine("cinco".AsSpan());
            await EsperasPrueba.EsperarHastaAsync(() => destino.Escritas.Length == 4);

            // Assert
            _ = destino.Escritas.Should().Equal("uno", "dos" + Environment.NewLine, "cuatro", "cinco" + Environment.NewLine);
        }

        // Con el destino parado (stderr lleno que nadie lee), escribir no espera: lo que pasa del tope se descarta, y al soltarlo
        // sale lo guardado, después la línea con cuántas entradas se descartaron y después lo que llegó cuando ya cabía.
        [Fact]
        public async Task ConElDestinoParado_NoSeEspera_YLoDescartadoSeDiceEnSuSitio()
        {
            // Arrange
            DestinoDePrueba destino = new();
            SalidaErrores salida = new(destino.Escribir);
            destino.Parar();
            salida.WriteLine("primera");
            await destino.Parado.Task.WaitAsync(TimeSpan.FromSeconds(5));
            string grande = new('g', SalidaErrores.MaxCaracteresEnCola / 4);

            // Act: cuatro caben (la cola estaba vacía tras tomar la primera); las tres siguientes, no.
            Task escribir = Task.Run(() =>
            {
                for (int i = 0; i < 7; i++)
                    salida.Write(grande);
            });
            await escribir.WaitAsync(TimeSpan.FromSeconds(5));
            destino.Soltar();
            // Ya cabe cuando lo guardado se ha escrito.
            await EsperasPrueba.EsperarHastaAsync(() => destino.Escritas.Length >= 5);
            salida.WriteLine("despues");
            await EsperasPrueba.EsperarHastaAsync(() => destino.Escritas.Contains("despues" + Environment.NewLine));

            // Assert
            _ = destino.Escritas.Should().Equal(
                "primera" + Environment.NewLine, grande, grande, grande, grande,
                SalidaErrores.Aviso(3),
                "despues" + Environment.NewLine);
        }

        // Si tras descartar no llega nada más, la línea de lo descartado sale igual en cuanto se puede escribir.
        [Fact]
        public async Task SinNadaDetras_LoDescartadoSeDiceAlPoderEscribir()
        {
            // Arrange
            DestinoDePrueba destino = new();
            SalidaErrores salida = new(destino.Escribir);
            destino.Parar();
            salida.WriteLine("primera");
            await destino.Parado.Task.WaitAsync(TimeSpan.FromSeconds(5));
            string grande = new('g', SalidaErrores.MaxCaracteresEnCola);
            // En otro hilo y con su propio plazo: escribir no espera nunca (es lo que se prueba), y una regresión que lo hiciera
            // esperar falla aquí en vez de dejar colgada la prueba.
            await Task.Run(() =>
            {
                salida.Write(grande);
                salida.Write("x");
            }).WaitAsync(TimeSpan.FromSeconds(5));

            // Act
            destino.Soltar();
            await EsperasPrueba.EsperarHastaAsync(() => destino.Escritas.Length == 3);

            // Assert
            _ = destino.Escritas.Should().Equal("primera" + Environment.NewLine, grande, SalidaErrores.Aviso(1));
        }

        // Una entrada que no se puede escribir (stderr cerrado) cuenta como descartada: no hay otro sitio donde decirlo.
        [Fact]
        public async Task UnFalloDelDestino_SeCuentaComoDescartada()
        {
            // Arrange
            DestinoDePrueba destino = new() { Fallar = texto => texto == "falla" };
            SalidaErrores salida = new(destino.Escribir);

            // Act: lo que llega detrás del fallo, cuando ya se intentó (Vaciar espera a que la cola esté al día).
            salida.Write("falla");
            _ = salida.Vaciar(TimeSpan.FromSeconds(5));
            salida.Write("sigue");
            await EsperasPrueba.EsperarHastaAsync(() => destino.Escritas.Length == 2);

            // Assert
            _ = destino.Escritas.Should().Equal(SalidaErrores.Aviso(1), "sigue");
        }

        // Al salir del proceso se espera lo que queda como mucho el plazo: con el destino parado, vuelve sin haberlo escrito.
        [Fact]
        public async Task Vaciar_ConElDestinoParado_VuelveTrasElPlazo_YLibreLoEscribeTodo()
        {
            // Arrange
            DestinoDePrueba parado = new();
            SalidaErrores conParado = new(parado.Escribir);
            parado.Parar();
            using RegistroAlSalir soltarAlSalir = new(parado.Soltar);
            conParado.WriteLine("sin leer");
            await parado.Parado.Task.WaitAsync(TimeSpan.FromSeconds(5));
            DestinoDePrueba libre = new();
            SalidaErrores conLibre = new(libre.Escribir);
            conLibre.WriteLine("leida");

            // Act: en otro hilo y con su propio plazo, para que un Vaciar que no respete el suyo no deje colgada la prueba.
            bool isAlDiaParado = await Task.Run(() => conParado.Vaciar(TimeSpan.FromMilliseconds(100))).WaitAsync(TimeSpan.FromSeconds(10));
            bool isAlDiaLibre = await Task.Run(() => conLibre.Vaciar(TimeSpan.FromSeconds(5))).WaitAsync(TimeSpan.FromSeconds(10));

            // Assert
            _ = isAlDiaParado.Should().BeFalse("nadie lee stderr: no se espera más que el plazo");
            _ = isAlDiaLibre.Should().BeTrue();
            _ = libre.Escritas.Should().Equal("leida" + Environment.NewLine);
        }

        // Una escritura en el descriptor (como write()) que la prueba guía: lo que devuelve cada vez, por orden (la última se
        // repite) y cuántas veces la llamaron. Pasadas MaxLlamadas lanza, para que una entrada que no avanza no deje un hilo
        // girando en el testhost.
        private sealed class EscrituraGuiada((nint Devuelve, int Errno)[] guion)
        {
            public const int MaxLlamadas = 1000;

            private int _llamadas;

            public int Llamadas => Volatile.Read(ref _llamadas);

            public List<int> Pedidos { get; } = [];

            public nint Escribir(ReadOnlySpan<byte> bytes, out int errno)
            {
                int llamada = Interlocked.Increment(ref _llamadas);
                if (llamada > MaxLlamadas)
                    throw new InvalidOperationException($"la escritura se repitió más de {MaxLlamadas} veces sin avanzar");

                lock (Pedidos)
                    Pedidos.Add(bytes.Length);
                (nint devuelve, int codigo) = guion[Math.Min(llamada, guion.Length) - 1];
                errno = codigo;
                return devuelve;
            }
        }

        // write() que devuelve 0 sin escribir nada (un descriptor de un dispositivo o un sistema de archivos raros): la entrada no
        // se queda repitiéndolo en un bucle activo, falla al momento como cualquier otro error de escritura (y se descarta y se
        // cuenta). Antes sumaba 0 a lo escrito y volvía a llamar para siempre, con el hilo de stderr gastando un núcleo.
        [Fact]
        public void EscribirEntera_UnaEscrituraQueNoEscribeNada_FallaSinRepetirla()
        {
            // Arrange
            EscrituraGuiada cero = new([(0, 0)]);

            // Act
            Exception? error = Record.Exception(() => SalidaErrores.EscribirEntera("hola\n"u8, cero.Escribir));

            // Assert
            _ = error.Should().BeOfType<IOException>("write() que no escribe nada es un fallo de escritura");
            _ = cero.Llamadas.Should().Be(1, "no se repite una escritura que no avanzó");
        }

        // Lo que no cambia: una escritura parcial sigue desde donde se quedó, una interrumpida por una señal (EINTR) se repite y
        // cualquier otro error lanza.
        [Fact]
        public void EscribirEntera_EscriturasParcialesEInterrumpidas_SaleEntera_YOtroErrorLanza()
        {
            // Arrange
            const int Eintr = 4;
            const int Epipe = 32;
            EscrituraGuiada parcial = new([(2, 0), (-1, Eintr), (3, 0)]);
            EscrituraGuiada rota = new([(-1, Epipe)]);

            // Act
            SalidaErrores.EscribirEntera("abcde"u8, parcial.Escribir);
            Exception? error = Record.Exception(() => SalidaErrores.EscribirEntera("abcde"u8, rota.Escribir));

            // Assert
            _ = parcial.Pedidos.Should().Equal([5, 3, 3], "cada escritura pide lo que falta");
            _ = error.Should().BeOfType<IOException>().Which.Message.Should().Contain("errno 32");
        }

        // Por la cola: la entrada cuyo write() no escribe nada se descarta y se cuenta, y al salir del proceso la cola está al día
        // dentro de su plazo (antes el hilo se quedaba en la entrada y Vaciar agotaba siempre su plazo).
        [Fact]
        public async Task ConUnaEscrituraQueNoEscribeNada_LaEntradaSeDescartaYVaciarTerminaATiempo()
        {
            // Arrange
            EscrituraGuiada cero = new([(0, 0)]);
            SalidaErrores salida = new(texto => SalidaErrores.EscribirEntera(System.Text.Encoding.UTF8.GetBytes(texto), cero.Escribir));

            // Act
            salida.WriteLine("una");
            bool isAlDia = await Task.Run(() => salida.Vaciar(TimeSpan.FromSeconds(5))).WaitAsync(TimeSpan.FromSeconds(10));

            // Assert
            _ = isAlDia.Should().BeTrue("la entrada que no se puede escribir se descarta: la cola queda al día");
            // La entrada y, si Vaciar llega después de su fallo, el aviso de lo descartado (que tampoco se escribe): una escritura
            // por cada una, sin repetirlas. Antes, 1001 (la escritura guiada corta el bucle en la 1000).
            _ = cero.Llamadas.Should().BeInRange(1, 2, "ninguna escritura que no avanza se repite");
        }
    }
}
