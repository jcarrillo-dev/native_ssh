using System.Linq;
using System.Net;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Herramientas.Escritura
{
    // Lo mismo cuando de la colocación solo llega el anuncio final: el Ctrl+C de un ssh_cancel o de un plazo que vence hace que el
    // terminal tire los anteriores si el servidor aún no los había recogido, y el script escribe el final después. Antes, con el
    // contenido nuevo ya puesto, el error decía que el archivo no se había modificado y que lo subido seguía para reanudar.
    public sealed partial class ColocacionInterrumpidaTests
    {
        private static RespuestaFalsa SoloElFinalTrasCtrlC(string comando, string fase = "colocado") =>
            new(string.Empty, 130, ComportamientoFalsoEnum.Colgado, TrasCtrlC: $"__NS_W_{ExtraerIdMarcasEscritura(comando)}__ {FinalLimpio(fase)}\n");

        // Por cualquiera de los tres caminos con que el script pone el contenido.
        [Theory]
        [InlineData(false, "colocado", "ya tiene el contenido nuevo completo (renombrado atómico).")]
        [InlineData(true, "colocado", "ya tiene el contenido nuevo completo (renombrado atómico).")]
        [InlineData(false, "creado", "ya se creó con el contenido nuevo completo.")]
        [InlineData(true, "creado", "ya se creó con el contenido nuevo completo.")]
        [InlineData(false, "escrito", "ya tiene el contenido nuevo completo (escrito en el sitio).")]
        [InlineData(true, "escrito", "ya tiene el contenido nuevo completo (escrito en el sitio).")]
        public async Task Subida_CortadaYSoloLlegaElAnuncioFinal_DiceQueYaEstaColocado(bool isPlazo, string fase, string esperado)
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _isFlujoSoportado = true;
            HerramientasSsh herramientas = Crear();
            byte[] datos = EnBandeja("origen_final.txt", "contenido-colocado\n");
            TaskCompletionSource colocando = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _guionExtra = comando =>
            {
                if (PrepararYComprobar(comando, datos) is { } respuesta)
                    return respuesta;
                if (!ConexionFalsa.IsPrimerArgumento(comando, "/srv/final.conf"))
                    return null;

                _ = colocando.TrySetResult();
                return SoloElFinalTrasCtrlC(comando, fase);
            };
            // El shell, abierto antes: el plazo de 1 s es para la colocación, no para abrir en frío la sesión y el shell.
            _ = await herramientas.EjecutarAsync("ventana.ejemplo", "true", esperarSegundos: 10).ComoComando();

            // Act
            ResultadoComando subida = await herramientas.SubirArchivoAsync("ventana.ejemplo", "origen_final.txt", "/srv/final.conf", overwrite: true, timeoutSegundos: isPlazo ? 1 : 60, esperarSegundos: 0).ComoComando();
            await colocando.Task.WaitAsync(Limite);
            if (!isPlazo)
                _ = await herramientas.CancelarAsync(subida.Id);
            Peticion peticion = _gestor!.BuscarPeticion(subida.Id);
            await peticion.Finalizacion.WaitAsync(Limite);
            ResultadoComando final = await herramientas.LeerSalidaAsync(subida.Id, desdeByte: 0).ComoComando();

            // Assert
            _ = peticion.Estado.Should().Be(isPlazo ? EstadoPeticionEnum.TiempoAgotado : EstadoPeticionEnum.Cancelado);
            _ = final.Salida.Should().Contain($"'/srv/final.conf' {esperado}")
                .And.NotContain("No se llegó a modificar").And.NotContain("para reanudar").And.NotContainEquivalentOf("lo subido se conserva");
            _ = _gestor.ObtenerSesion("ventana.ejemplo").ParcialesRemotos.Should().BeEmpty("el temporal de una subida ya colocada no se guarda para reanudar");
        }

        // Una escritura con el contenido volcado a un temporal y una corriente, que va entera por la entrada del script.
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task Escritura_CortadaYSoloLlegaElAnuncioFinal_DiceQueYaEstaColocado(bool isVolcada, bool isPlazo)
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.ErrorFlujo = new CanalRechazadoException("MaxSessions");
            // El shell, abierto antes con el mismo gestor y sin el plazo forzado: el segundo es para la colocación.
            HerramientasSsh sinPlazo = Crear();
            _ = await sinPlazo.EjecutarAsync("ventana.ejemplo", "true", esperarSegundos: 10).ComoComando();
            HerramientasSsh herramientas = isPlazo ? new(_gestor!, _opciones!) { TimeoutForzado = TimeSpan.FromSeconds(1) } : sinPlazo;
            TaskCompletionSource colocando = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _guionExtra = comando =>
            {
                if (!ConexionFalsa.IsPrimerArgumento(comando, "/srv/final.conf"))
                    return null;

                _ = colocando.TrySetResult();
                return SoloElFinalTrasCtrlC(comando);
            };
            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);

            // Act
            Task<ResultadoEscritura> escritura = isVolcada
                ? herramientas.EscribirArchivoAsync("ventana.ejemplo", "/srv/final.conf", volcado.Marca, overwrite: true, contexto: contexto)
                : herramientas.EscribirArchivoAsync("ventana.ejemplo", "/srv/final.conf", "contenido nuevo\n", overwrite: true);
            await colocando.Task.WaitAsync(Limite);
            if (!isPlazo)
                _ = await herramientas.CancelarAsync(_gestor!.ListarPeticiones().Single(p => p.Transferencia is null && p.Descripcion == "[ssh_write_file] /srv/final.conf").IdTexto);
            NativeSshException error = (await FluentActions.Awaiting(() => escritura.WaitAsync(Limite)).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().StartWith($"La escritura en '/srv/final.conf' no terminó (estado: {(isPlazo ? EstadoPeticionEnum.TiempoAgotado : EstadoPeticionEnum.Cancelado)}; petición ")
                .And.Contain("'/srv/final.conf' ya tiene el contenido nuevo completo (renombrado atómico).")
                .And.NotContain("No se llegó a modificar");
        }
    }
}
