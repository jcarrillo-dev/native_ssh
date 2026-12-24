using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Ssh;
using Renci.SshNet.Common;

namespace NativeSsh.Test.Ssh
{
    // AperturaCanal: una apertura rechazada se reintenta en el acto y, si vuelve a rechazarse, unas pocas veces más tras una espera
    // corta y creciente (20, 60 y 180 ms); nada más se reintenta. La espera se sustituye aquí por el gancho de pruebas, que la
    // anota sin esperar, salvo en las del token de una fuente ya liberada, que prueban la espera de verdad.
    public sealed class AperturaCanalTests : IDisposable
    {
        public void Dispose() => AperturaCanal.EsperaPrueba.Value = null;

        [Fact]
        public void RechazadaUnaVez_LaSegundaSeAbreEnElActo()
        {
            // Arrange
            int llamadas = 0;
            List<TimeSpan> esperas = [];
            AperturaCanal.EsperaPrueba.Value = (espera, _) => esperas.Add(espera);

            // Act
            string canal = AperturaCanal.Abrir(() => ++llamadas == 1 ? throw new SshChannelOpenRejectedException("rechazada") : "abierto");

            // Assert
            using (new AssertionScope())
            {
                _ = canal.Should().Be("abierto");
                _ = llamadas.Should().Be(2);
                _ = esperas.Should().BeEmpty("el primer reintento va en el acto");
            }
        }

        // La sesión de un canal de subsistema (sftp) la libera el servidor cuando termina su proceso, después del reintento
        // inmediato: los siguientes, tras su espera, la encuentran libre.
        [Fact]
        public void RechazadaTresVeces_LaCuartaSeAbreTrasSusEsperas()
        {
            // Arrange
            int llamadas = 0;
            List<TimeSpan> esperas = [];
            AperturaCanal.EsperaPrueba.Value = (espera, _) => esperas.Add(espera);

            // Act
            string canal = AperturaCanal.Abrir(() => ++llamadas <= 3 ? throw new SshChannelOpenRejectedException("rechazada") : "abierto");

            // Assert
            using (new AssertionScope())
            {
                _ = canal.Should().Be("abierto");
                _ = llamadas.Should().Be(4);
                _ = esperas.Should().Equal(TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(60));
            }
        }

        // Con un límite de verdad, todos se rechazan: sale el último rechazo tras cinco intentos, con unas décimas de espera en total.
        [Fact]
        public void RechazadaSiempre_SaleElRechazoTrasLosReintentos()
        {
            // Arrange
            int llamadas = 0;
            List<TimeSpan> esperas = [];
            AperturaCanal.EsperaPrueba.Value = (espera, _) => esperas.Add(espera);

            // Act
            Action abrir = () => AperturaCanal.Abrir<string>(() => throw new SshChannelOpenRejectedException($"rechazada {++llamadas}"));

            // Assert
            using (new AssertionScope())
            {
                _ = abrir.Should().Throw<SshChannelOpenRejectedException>().WithMessage("rechazada 5");
                _ = llamadas.Should().Be(5);
                _ = esperas.Should().Equal(TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(60), TimeSpan.FromMilliseconds(180));
            }
        }

        // El reintento atiende a la cancelación de quien abre, también el inmediato: cancelada, sale la cancelación (con el rechazo
        // dentro) sin volver a abrir el canal. Antes el inmediato lo abría otra vez y mandaba la orden aunque nadie esperara ya su
        // resultado.
        [Fact]
        public void Cancelada_NoSeReintentaNiEspera()
        {
            // Arrange
            int llamadas = 0;
            List<TimeSpan> esperas = [];
            AperturaCanal.EsperaPrueba.Value = (espera, _) => esperas.Add(espera);
            using CancellationTokenSource cancelacion = new();
            cancelacion.Cancel();

            // Act
            Action abrir = () => AperturaCanal.Abrir<string>(() => throw new SshChannelOpenRejectedException($"rechazada {++llamadas}"), cancelacion.Token);

            // Assert
            using (new AssertionScope())
            {
                _ = abrir.Should().Throw<OperationCanceledException>().Which.InnerException.Should().BeOfType<SshChannelOpenRejectedException>().Which.Message.Should().Be("rechazada 1");
                _ = llamadas.Should().Be(1, "cancelada, no se vuelve a abrir el canal");
                _ = esperas.Should().BeEmpty();
            }
        }

        // Quien abre un canal exec libera la fuente de su token al volver (EjecutarCanalExecAsync, con su 'using'), y la apertura
        // puede seguir en segundo plano: la espera no toca el WaitHandle del token, que lanza ObjectDisposedException con la
        // fuente liberada (medido en .NET 10, sondas/sonda_cts.salida.txt), ni con ella cancelada ni sin cancelar. Sin el gancho:
        // es la espera de verdad.
        [Fact]
        public void TokenDeUnaFuenteLiberadaYCancelada_SaleLaCancelacion()
        {
            // Arrange
            int llamadas = 0;
            CancellationToken token = TokenDeFuenteLiberada(isCancelada: true);

            // Act
            Action abrir = () => AperturaCanal.Abrir<string>(() => throw new SshChannelOpenRejectedException($"rechazada {++llamadas}"), token);

            // Assert
            using (new AssertionScope())
            {
                _ = abrir.Should().Throw<OperationCanceledException>();
                _ = llamadas.Should().Be(1);
            }
        }

        [Fact]
        public void TokenDeUnaFuenteLiberadaSinCancelar_LosReintentosSiguen()
        {
            // Arrange
            int llamadas = 0;
            CancellationToken token = TokenDeFuenteLiberada(isCancelada: false);

            // Act
            string canal = AperturaCanal.Abrir(() => ++llamadas <= 2 ? throw new SshChannelOpenRejectedException("rechazada") : "abierto", token);

            // Assert
            using (new AssertionScope())
            {
                _ = canal.Should().Be("abierto", "la espera de 20 ms antes del tercer intento no depende del WaitHandle del token");
                _ = llamadas.Should().Be(3);
            }
        }

        // El token de una fuente enlazada ya liberada, como el de EjecutarCanalExecAsync cuando la apertura sigue tras volver.
        private static CancellationToken TokenDeFuenteLiberada(bool isCancelada)
        {
            using CancellationTokenSource padre = new();
            CancellationTokenSource enlazada = CancellationTokenSource.CreateLinkedTokenSource(padre.Token);
            CancellationToken token = enlazada.Token;
            if (isCancelada)
                enlazada.Cancel();
            enlazada.Dispose();
            return token;
        }

        [Fact]
        public void OtroFallo_NoSeReintenta()
        {
            // Arrange
            int llamadas = 0;

            // Act
            Action abrir = () => AperturaCanal.Abrir<string>(() => throw new SshConnectionException($"caída {++llamadas}"));

            // Assert
            _ = abrir.Should().Throw<SshConnectionException>();
            _ = llamadas.Should().Be(1);
        }
    }
}
