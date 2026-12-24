using System.IO.Pipelines;
using System.Text;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Transporte;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Herramientas
{
    // El límite del cliente que tarda en mandar el mensaje siguiente: lo que empieza a llegar cuando el ssh_set_cwd ya terminó
    // cuenta como posterior (su respuesta pudo verse), aunque el modelo lo lanzara en el mismo turno: el servidor no puede
    // distinguir las dos cosas. Medido con el binario: con un cliente que mandaba cada
    // mensaje por separado, una escritura de 16 MiB detrás de un ssh_set_cwd que fallaba cayó en el directorio anterior 3 de 3.
    public sealed partial class HerramientasSshTests
    {
        // El ssh_set_cwd falla y termina; después llega, entera, la línea del ssh_exec: no lo espera ni falla por él, y corre en el
        // directorio que haya (el anterior: el que dijo la respuesta del ssh_set_cwd).
        [Fact]
        public async Task LineaQueEmpiezaALlegarConElSetCwdYaTerminado_NoLoEsperaYCorreEnElDirectorioQueHaya()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            Pipe entrada = new();
            await using TransporteStdio transporte = new(entrada.Reader.AsStream(), new MemoryStream(), llegadas, null);
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(15));
            const string ArgumentosExec = "{\"destino\":\"servidor\",\"comando\":\"echo testigo_cliente_lento\"}";

            // Act: llega el ssh_set_cwd, que falla y termina; después llega el ssh_exec.
            _ = await entrada.Writer.WriteAsync(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(1, "ssh_set_cwd", ArgumentosCwdInexistente) + "\n"), plazo.Token);
            _ = await transporte.MessageReader.ReadAsync(plazo.Token);
            Exception? errorCwd = await Record.ExceptionAsync(async () => await llegadas.Filtro(async (_, token) =>
            {
                ResultadoDirectorioTrabajo fijado = await _herramientas.FijarDirectorioAsync("servidor", "/srv/ruta_inexistente", token);
                return new CallToolResult { Content = [new TextContentBlock { Text = fijado.ToString() }] };
            })(LlegadasPeticionesTests.Contexto(new RequestId(1), "ssh_set_cwd", ArgumentosCwdInexistente), default));
            _ = await entrada.Writer.WriteAsync(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(2, "ssh_exec", ArgumentosExec) + "\n"), plazo.Token);
            _ = await transporte.MessageReader.ReadAsync(plazo.Token);
            Exception? errorExec = await Record.ExceptionAsync(async () => await llegadas.Filtro((_, token) => new ValueTask<CallToolResult>(_herramientas.EjecutarAsync("servidor", "echo testigo_cliente_lento", esperarSegundos: 10, cancellationToken: token)))(LlegadasPeticionesTests.Contexto(new RequestId(2), "ssh_exec", ArgumentosExec), default));
            await entrada.Writer.CompleteAsync();

            // Assert
            _ = errorCwd.Should().BeOfType<NativeSshException>();
            _ = errorExec.Should().BeNull("empezó a llegar con el ssh_set_cwd ya terminado: cuenta como posterior");
            _ = IsEnviado("echo testigo_cliente_lento").Should().BeTrue("corre en el directorio que haya, el anterior");
        }

        // Igual si el ssh_set_cwd terminó sin llegar a registrar su cambio (lo rechazó, p. ej., la validación de sus argumentos):
        // eso lo decide el filtro del transporte, no la herramienta. Lo que llega cuando ya terminó no lo espera ni falla por él.
        [Fact]
        public async Task LineaQueEmpiezaALlegarConElSetCwdYaTerminadoSinRegistrarSuCambio_NoLoEsperaYCorre()
        {
            // Arrange
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            Pipe entrada = new();
            await using TransporteStdio transporte = new(entrada.Reader.AsStream(), new MemoryStream(), llegadas, null);
            using CancellationTokenSource plazo = new(TimeSpan.FromSeconds(15));
            const string ArgumentosExec = "{\"destino\":\"servidor\",\"comando\":\"echo testigo_tras_el_rechazo\"}";

            // Act: llega el ssh_set_cwd, que se rechaza antes de su herramienta y termina; después llega el ssh_exec.
            _ = await entrada.Writer.WriteAsync(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(1, "ssh_set_cwd", ArgumentosCwdInexistente) + "\n"), plazo.Token);
            _ = await transporte.MessageReader.ReadAsync(plazo.Token);
            Exception? errorCwd = await Record.ExceptionAsync(async () => await llegadas.Filtro((_, _) => throw new NativeSshException("argumento rechazado antes de la herramienta"))(LlegadasPeticionesTests.Contexto(new RequestId(1), "ssh_set_cwd", ArgumentosCwdInexistente), default));
            _ = await entrada.Writer.WriteAsync(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(2, "ssh_exec", ArgumentosExec) + "\n"), plazo.Token);
            _ = await transporte.MessageReader.ReadAsync(plazo.Token);
            Exception? errorExec = await Record.ExceptionAsync(async () => await llegadas.Filtro((_, token) => new ValueTask<CallToolResult>(_herramientas.EjecutarAsync("servidor", "echo testigo_tras_el_rechazo", esperarSegundos: 10, cancellationToken: token)))(LlegadasPeticionesTests.Contexto(new RequestId(2), "ssh_exec", ArgumentosExec), default));
            await entrada.Writer.CompleteAsync();

            // Assert
            _ = errorCwd.Should().BeOfType<NativeSshException>();
            _ = errorExec.Should().BeNull("empezó a llegar con el ssh_set_cwd ya terminado: cuenta como posterior");
            _ = IsEnviado("echo testigo_tras_el_rechazo").Should().BeTrue();
        }
    }
}
