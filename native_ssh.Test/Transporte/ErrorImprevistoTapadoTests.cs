using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using NativeSsh.Buffers;
using NativeSsh.Ssh;
using NativeSsh.Test.Configuracion;
using NativeSsh.Test.Utilidades;
using Renci.SshNet.Messages.Transport;

namespace NativeSsh.Test.Transporte
{
    // El error de una llamada que tocó una sesión con secretos y que no es de native_ssh (un fallo imprevisto suyo o de una
    // biblioteca, que puede citar texto del servidor): el SDK lo registra entero cuando la llamada ya dejó de contar en su sesión,
    // así que sale sin la excepción de dentro y con su texto compuesto al responder y tapado con las sesiones de la llamada (una
    // ya liberada lo deja como la marca). Al modelo le llega lo mismo: el error genérico del SDK, que no cita el mensaje. Antes
    // salía la original, entera, y con la sesión liberada entre la respuesta y el registro, el texto del servidor salía en claro
    // en el log (la promesa de seguridad.md solo se cumplía con las de native_ssh).
    [Collection(ColeccionSecretosVivos.Nombre)]
    public sealed class ErrorImprevistoTapadoTests
    {
        private const string Secreto = "Hx4Jq-Zm8Wp-2Rv";

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task NoDeNativeSsh_ConSecretosEnLaLlamada_SaleSinLaDeDentroYTapado(bool isLiberadaAntes)
        {
            // Arrange
            SecretosSesion sesion = new();
            _ = sesion.Registrar(Encoding.UTF8.GetBytes(Secreto));
            try
            {
                // Act
                Exception? error = await Record.ExceptionAsync(() => FiltroPrueba.PorElFiltro(() =>
                {
                    ContextoTapado.Anotar(sesion);
                    if (isLiberadaAntes)
                        sesion.Liberar();
                    throw new InvalidOperationException($"fallo con /srv/{Secreto}", new ConexionCerradaPorElServidorException($"bye:{Secreto}", DisconnectReason.ByApplication));
                }));

                // Assert
                using (new AssertionScope())
                {
                    _ = error.Should().NotBeNull().And.NotBeAssignableTo<McpException>("al modelo le llega el mismo error genérico del SDK");
                    _ = error!.InnerException.Should().BeNull("sin la excepción de dentro");
                    _ = error.ToString().Should().NotContain(Secreto).And.Contain("[native_ssh: secreto oculto]");
                    if (!isLiberadaAntes)
                        _ = error.Message.Should().Contain("InvalidOperationException: fallo con /srv/[native_ssh: secreto oculto]", "el texto de la original, tapado");
                }
            }
            finally
            {
                sesion.Liberar();
            }
        }

        // Sin secretos en la llamada no hay nada que tapar: sale la misma, con la de dentro.
        [Fact]
        public async Task NoDeNativeSsh_SinSecretosEnLaLlamada_SaleLaMisma()
        {
            // Arrange
            InvalidOperationException original = new("fallo", new InvalidOperationException("dentro"));

            // Act
            Exception? error = await Record.ExceptionAsync(() => FiltroPrueba.PorElFiltro(() => Task.FromException<CallToolResult>(original)));

            // Assert
            _ = error.Should().BeSameAs(original);
        }

        // La cancelación de la llamada por el cliente (el token de su petición, cancelado) no se toca: el SDK la reconoce por su
        // tipo y su token, y no la registra ni responde con ella.
        [Fact]
        public async Task Cancelacion_DelCliente_ConSecretosEnLaLlamada_SaleLaMisma()
        {
            // Arrange
            SecretosSesion sesion = new();
            _ = sesion.Registrar(Encoding.UTF8.GetBytes(Secreto));
            using CancellationTokenSource cliente = new();
            OperationCanceledException original = new($"cancelada {Secreto}", cliente.Token);
            try
            {
                // Act
                Exception? error = await Record.ExceptionAsync(() => FiltroPrueba.PorElFiltro(() =>
                {
                    ContextoTapado.Anotar(sesion);
                    cliente.Cancel();
                    return Task.FromException<CallToolResult>(original);
                }, cliente.Token));

                // Assert
                _ = error.Should().BeSameAs(original);
            }
            finally
            {
                sesion.Liberar();
            }
        }

        // Una cancelación que no es la del cliente (la de un token interno: un plazo, el cierre de una sesión) es para el SDK un
        // error como cualquier otro, que registra entero: con secretos en la llamada, sale como cualquier excepción imprevista,
        // sin la de dentro y con su texto tapado (con la sesión ya liberada, como la marca). Antes salía la misma, viva.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Cancelacion_NoDelCliente_ConSecretosEnLaLlamada_SaleSinLaDeDentroYTapada(bool isLiberadaAntes)
        {
            // Arrange
            SecretosSesion sesion = new();
            _ = sesion.Registrar(Encoding.UTF8.GetBytes(Secreto));
            using CancellationTokenSource interno = new();
            interno.Cancel();
            try
            {
                // Act
                Exception? error = await Record.ExceptionAsync(() => FiltroPrueba.PorElFiltro(() =>
                {
                    ContextoTapado.Anotar(sesion);
                    if (isLiberadaAntes)
                        sesion.Liberar();
                    throw new OperationCanceledException($"plazo en /srv/{Secreto}", new ConexionCerradaPorElServidorException($"bye:{Secreto}", DisconnectReason.ByApplication), interno.Token);
                }));

                // Assert
                using (new AssertionScope())
                {
                    _ = error.Should().NotBeNull().And.NotBeAssignableTo<McpException>("al modelo le llega el mismo error genérico del SDK");
                    _ = error.Should().NotBeAssignableTo<OperationCanceledException>("no es la cancelación del cliente");
                    _ = error!.InnerException.Should().BeNull("sin la excepción de dentro");
                    _ = error.ToString().Should().NotContain(Secreto).And.Contain("[native_ssh: secreto oculto]");
                    if (!isLiberadaAntes)
                        _ = error.Message.Should().Contain("OperationCanceledException: plazo en /srv/[native_ssh: secreto oculto]", "el texto de la original, tapado");
                }
            }
            finally
            {
                sesion.Liberar();
            }
        }

        // Sin secretos en la llamada, la cancelación que no es del cliente sale la misma.
        [Fact]
        public async Task Cancelacion_NoDelCliente_SinSecretosEnLaLlamada_SaleLaMisma()
        {
            // Arrange
            OperationCanceledException original = new("plazo");

            // Act
            Exception? error = await Record.ExceptionAsync(() => FiltroPrueba.PorElFiltro(() => Task.FromException<CallToolResult>(original)));

            // Assert
            _ = error.Should().BeSameAs(original);
        }

        // El texto de una excepción imprevista se tapa antes de que el SDK la registre y el proveedor de logs la escape: un secreto
        // partido por un control o por una secuencia de escape se reconoce ya ahí, viéndolo a través. Si la sesión se libera antes
        // del registro, el proveedor ya no lo tapa, y escapada salía con el control a la vista entre sus dos trozos.
        [Theory]
        [InlineData("\u001b[0m")]
        [InlineData("\u001b]0;t\u0007")]
        [InlineData("\u0007")]
        [InlineData("\u001b")]
        public async Task NoDeNativeSsh_ConElSecretoPartidoPorUnControl_SaleTapado(string partidor)
        {
            // Arrange
            SecretosSesion sesion = new();
            _ = sesion.Registrar(Encoding.UTF8.GetBytes(Secreto));
            try
            {
                // Act
                Exception? error = await Record.ExceptionAsync(() => FiltroPrueba.PorElFiltro(() =>
                {
                    ContextoTapado.Anotar(sesion);
                    throw new InvalidOperationException($"fallo con /srv/{Secreto[..6]}{partidor}{Secreto[6..]}");
                }));

                // Assert
                using (new AssertionScope())
                {
                    _ = error.Should().NotBeNull().And.NotBeAssignableTo<McpException>();
                    _ = error!.Message.Should().NotContain(Secreto[..6]).And.NotContain(Secreto[6..]).And.Contain("fallo con /srv/[native_ssh: secreto oculto]");
                }
            }
            finally
            {
                sesion.Liberar();
            }
        }
    }
}
