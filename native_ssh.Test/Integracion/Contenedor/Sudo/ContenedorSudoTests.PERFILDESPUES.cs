using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // Un ~/.bashrc que escribe en stdout DESPUÉS de la orden (un 'trap … EXIT' del shell de login o un trabajo en segundo plano
    // que escribe tarde): lo que llega detrás del programa no es suyo. Antes, ssh_read_file y ssh_search lo daban como una línea
    // más del contenido con isError=false. Ahora el programa termina su stdout con una marca de
    // fin con un nonce por llamada y la salida tiene que terminar exactamente en ella: si no, error que nombra la causa, en las
    // lecturas, en '~', en la bajada y en los canales con efecto (las salidas guardadas: «no se pudo comprobar»).
    public sealed partial class ContenedorSudoTests
    {
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian, "trap 'echo adios-FALSO' EXIT")]
        [InlineData(ContenedorSudo.CentOs, "trap 'echo adios-FALSO' EXIT")]
        [InlineData(ContenedorSudo.Ubi, "trap 'echo adios-FALSO' EXIT")]
        [InlineData(ContenedorSudo.Debian, "( sleep 0.3; echo tarde-FALSO ) &")]
        [InlineData(ContenedorSudo.CentOs, "( sleep 0.3; echo tarde-FALSO ) &")]
        [InlineData(ContenedorSudo.Debian, "trap 'echo adios-FALSO >&2' EXIT")]
        [InlineData(ContenedorSudo.CentOs, "trap 'echo adios-FALSO >&2' EXIT")]
        public async Task PerfilQueEscribeDespuesDeLaOrden_ErrorQueNombraLaCausa(string distro, string linea)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            (HerramientasSsh h, string bandeja) = HerramientasTransferencia(entorno, canales: 1);
            string directorio = entorno.DirectorioUsuario;
            string carpeta = directorio[(directorio.LastIndexOf('/') + 1)..];
            _ = entorno.Servidor.ComoUsuario("printf 'linea1\\nlinea2\\n' > \"$1/datos.txt\"", directorio);
            RomperBashrc(entorno, linea);
            try
            {
                // Act
                string[] resultados =
                [
                    await IntentoAsync(() => h.LeerArchivoAsync(entorno.Destino, $"{directorio}/datos.txt")),
                    await IntentoAsync(() => h.LeerArchivoAsync(entorno.Destino, $"~/{carpeta}/datos.txt")),
                    await IntentoAsync(() => h.BuscarAsync(entorno.Destino, "linea", directorio)),
                    await IntentoAsync(() => h.BuscarPorNombreAsync(entorno.Destino, "*.txt", directorio)),
                    await IntentoAsync(() => h.ListarDirectoriosAsync(entorno.Destino, directorio, profundidadMax: 1, incluirArchivos: true))
                ];
                (EstadoPeticionEnum estadoBajada, string textoBajada) = await BajarHastaElFinAsync(h, entorno.Destino, $"{directorio}/datos.txt", "bajado.txt");

                // Assert
                salida.WriteLine($"{string.Join("\n--\n", resultados)}\nbajada: {estadoBajada}: {textoBajada}");
                _ = resultados.Should().OnlyContain(r => r.StartsWith("ERROR: ", StringComparison.Ordinal) && r.Contains("escribe en la salida después de la orden") && !r.Contains("FALSO") && !r.Contains("__NS_"));
                _ = estadoBajada.Should().Be(EstadoPeticionEnum.Error);
                _ = textoBajada.Should().Contain("escribe en la salida después de la orden").And.NotContain("está cambiando");
            }
            finally
            {
                RestaurarBashrc(entorno);
                Directory.Delete(bandeja, recursive: true);
            }
        }

        // Las salidas guardadas con ese perfil: el borrado al desconectar no se da ni por hecho ni por fallido.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.CentOs)]
        public async Task PerfilQueEscribeDespuesDeLaOrden_SalidasGuardadas_NoSeComprueba(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas();
            string? directorio = null;
            try
            {
                ResultadoComando r = await h.EjecutarAsync(entorno.Destino, "seq 1 3", esperarSegundos: 30, guardarSalida: true).ComoComando();
                directorio = r.Archivo is { } archivo ? archivo[..archivo.LastIndexOf('/')] : null;
                RomperBashrc(entorno, "trap 'echo adios-FALSO' EXIT");

                // Act
                ResultadoAccion desconexion = await h.DesconectarAsync(entorno.Destino);

                // Assert
                salida.WriteLine($"{r.Estado} {r.Archivo}\n{desconexion.Mensaje}");
                _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado);
                _ = desconexion.Mensaje.Should().Contain("No se pudo comprobar si se borraron").And.NotContain("Se borraron del servidor").And.NotContain("NO se pudieron borrar");
            }
            finally
            {
                RestaurarBashrc(entorno);
                if (directorio is not null)
                    _ = entorno.Servidor.RootConCodigo("rm -rf -- \"$1\"", directorio);
            }
        }
    }
}
