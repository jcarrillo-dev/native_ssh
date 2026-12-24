using System.Linq;
using System.Net;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Herramientas.Escritura
{
    public sealed partial class ColocacionInterrumpidaTests
    {
        // Subida cancelada antes de colocar: el borrado del temporal ya se mandó y la sesión se cierra (ssh_disconnect a la vez)
        // cuando el canal del borrado ya dio su resultado, antes de que la subida lo mire. Si salió con un código, o sin un resultado
        // fiable (sin marca de que el programa arrancara), se dice lo de siempre (que no se pudo borrar, o que no se pudo comprobar),
        // pero no que ssh_status lo lista: la sesión en que se subió ya se cerró. El cierre llega en el 'finally' del canal
        // (SesionShell.AntesDeLiberarCanalExecPrueba): el resultado o el error del borrado ya se decidieron con la sesión abierta.
        [Theory]
        [InlineData("codigo")]
        [InlineData("sin_comprobar")]
        public async Task Subida_CanceladaYLaSesionSeCierraConElBorradoYaMandado_NoPrometeSshStatus(string borrado)
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _isFlujoSoportado = true;
            HerramientasSsh? herramientas = null;
            herramientas = Crear(antesDeColocar: () =>
            {
                _ = _gestor!.BuscarPeticion(herramientas!.Estado().Transferencias!.Single().Id).SolicitarCancelacion();
                return Task.CompletedTask;
            });
            byte[] datos = EnBandeja("origen_borrado.txt", "contenido-subido\n");
            _guionExtra = comando => PrepararYComprobar(comando, datos) is { } respuesta ? respuesta
                : comando.Contains("command rm -f -- ", StringComparison.Ordinal)
                    ? borrado == "codigo" ? new RespuestaFalsa("rm: no se pudo\n", 1) : new RespuestaFalsa(string.Empty, 0, IsSinPrograma: true)
                : null;
            Task? desconexion = null;
            int cierres = 0;
            HerramientasSsh.AntesDeBorrarParcialPrueba.Value = _ =>
            {
                SesionShell sesion = _gestor!.ListarSesiones().Single();
                sesion.AntesDeLiberarCanalExecPrueba = () =>
                {
                    if (Interlocked.Increment(ref cierres) != 1)
                        return;
                    desconexion = _gestor.DesconectarConLimpiezaAsync(_gestor.ParsearDestino("ventana.ejemplo"));
                    EsperasPrueba.EsperarHastaAsync(() => sesion.IsCerrada, EsperasPrueba.LimiteShell).GetAwaiter().GetResult();
                };
                return Task.CompletedTask;
            };

            // Act
            ResultadoComando final;
            try
            {
                ResultadoComando subida = await herramientas.SubirArchivoAsync("ventana.ejemplo", "origen_borrado.txt", "/srv/borrado.conf", overwrite: true, esperarSegundos: 0).ComoComando();
                await _gestor!.BuscarPeticion(subida.Id).Finalizacion.WaitAsync(Limite);
                final = await herramientas.LeerSalidaAsync(subida.Id, desdeByte: 0).ComoComando();
            }
            finally
            {
                HerramientasSsh.AntesDeBorrarParcialPrueba.Value = null;
            }

            await desconexion!.WaitAsync(Limite);

            // Assert
            using AssertionScope condiciones = new();
            _ = cierres.Should().Be(1, "precondición: el borrado se mandó y la sesión se cerró con su resultado ya decidido");
            _ = final.Estado.Should().Be(EstadoPeticionEnum.Cancelado, final.Salida);
            _ = final.Salida.Should().Contain(borrado == "codigo" ? "No se pudo borrar lo subido (" : "No se pudo comprobar si se borró lo subido (")
                .And.Contain(borrado == "codigo" ? "(el borrado salió con el código 1" : "la orden de borrado no dio un resultado fiable")
                .And.Contain("(ssh_status no lo lista: la sesión con ana@ventana.ejemplo:22 en la que se subió ya se cerró)")
                .And.NotContain("ssh_status lo lista)")
                .And.NotContain("native_ssh no abre otra para borrarlo");
        }

        // El borrado del temporal ya en marcha (su canal pedido, colgado en el servidor) cuando el cierre de la sesión lo corta: pudo
        // ejecutarse antes del corte, así que la subida dice que no se pudo comprobar si se borró, sin prometer ssh_status (la
        // sesión ya se cerró). Antes decía lo mismo que si el cierre lo hubiera cortado sin pedirlo: «Sigue en ese servidor».
        [Fact]
        public async Task Subida_CanceladaYElCierreCortaElBorradoEnVuelo_NoSePudoComprobarSiSeBorro()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _isFlujoSoportado = true;
            HerramientasSsh? herramientas = null;
            herramientas = Crear(antesDeColocar: () =>
            {
                _ = _gestor!.BuscarPeticion(herramientas!.Estado().Transferencias!.Single().Id).SolicitarCancelacion();
                return Task.CompletedTask;
            });
            byte[] datos = EnBandeja("origen_en_vuelo.txt", "contenido-subido\n");
            _guionExtra = comando => PrepararYComprobar(comando, datos) is { } respuesta ? respuesta
                : IsBorradoDelTemporal(comando) ? new RespuestaFalsa(string.Empty, 0, ComportamientoFalsoEnum.Colgado)
                : null;
            Task? desconexion = null;
            HerramientasSsh.AntesDeBorrarParcialPrueba.Value = parcial =>
            {
                desconexion = Task.Run(async () =>
                {
                    await EsperasPrueba.EsperarHastaAsync(() => _fabrica.Ultima!.Comandos.Any(c => IsBorradoDelTemporal(c)), EsperasPrueba.LimiteShell);
                    _ = await _gestor!.DesconectarConLimpiezaAsync(_gestor.ParsearDestino("ventana.ejemplo"));
                });
                return Task.CompletedTask;
            };

            // Act
            ResultadoComando final;
            try
            {
                ResultadoComando subida = await herramientas.SubirArchivoAsync("ventana.ejemplo", "origen_en_vuelo.txt", "/srv/en_vuelo.conf", overwrite: true, esperarSegundos: 0).ComoComando();
                await _gestor!.BuscarPeticion(subida.Id).Finalizacion.WaitAsync(Limite);
                final = await herramientas.LeerSalidaAsync(subida.Id, desdeByte: 0).ComoComando();
            }
            finally
            {
                HerramientasSsh.AntesDeBorrarParcialPrueba.Value = null;
            }

            await desconexion!.WaitAsync(Limite);

            // Assert
            using AssertionScope condiciones = new();
            _ = _fabrica.Ultima!.Comandos.Should().Contain(c => IsBorradoDelTemporal(c), "precondición: el borrado se mandó");
            _ = final.Estado.Should().Be(EstadoPeticionEnum.Cancelado, final.Salida);
            _ = final.Salida.Should().Contain("No se pudo comprobar si se borró lo subido (").And.Contain("la sesión con ana@ventana.ejemplo:22 se cerró con el borrado ya en marcha")
                .And.Contain("(ssh_status no lo lista: la sesión con ana@ventana.ejemplo:22 en la que se subió ya se cerró)")
                .And.NotContain("Sigue en ese servidor").And.NotContain("ssh_status lo lista)");
        }

        // Lo mismo en una escritura con un contenido grande volcado por canales: cancelada antes de colocar, su borrado del temporal
        // (por un canal de control) va en marcha cuando el cierre de la sesión lo corta: no se pudo comprobar si se borró.
        [Fact]
        public async Task EscrituraVolcadaPorCanales_CanceladaYElCierreCortaElBorradoEnVuelo_NoSePudoComprobarSiSeBorro()
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _isFlujoSoportado = true;
            using CancellationTokenSource cancelacion = new();
            HerramientasSsh herramientas = Crear(tamanoTrozo: 1024, antesDeColocar: () =>
            {
                cancelacion.Cancel();
                return Task.CompletedTask;
            });
            // La preparación y la comprobación del contenido (2000 'x', lo que vuelca Volcar) salen bien: la cancelación llega antes
            // de colocar.
            byte[] datos = Encoding.UTF8.GetBytes(new string('x', 2000));
            _guionExtra = comando => PrepararYComprobar(comando, datos) is { } respuesta ? respuesta
                : IsBorradoDelTemporal(comando) ? new RespuestaFalsa(string.Empty, 0, ComportamientoFalsoEnum.Colgado)
                : null;
            Task desconexion = Task.Run(async () =>
            {
                await EsperasPrueba.EsperarHastaAsync(() => _fabrica.Ultima?.Comandos.Any(c => IsBorradoDelTemporal(c)) == true, Limite);
                _ = await _gestor!.DesconectarConLimpiezaAsync(_gestor.ParsearDestino("ventana.ejemplo"));
            });

            // Act
            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);
            Exception? error = await Record.ExceptionAsync(() => herramientas.EscribirArchivoAsync("ventana.ejemplo", "/tmp/en_vuelo.txt", volcado.Marca, overwrite: true, contexto: contexto, cancellationToken: cancelacion.Token).WaitAsync(Limite));
            await desconexion.WaitAsync(Limite);

            // Assert
            using AssertionScope condiciones = new();
            _ = _fabrica.Ultima!.Comandos.Should().Contain(c => IsBorradoDelTemporal(c), "precondición: el borrado se pidió");
            _ = error.Should().BeOfType<OperationCanceledException>("precondición: la cancelación llegó antes de colocar");
            _ = error?.Message.Should().Contain("No se pudo comprobar si se borró lo subido (").And.Contain("la sesión con ana@ventana.ejemplo:22 se cerró con el borrado ya en marcha")
                .And.Contain("(ssh_status no lo lista: la sesión con ana@ventana.ejemplo:22 en la que se subió ya se cerró)")
                .And.NotContain("Sigue en ese servidor").And.NotContain("ssh_status lo lista)");
        }

        // El borrado del temporal (HerramientasSsh.ConstruirScriptBorrar), y no otra orden con «command rm -f -- »: el script de
        // preparación de la subida también lleva uno (ConstruirScriptPrepararSubida), y esperar a ese mandaba el ssh_disconnect antes
        // de pedir el borrado.
        private static bool IsBorradoDelTemporal(string comando) =>
            comando.Contains("command rm -f -- '", StringComparison.Ordinal) && comando.Contains(".parcial' || exit 1", StringComparison.Ordinal);
    }
}
