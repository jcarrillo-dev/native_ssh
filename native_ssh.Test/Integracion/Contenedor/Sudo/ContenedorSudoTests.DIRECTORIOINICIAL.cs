using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // El directorio en que empiezan las rutas relativas y los comandos sin ssh_set_cwd, con sshd real: el $HOME de la cuenta
    // (passwd), en el que sshd abre la sesión. Si no existe (sshd deja el shell en '/'), o el perfil del login cambia $HOME,
    // no hay directorio en que resolverlas y nada relativo se hace; un perfil que solo hace 'cd' no cambia adónde van.
    public sealed partial class ContenedorSudoTests
    {
        // Cambia el $HOME de la cuenta de prueba en passwd mientras dura 'cuerpo' y lo deja como estaba (también si falla).
        private static async Task ConHomeEnPasswdAsync(Entorno entorno, string home, Func<Task> cuerpo)
        {
            _ = entorno.Root("cp /etc/passwd /etc/passwd.ns_home && awk -F: -v OFS=: -v u=\"$1\" -v h=\"$2\" '$1 == u { $6 = h } { print }' /etc/passwd.ns_home > /etc/passwd", entorno.Servidor.Usuario, home);
            try
            {
                await cuerpo();
            }
            finally
            {
                _ = entorno.Root("cat /etc/passwd.ns_home > /etc/passwd && rm -f /etc/passwd.ns_home");
            }
        }

        // Pone 'perfil' como ~/.bash_profile de la cuenta de prueba mientras dura 'cuerpo' y deja el que hubiera.
        private static async Task ConPerfilAsync(Entorno entorno, string perfil, Func<Task> cuerpo)
        {
            string ruta = $"/home/{entorno.Servidor.Usuario}/.bash_profile";
            _ = entorno.Root("if [ -e \"$1\" ]; then mv -- \"$1\" \"$1.ns_copia\"; fi; printf '%s\\n' \"$2\" > \"$1\" && chown \"$3:$3\" \"$1\"", ruta, perfil, entorno.Servidor.Usuario);
            try
            {
                await cuerpo();
            }
            finally
            {
                _ = entorno.Root("rm -f -- \"$1\"; if [ -e \"$1.ns_copia\" ]; then mv -- \"$1.ns_copia\" \"$1\"; fi", ruta);
            }
        }

        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.Alpine)]
        [InlineData(ContenedorSudo.CentOs)]
        public async Task SinHome_NadaRelativoNiNingunComandoCaeEnOtroDirectorio(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            string x = entorno.DirectorioUsuario;
            _ = entorno.Root("printf 'ORIGINAL\\n' > \"$1/rel.txt\" && chown \"$2:$2\" \"$1/rel.txt\"", x, entorno.Servidor.Usuario);
            await ConHomeEnPasswdAsync(entorno, "/home/ns_no_existe", async () =>
            {
                HerramientasSsh h = entorno.Herramientas();

                // Act
                ResultadoComando cd = await h.EjecutarAsync(entorno.Destino, $"cd '{x}' && pwd", 30, 30).ComoComando();
                Exception? escritura = await Record.ExceptionAsync(() => h.EscribirArchivoAsync(entorno.Destino, "rel.txt", "PISADO\n", overwrite: true));
                Exception? reemplazo = await Record.ExceptionAsync(() => h.ReemplazarContenidoArchivoAsync(entorno.Destino, "rel.txt", "ORIGINAL", "PISADO"));
                ResultadoComando pwd = await h.EjecutarAsync(entorno.Destino, "command touch testigo_sin_home; pwd -P", 30, 30).ComoComando();
                string enX = entorno.Root("cat -- \"$1/rel.txt\"; ls -A -- \"$1\"", x);

                // Assert
                salida.WriteLine($"{distro}: cd: {cd.Estado} {cd.Aviso}\nescritura: {escritura?.Message}\nreemplazo: {reemplazo?.Message}\npwd: {pwd.Estado} {pwd.Salida} {pwd.Aviso}\nx: {enX}");
                _ = enX.Should().Be("ORIGINAL\nrel.txt\n");
                _ = escritura.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("/home/ns_no_existe");
                _ = reemplazo.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("/home/ns_no_existe");
                _ = pwd.Estado.Should().Be(EstadoPeticionEnum.Error);
                _ = pwd.Aviso.Should().StartWith("El comando NO se ejecutó: no hay directorio de trabajo fijado con ssh_set_cwd");
                _ = entorno.Root("ls -A /").Should().NotContain("testigo_sin_home");
            });
        }

        // Un perfil que exporta otro $HOME: el shell ya no está donde sshd abrió la sesión según ese $HOME, y las lecturas
        // (por canales aparte, sin el perfil) siguen en el de la cuenta. Nada relativo se escribe en ninguno de los dos.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.CentOs)]
        public async Task PerfilQueExportaOtroHome_NiLaEscrituraRelativaNiElComandoVanAEl(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            string y = entorno.DirectorioUsuario;
            await ConPerfilAsync(entorno, $"export HOME='{y}'; cd ~", async () =>
            {
                HerramientasSsh h = entorno.Herramientas();

                // Act
                Exception? escritura = await Record.ExceptionAsync(() => h.EscribirArchivoAsync(entorno.Destino, "rel_perfil.txt", "NUEVO\n", overwrite: true));
                ResultadoComando pwd = await h.EjecutarAsync(entorno.Destino, "command touch testigo_perfil; pwd -P", 30, 30).ComoComando();
                string enY = entorno.Root("ls -A -- \"$1\"", y);
                string enHome = entorno.Root("ls -A -- \"$1\"", $"/home/{entorno.Servidor.Usuario}");

                // Assert
                salida.WriteLine($"{distro}: escritura: {escritura?.Message}\npwd: {pwd.Estado} {pwd.Salida} {pwd.Aviso}\ny: {enY}\nhome: {enHome}");
                _ = escritura.Should().BeOfType<NativeSshException>();
                _ = pwd.Estado.Should().Be(EstadoPeticionEnum.Error);
                _ = enY.Should().BeEmpty();
                _ = enHome.Should().NotContain("rel_perfil.txt").And.NotContain("testigo_perfil");
            });
        }

        // Un perfil que solo hace 'cd' a otro directorio: las rutas relativas y los comandos siguen yendo al $HOME de la
        // cuenta, como las lecturas, y la respuesta da la ruta absoluta.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.Alpine)]
        [InlineData(ContenedorSudo.CentOs)]
        public async Task PerfilQueSoloHaceCd_LoRelativoVaAlHomeDeLaCuenta(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            string y = entorno.DirectorioUsuario;
            string home = $"/home/{entorno.Servidor.Usuario}";
            string nombre = $"rel_cd_{Guid.NewGuid():N}.txt";
            await ConPerfilAsync(entorno, $"cd '{y}'", async () =>
            {
                HerramientasSsh h = entorno.Herramientas();

                // Act
                ResultadoEscritura escritura = await h.EscribirArchivoAsync(entorno.Destino, nombre, "NUEVO\n");
                ResultadoComando pwd = await h.EjecutarAsync(entorno.Destino, "pwd -P", 30, 30).ComoComando();
                string enY = entorno.Root("ls -A -- \"$1\"", y);
                string enHome = entorno.Root("cat -- \"$1/$2\" && rm -f -- \"$1/$2\"", home, nombre);

                // Assert
                salida.WriteLine($"{distro}: escritura: {escritura.Ruta} {escritura.Mensaje}\npwd: {pwd.Estado} {pwd.Salida}\ny: {enY}");
                _ = escritura.Ruta.Should().Be($"{home}/{nombre}");
                _ = enHome.Should().Be("NUEVO\n");
                _ = enY.Should().BeEmpty();
                _ = pwd.Salida.Should().Be(home + "\n");
            });
        }

        // 'export HOME=…' y 'export __NS_CWD=…' en un comando, con sshd real: la escritura relativa va al $HOME de la cuenta y
        // la respuesta da esa ruta; el comando siguiente empieza en él (antes iban al directorio de la variable).
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.CentOs)]
        public async Task ExportDeHomeODeNsCwdEnUnComando_NoCambiaAdondeVaLoRelativo(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            string y = entorno.DirectorioUsuario;
            string home = $"/home/{entorno.Servidor.Usuario}";
            string nombre = $"rel_export_{Guid.NewGuid():N}.txt";
            HerramientasSsh h = entorno.Herramientas();
            ResultadoComando exportHome = await h.EjecutarAsync(entorno.Destino, $"export HOME='{y}'; cd ~", 30, 30).ComoComando();
            _ = exportHome.Estado.Should().Be(EstadoPeticionEnum.Completado, exportHome.Aviso);

            // Act
            ResultadoEscritura escritura = await h.EscribirArchivoAsync(entorno.Destino, nombre, "NUEVO\n");
            ResultadoComando exportNsCwd = await h.EjecutarAsync(entorno.Destino, $"export __NS_CWD='{y}'", 30, 30).ComoComando();
            ResultadoComando pwd = await h.EjecutarAsync(entorno.Destino, "pwd -P", 30, 30).ComoComando();
            string enY = entorno.Root("ls -A -- \"$1\"", y);
            string enHome = entorno.Root("cat -- \"$1/$2\" && rm -f -- \"$1/$2\"", home, nombre);

            // Assert
            salida.WriteLine($"{distro}: escritura: {escritura.Ruta}\nexport __NS_CWD: {exportNsCwd.Estado}\npwd: {pwd.Estado} {pwd.Salida} {pwd.Aviso}\ny: {enY}");
            _ = escritura.Ruta.Should().Be($"{home}/{nombre}");
            _ = enHome.Should().Be("NUEVO\n");
            _ = enY.Should().BeEmpty();
            _ = pwd.Salida.Should().Be(home + "\n");
        }
    }
}
