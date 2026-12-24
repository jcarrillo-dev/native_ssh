using System.IO.Pipelines;
using System.Text;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Transporte;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Herramientas
{
    // Lo que depende del directorio cuenta, en el filtro del transporte y en su herramienta, desde la lectura de stdin que trajo
    // su línea: un ssh_set_cwd que registró su cambio y termina sin fijarse entre esa lectura y la anotación de la línea seguía
    // en curso cuando llegó lo de detrás, que no se envía (la herramienta lo decide con el rastro del cambio).
    public sealed partial class HerramientasSshTests
    {
        private const string ArgumentosCwdInexistente = "{\"destino\":\"servidor\",\"ruta\":\"/srv/ruta_inexistente\"}";
        private const string ArgumentosExecTestigo = "{\"destino\":\"servidor\",\"comando\":\"echo testigo_lectura\"}";

        [Fact]
        public async Task SetCwdQueFallaEntreLaLecturaYLaAnotacionDeLoDeDetras_LoDeDetrasNoSeEnvia()
        {
            // Arrange: el ssh_set_cwd, anotado; la lectura de la línea del ssh_exec, antes de que ese ssh_set_cwd empiece.
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(1, "ssh_set_cwd", ArgumentosCwdInexistente)), InstantesLlamadas.Siguiente());
            long lecturaExec = InstantesLlamadas.Siguiente();

            // Act: el ssh_set_cwd registra su cambio y falla; después se anota la línea del ssh_exec, leída antes de ese fallo.
            Exception? errorCwd = await Record.ExceptionAsync(async () => await llegadas.Filtro(async (_, token) =>
            {
                ResultadoDirectorioTrabajo fijado = await _herramientas.FijarDirectorioAsync("servidor", "/srv/ruta_inexistente", token);
                return new CallToolResult { Content = [new TextContentBlock { Text = fijado.ToString() }] };
            })(LlegadasPeticionesTests.Contexto(new RequestId(1), "ssh_set_cwd", ArgumentosCwdInexistente), default));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(2, "ssh_exec", ArgumentosExecTestigo)), lecturaExec);
            Exception? errorExec = await Record.ExceptionAsync(async () => await llegadas.Filtro((_, token) => new ValueTask<CallToolResult>(_herramientas.EjecutarAsync("servidor", "echo testigo_lectura", esperarSegundos: 10, cancellationToken: token)))(LlegadasPeticionesTests.Contexto(new RequestId(2), "ssh_exec", ArgumentosExecTestigo), default));

            // Assert
            _ = errorCwd.Should().BeOfType<NativeSshException>();
            _ = errorExec.Should().BeOfType<NativeSshException>("el ssh_set_cwd seguía en curso cuando se leyó la línea del ssh_exec")
                .Which.Message.Should().Contain("del que dependía no se completó").And.Contain("No se ha enviado nada");
            _ = IsEnviado("echo testigo_lectura").Should().BeFalse();
        }
        // La línea que empezó a llegar con el ssh_set_cwd en curso depende de él aunque termine de llegar después de que ese
        // ssh_set_cwd falle (un mensaje de varios MiB tarda en llegar entero): cuenta desde la lectura de su primer byte.
        [Fact]
        public async Task LineaQueEmpiezaALlegarConElSetCwdEnCurso_DependeDeElAunqueTermineDeLlegarDespues()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            Pipe entrada = new();
            await using TransporteStdio transporte = new(entrada.Reader.AsStream(), new MemoryStream(), llegadas, null);
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(15));
            const string ArgumentosExec = "{\"destino\":\"servidor\",\"comando\":\"echo testigo_primer_byte\"}";
            string lineaExec = LlegadasPeticionesTests.Linea(2, "ssh_exec", ArgumentosExec);
            int mitad = lineaExec.Length / 2;

            // Act: llegan el ssh_set_cwd y la primera mitad del ssh_exec; el ssh_set_cwd registra su cambio y falla; después
            // llega el resto del ssh_exec.
            _ = await entrada.Writer.WriteAsync(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(1, "ssh_set_cwd", ArgumentosCwdInexistente) + "\n" + lineaExec[..mitad]), plazo.Token);
            _ = await transporte.MessageReader.ReadAsync(plazo.Token);
            Exception? errorCwd = await Record.ExceptionAsync(async () => await llegadas.Filtro(async (_, token) =>
            {
                ResultadoDirectorioTrabajo fijado = await _herramientas.FijarDirectorioAsync("servidor", "/srv/ruta_inexistente", token);
                return new CallToolResult { Content = [new TextContentBlock { Text = fijado.ToString() }] };
            })(LlegadasPeticionesTests.Contexto(new RequestId(1), "ssh_set_cwd", ArgumentosCwdInexistente), default));
            _ = await entrada.Writer.WriteAsync(Encoding.UTF8.GetBytes(lineaExec[mitad..] + "\n"), plazo.Token);
            _ = await transporte.MessageReader.ReadAsync(plazo.Token);
            Exception? errorExec = await Record.ExceptionAsync(async () => await llegadas.Filtro((_, token) => new ValueTask<CallToolResult>(_herramientas.EjecutarAsync("servidor", "echo testigo_primer_byte", esperarSegundos: 10, cancellationToken: token)))(LlegadasPeticionesTests.Contexto(new RequestId(2), "ssh_exec", ArgumentosExec), default));
            await entrada.Writer.CompleteAsync();

            // Assert
            _ = errorCwd.Should().BeOfType<NativeSshException>();
            _ = errorExec.Should().BeOfType<NativeSshException>("su primer byte llegó con el ssh_set_cwd en curso")
                .Which.Message.Should().Contain("del que dependía no se completó").And.Contain("No se ha enviado nada");
            _ = IsEnviado("echo testigo_primer_byte").Should().BeFalse();
        }
    }
}
