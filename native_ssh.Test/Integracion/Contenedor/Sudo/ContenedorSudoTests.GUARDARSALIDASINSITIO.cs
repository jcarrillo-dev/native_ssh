using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // guardarSalida con el disco donde se guarda lleno de verdad: aquí, el /dev/shm del contenedor (64 MiB, con su bit sticky), al que
    // la prueba le deja medio MiB. Lo que el comando escribe cuando ya no cabe se pierde y, con él, su propio error, que va al mismo
    // archivo: la respuesta no lo da por completo aunque el comando salga con 0.
    public sealed partial class ContenedorSudoTests
    {
        private const string RellenoSinSitio = "/dev/shm/ns_relleno";
        private const string PrefijoSinSitio = "/dev/shm/native_ssh";

        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.Alpine)]
        [InlineData(CentOs7)]
        public async Task GuardarSalida_SinSitioDondeSeGuarda_NoSeDaPorCompleta(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            OpcionesNativeSsh opciones = entorno.Servidor.Opciones() with { PrefijoGuardado = PrefijoSinSitio };
            await using GestorSesiones gestor = entorno.Servidor.Gestor(opciones);
            HerramientasSsh h = new(gestor, opciones);
            Task<ResultadoComando> Guardar(string comando, int esperar = 60) => h.EjecutarAsync(entorno.Destino, comando, timeoutSegundos: 90, esperarSegundos: esperar, guardarSalida: true).ComoComando();
            try
            {
                string libre = entorno.Servidor.ComoUsuario("n=$(df -Pk /dev/shm | awk 'NR == 2 { print $4 }'); head -c \"$(( (n - 512) * 1024 ))\" /dev/zero > \"$1\"; df -Pk /dev/shm | awk 'NR == 2 { print $4 }'", RellenoSinSitio);

                // Act: el que no cabe, el que ya no encuentra sitio, uno con un secreto propio y, con sitio otra vez, uno entero.
                ResultadoComando cortado = await Guardar("seq 1 1000000; true");
                ResultadoComando nada = await Guardar("echo hola; true");
                ResultadoComando lector = await Guardar("read -r x; echo \"$x\"; true", esperar: 0);
                await EsperasPrueba.EsperarComandoEnviadoAsync(gestor, lector.Id);
                ResultadoComando secreto = await h.EnviarEntradaAsync(lector.Id, "Sc1", esperarSegundos: 30, secreto: true).ComoComando();
                _ = entorno.Servidor.ComoUsuario("rm -f -- \"$1\"", RellenoSinSitio);
                ResultadoComando entero = await Guardar("seq 1 200000");

                // Assert
                foreach (ResultadoComando r in new[] { cortado, nada, secreto, entero })
                    salida.WriteLine($"{r.Estado} {r.CodigoSalida} {r.Lineas} {r.Bytes} '{r.Aviso}'");
                using AssertionScope condiciones = new();
                _ = libre.Trim().Should().Be("512", "precondición: queda medio MiB");
                _ = (cortado.Estado, cortado.CodigoSalida).Should().Be((EstadoPeticionEnum.Completado, 0), "precondición: el comando acaba bien");
                _ = cortado.Lineas.Should().BeInRange(1, 999_999, "precondición: no cupo entera");
                _ = cortado.Aviso.Should().StartWith($"Salida guardada en {cortado.Archivo}").And.Contain("PUEDE ESTAR CORTADA");
                _ = cortado.Salida.Should().Contain("1\n2\n3\n4\n5\n");
                _ = nada.Lineas.Should().Be(0, "precondición: no cupo nada");
                _ = nada.Aviso.Should().StartWith($"Salida guardada en {nada.Archivo}").And.Contain("PUEDE ESTAR CORTADA");
                _ = secreto.Aviso.Should().StartWith($"Salida guardada en {secreto.Archivo}").And.Contain("PUEDE ESTAR CORTADA");
                _ = entero.Lineas.Should().Be(200_000);
                _ = entero.Aviso.Should().StartWith($"Salida completa guardada en {entero.Archivo}").And.NotContain("CORTADA");
            }
            finally
            {
                _ = await h.DesconectarAsync(entorno.Destino);
                _ = entorno.Servidor.ComoUsuario("rm -f -- \"$1\"; rmdir -- \"$2\"-*", RellenoSinSitio, PrefijoSinSitio);
            }
        }
    }
}
