using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;

namespace NativeSsh.Test.Herramientas.SoloLectura
{
    public sealed partial class SoloLecturaConexionTests
    {
        // ssh_info dice el directorio de trabajo y sondea en él: espera a los ssh_set_cwd en curso del destino, como las demás
        // herramientas que dependen del directorio (por HTTP, o con otro texto de destino, no hay barrera de llegadas que lo
        // ordene). Con lo guardado (sin sondeo), antes respondía al momento con el directorio anterior.
        [Fact]
        public async Task Info_ConUnSetCwdEnCurso_EsperaYDaElDirectorioQueDeja()
        {
            // Arrange
            _fabrica.HuellaHost = "ssh-ed25519 SHA256:misma-maquina";
            HerramientasSsh herramientas = Crear("");
            _ = (await herramientas.FijarDirectorioAsync("web", "/proyecto/viejo")).Directorio.Should().Be("/proyecto/viejo");
            _ = await herramientas.InformarHerramientaAsync("web", detalle: true);

            // Act
            Task<string> tarea;
            using (CambioDirectorio cambio = _gestor!.CambiosDirectorio.Iniciar(_gestor.ParsearDestino("web").ClaveSesion))
            {
                tarea = herramientas.InformarHerramientaAsync("web", detalle: true);
                _gestor.ObtenerSesion("web").FijarDirectorio("/proyecto/nuevo");
                // El ssh_set_cwd simulado se fija: sin la marca, lo que lo esperaba no se enviaría.
                cambio.MarcarFijado();
            }

            string info = await tarea.WaitAsync(Limite);

            // Assert
            _ = info.Should().Contain("directorio de trabajo '/proyecto/nuevo'").And.NotContain("'/proyecto/viejo'");
        }
    }
}
