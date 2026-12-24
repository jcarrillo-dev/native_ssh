using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // 'enable -n cd' en el shell persistente, con el /usr/bin/cd de serie de la familia Red Hat (CentOS Stream 10, UBI 9: un
    // script 'builtin cd "$@"' que sale con 0 y no mueve el shell) y sin ninguno (Debian). Ni ssh_set_cwd da por fijado un
    // directorio en el que el shell no entró (tampoco la vuelta a $HOME), ni un comando corre en otro directorio del que cree
    // native_ssh, y una escritura relativa va al directorio de native_ssh y lo dice.
    public sealed partial class ContenedorSudoTests
    {
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        public async Task CdDesactivado_NadaCorreNiSeEscribeEnOtroDirectorio(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas();
            string x = $"{entorno.DirectorioUsuario}/x";
            string y = $"{entorno.DirectorioUsuario}/y";
            _ = entorno.Root("mkdir -m 0755 \"$1\" \"$2\" && printf 'ORIGINAL_DE_X\\n' > \"$1/rel.txt\" && chown -R \"$3:$3\" \"$1\" \"$2\"", x, y, entorno.Servidor.Usuario);
            _ = (await h.FijarDirectorioAsync(entorno.Destino, x)).Directorio.Should().Be(x);
            ResultadoComando hostil = await h.EjecutarAsync(entorno.Destino, "enable -n cd; true", 30, 30).ComoComando();
            _ = hostil.Estado.Should().Be(EstadoPeticionEnum.Completado, hostil.Aviso);

            // Act
            Exception? fijarOtro = await Record.ExceptionAsync(() => h.FijarDirectorioAsync(entorno.Destino, y));
            string? trasFijarOtro = entorno.Gestor.ObtenerSesion(entorno.Destino).DirectorioTrabajo;
            ResultadoComando enX = await h.EjecutarAsync(entorno.Destino, "command touch testigo_en_x", 30, 30).ComoComando();
            Exception? volver = await Record.ExceptionAsync(() => h.FijarDirectorioAsync(entorno.Destino, string.Empty));
            string? trasVolverDir = entorno.Gestor.ObtenerSesion(entorno.Destino).DirectorioTrabajo;
            ResultadoComando trasVolver = await h.EjecutarAsync(entorno.Destino, "command touch testigo_tras_volver", 30, 30).ComoComando();
            ResultadoEscritura escritura = await h.EscribirArchivoAsync(entorno.Destino, "rel.txt", "NUEVO\n", overwrite: true);
            string enXTrasTodo = entorno.Root("cat -- \"$1/rel.txt\"; ls -A -- \"$1\"", x);

            // Assert
            salida.WriteLine($"{distro}: set_cwd(y): {fijarOtro?.Message}\nen x: {enX.Estado} {enX.Aviso}\nvolver: {volver?.Message}\ntras volver: {trasVolver.Estado} {trasVolver.Aviso}\nescritura: {escritura.Ruta}\nx: {enXTrasTodo}");
            _ = fijarOtro.Should().BeOfType<NativeSshException>().Which.Message.Should().NotContain("no es un directorio, o falta el permiso de paso");
            _ = trasFijarOtro.Should().Be(x);
            _ = enX.Estado.Should().Be(EstadoPeticionEnum.Completado, "el shell sigue en x, que es el directorio de native_ssh: {0}", enX.Aviso);
            _ = volver.Should().BeOfType<NativeSshException>().Which.Message.Should().StartWith("No se ha cambiado el directorio de trabajo: el shell no quedó en $HOME (").And.Contain($"sigue siendo {x}. Los comandos siguientes se ejecutan en él.").And.Contain("ssh_reset_shell").And.NotContain("restablecido");
            _ = trasVolverDir.Should().Be(x, "la vuelta a $HOME no se hizo: native_ssh sigue en x, donde está el shell");
            _ = trasVolver.Estado.Should().Be(EstadoPeticionEnum.Completado, trasVolver.Aviso);
            _ = escritura.Ruta.Should().Be($"{x}/rel.txt", "la escritura relativa va al directorio de native_ssh y la respuesta lo dice");
            _ = enXTrasTodo.Should().Be("NUEVO\nrel.txt\ntestigo_en_x\ntestigo_tras_volver\n");
        }
    }
}
