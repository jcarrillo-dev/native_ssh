using FluentAssertions;
using ModelContextProtocol.Protocol;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // Casos de los textos de error:
    // - un perfil que cruza las salidas ('exec 3>&1 1>&2 2>&3') o las junta en un terminal ('script'): antes «El shell de login
    //   terminó antes de ejecutar la orden» (falso: se ejecutó) citando el contenido del archivo; ahora el error de la mezcla,
    //   sin citar nada de lo que llegó (lo mismo con el sshd local y el perfil en BASH_ENV: PerfilPorBashEnvTests);
    // - un LC_ALL con un locale que no está instalado: la búsqueda sin coincidencias daba el aviso de setlocale como error y
    //   ssh_stat «error … (código 0)»; ahora salen como sin el perfil.
    public sealed partial class ContenedorSudoTests
    {
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian, "exec 3>&1 1>&2 2>&3")]
        [InlineData(ContenedorSudo.CentOs, "exec 3>&1 1>&2 2>&3")]
        [InlineData(ContenedorSudo.Debian, "[ -z \"$NS_SCRIPT\" ] && [ -n \"$BASH_EXECUTION_STRING\" ] && export NS_SCRIPT=1 && exec script -qec \"$BASH_EXECUTION_STRING\" /dev/null")]
        public async Task PerfilQueCruzaLasSalidas_ErrorDeMezclaSinCitarElContenido(string distro, string linea)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas();
            string directorio = entorno.DirectorioUsuario;
            _ = entorno.Servidor.ComoUsuario("printf 'contenido-secreto-1\\ncontenido-secreto-2\\n' > \"$1/datos.txt\"", directorio);
            RomperBashrc(entorno, linea);
            try
            {
                // Act
                string[] resultados =
                [
                    await IntentoAsync(() => h.LeerArchivoAsync(entorno.Destino, $"{directorio}/datos.txt")),
                    await IntentoAsync(() => h.BuscarAsync(entorno.Destino, "contenido", directorio)),
                    await IntentoAsync(() => h.BuscarPorNombreAsync(entorno.Destino, "*.txt", directorio))
                ];

                // Assert
                salida.WriteLine(string.Join("\n--\n", resultados));
                _ = resultados.Should().OnlyContain(r => r.StartsWith("ERROR: ", StringComparison.Ordinal) && r.Contains("mezcla los errores") && !r.Contains("contenido-secreto") && !r.Contains("__NS_"));
            }
            finally
            {
                RestaurarBashrc(entorno);
            }
        }

        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.CentOs)]
        public async Task PerfilConUnLocaleNoInstalado_LasLecturasSalenComoSinElPerfil(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas();
            string directorio = entorno.DirectorioUsuario;
            _ = entorno.Servidor.ComoUsuario("printf 'linea1\\nlinea2\\n' > \"$1/datos.txt\"", directorio);
            RomperBashrc(entorno, "export LC_ALL=xx_YY.UTF-8 LANG=xx_YY");
            try
            {
                // Act
                string leido = await h.LeerArchivoAsync(entorno.Destino, $"{directorio}/datos.txt");
                string sinCoincidencias = await h.BuscarAsync(entorno.Destino, "zzzqqq", directorio);
                CallToolResult metadatos = await h.ConsultarMetadatosHerramientaAsync(entorno.Destino, $"{directorio}/datos.txt");

                // Assert
                salida.WriteLine($"{leido}\n{sinCoincidencias}\n{Texto(metadatos)}");
                _ = leido.Should().Be("[Líneas 1-2 de 2]\nlinea1\nlinea2\n");
                _ = sinCoincidencias.Should().StartWith("No se encontraron").And.NotContain("setlocale");
                _ = metadatos.IsError.Should().NotBe(true);
                _ = Texto(metadatos).Should().Contain("\"tamanoBytes\":14").And.NotContain("error");
            }
            finally
            {
                RestaurarBashrc(entorno);
            }
        }
    }
}
