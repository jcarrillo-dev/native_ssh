using System.Text;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Transporte
{
    // Los plazos de la cola, con el reloj de la clase (el falso dispara todo temporizador sin mirar su plazo: la prueba mira el
    // plazo que crea cada espera, no solo su efecto).
    public sealed partial class LlegadasPeticionesTests
    {
        // El tope del turno en la cola es de 120 s (lo que prometen el CHANGELOG y docs/herramientas.md) y corre con
        // el reloj de la clase: el temporizador que crea esa espera es de 120 s, y al vencer, la orden no entra y el aviso lo dice.
        [Fact]
        public async Task Turno_ElTopeEsDe120sConElRelojDeLaClase()
        {
            // Arrange
            RelojDeTemporizadores reloj = new();
            LlegadasPeticiones llegadas = new(reloj);
            const string Reemplazo = "{\"destino\":\"ana@servidor\",\"ruta\":\"/srv/a\"}";
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(1, "ssh_replace_file_content", Reemplazo)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(Linea(2, "ssh_exec", ExecLs)));
            HerramientaDeCola delante = new();
            HerramientaDeCola detras = new();
            Task<CallToolResult> a = llegadas.Filtro(delante.Siguiente(isPideTurno: false))(Contexto(new RequestId(1), "ssh_replace_file_content", Reemplazo), default).AsTask();
            _ = await delante.Llegada.Task.WaitAsync(TimeSpan.FromSeconds(5));
            int antes = reloj.Creados;

            // Act
            Task<CallToolResult> b = llegadas.Filtro(detras.Siguiente(isPideTurno: true))(Contexto(new RequestId(2), "ssh_exec", ExecLs), default).AsTask();
            Task turno = (await detras.Turno.Task.WaitAsync(TimeSpan.FromSeconds(5)))!;
            await EsperarHastaAsync(() => reloj.Creados > antes);
            TimeSpan[] delTurno = reloj.Plazos[antes..];
            reloj.Disparar();
            Exception? agotado = await Record.ExceptionAsync(() => turno.WaitAsync(TimeSpan.FromSeconds(5)));
            (await detras.Llegada.Task).PasoEnLaCola(isUltimoPaso: true, isAplazada: true);
            delante.Soltar.SetResult();
            detras.Soltar.SetResult();
            _ = await Task.WhenAll(a, b).WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            _ = delTurno.Should().Equal([TimeSpan.FromSeconds(120)], "la espera del turno crea un solo temporizador, de 120 s");
            _ = agotado.Should().BeOfType<TimeoutException>().Which.Message.Should().StartWith("Cancelada antes de empezar: una llamada a ana@servidor lanzada antes que esta (ssh_replace_file_content) lleva 120 s en marcha");
        }
    }
}
