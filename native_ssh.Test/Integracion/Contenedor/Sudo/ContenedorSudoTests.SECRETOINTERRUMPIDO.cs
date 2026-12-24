using System.Text;
using FluentAssertions;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // La regla de los saltos tras una interrupción (PaginadorSalida.FinalesInterrumpidos): lo que el programa escribe al recibir
    // el Ctrl+C de ssh_cancel (aquí, el principio de un secreto de la sesión) sale como la marca si detrás solo llegan saltos de
    // línea, como el que escribe bash al matar el trabajo en primer plano. Se mide en las versiones de bash más antiguas que se
    // prueban (CentOS 7, 4.2.46; Rocky Linux 8, 4.4.20; Ubuntu 20.04, 5.0.17) y en Debian: el programa lo escribe en su trampa
    // de SIGINT y se mata con SIGINT, y lo que llega detrás del Ctrl+C se dice en la salida de la prueba.
    public sealed partial class ContenedorSudoTests
    {
        [TheoryContenedor]
        [InlineData(CentOs7)]
        [InlineData(Rocky8)]
        [InlineData(Ubuntu2004)]
        [InlineData(ContenedorSudo.Debian)]
        public async Task SshCancel_ElProgramaEscribeElPrincipioDeUnSecretoAlMorir_SaleComoLaMarca(string distro)
        {
            // Arrange: el secreto en la sesión, y un programa que con la trampa ya puesta dice «listo».
            const string Secreto = "Hx7Qm2Kt9Lw4Pz";
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas();
            ResultadoComando lectura = await h.EjecutarAsync(entorno.Destino, "read -r PW; echo leida", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(entorno.Gestor, lectura.Id);
            ResultadoComando entrada = await FiltroPrueba.PorElFiltro(() => h.EnviarEntradaAsync(lectura.Id, Secreto, esperarSegundos: 10, secreto: true)).ComoComando();
            _ = entrada.Estado.Should().Be(EstadoPeticionEnum.Completado, entrada.Salida);
            ResultadoComando lanzado = await FiltroPrueba.PorElFiltro(() => h.EjecutarAsync(entorno.Destino, "( trap 'printf %s \"${PW:0:6}\"; trap - INT; kill -INT $BASHPID' INT; echo listo; while :; do sleep 1; done )", esperarSegundos: 0)).ComoComando();
            Peticion peticion = entorno.Gestor.BuscarPeticion(lanzado.Id);
            await EsperasPrueba.EsperarSalidaAsync(entorno.Gestor, lanzado.Id, "listo");

            // Act
            ResultadoComando cancelada = await FiltroPrueba.PorElFiltro(() => h.CancelarAsync(lanzado.Id)).ComoComando();
            ResultadoComando entera = await FiltroPrueba.PorElFiltro(() => h.LeerSalidaAsync(lanzado.Id, 0)).ComoComando();
            byte[] crudo = new byte[64 * 1024];
            LecturaSalida leida = peticion.Salida.Leer(0, crudo);
            int interrupcion = (int)Math.Clamp((leida.Interrupcion ?? leida.Fin) - leida.Desde, 0, leida.Copiados);
            string detras = Encoding.UTF8.GetString(crudo, interrupcion, leida.Copiados - interrupcion).Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal).Replace("\u001b", "\\e", StringComparison.Ordinal).Replace(Secreto[..6], "<principio>", StringComparison.Ordinal);
            salida.WriteLine($"{distro}: detrás del Ctrl+C llegó «{detras}»; ssh_cancel: «{cancelada.Salida}»; desde 0: «{entera.Salida}»");

            // Assert
            _ = cancelada.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
            foreach (string texto in (string[])[cancelada.Salida, entera.Salida])
            {
                _ = texto.Should().Contain("listo").And.Contain(TapadoSecretos.Marca);
                _ = texto.Replace(TapadoSecretos.Marca, string.Empty, StringComparison.Ordinal).Should().NotContain(Secreto[..3]);
            }
        }
    }
}
