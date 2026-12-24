using System.Linq;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // Un solo directorio de partida por conexión, el de la cuenta en passwd, para todo lo que no lleva ssh_set_cwd: la
    // lectura y la escritura relativas, '~', la bajada, ssh_set_cwd("") y el comando, con o sin shell abierto, tras
    // ssh_reset_shell y en solo lectura. ~/.bashrc lo lee bash también en los comandos sin terminal de sshd (los canales
    // exec), y el shell de login solo si su perfil lo carga (Debian, por ~/.profile; en CentOS sin ~/.bash_profile, no):
    // un perfil que exporta otro HOME o entra en otro directorio lo ven unos caminos y otros no. Cada operación tiene que
    // ir al mismo directorio, el de la cuenta, o fallar cerrada; ninguna al del perfil.
    public sealed partial class ContenedorSudoTests
    {
        // Lo que va a durar la prueba: .bashrc y .bash_profile de la cuenta de prueba sustituidos (null: sin él) y
        // restaurados al terminar, también si falla.
        private static async Task ConArchivosDePerfilAsync(Entorno entorno, string? bashrc, string? bashProfile, Func<Task> cuerpo)
        {
            string h = $"/home/{entorno.Servidor.Usuario}";
            _ = entorno.Root("for f in .bashrc .bash_profile; do if [ -e \"$1/$f\" ]; then mv -- \"$1/$f\" \"$1/$f.ns_homeunico\"; fi; done", h);
            try
            {
                if (bashrc is not null)
                    _ = entorno.Root("printf '%s\\n' \"$2\" > \"$1/.bashrc\" && chown \"$3:$3\" \"$1/.bashrc\"", h, bashrc, entorno.Servidor.Usuario);
                if (bashProfile is not null)
                    _ = entorno.Root("printf '%s\\n' \"$2\" > \"$1/.bash_profile\" && chown \"$3:$3\" \"$1/.bash_profile\"", h, bashProfile, entorno.Servidor.Usuario);
                await cuerpo();
            }
            finally
            {
                _ = entorno.Root("for f in .bashrc .bash_profile; do rm -f -- \"$1/$f\"; if [ -e \"$1/$f.ns_homeunico\" ]; then mv -- \"$1/$f.ns_homeunico\" \"$1/$f\"; fi; done", h);
            }
        }

        // 'perfil' en /etc/profile.d (lo lee el shell de login de todas las cuentas, no los canales exec) mientras dura
        // 'cuerpo'; se borra al terminar, también si falla.
        private static async Task ConPerfilDelSistemaAsync(Entorno entorno, string perfil, Func<Task> cuerpo)
        {
            const string Ruta = "/etc/profile.d/zz_ns_homeunico.sh";
            _ = entorno.Root("printf '%s\\n' \"$2\" > \"$1\" && chmod 0644 \"$1\"", Ruta, perfil);
            try
            {
                await cuerpo();
            }
            finally
            {
                _ = entorno.Root("rm -f -- \"$1\"", Ruta);
            }
        }

        private static HerramientasSsh HerramientasSoloLectura(Entorno entorno, string bandeja)
        {
            _ = DestinosSoloLectura.TryParsear("127.0.0.1", out DestinosSoloLectura soloLectura, out _);
            OpcionesNativeSsh opciones = entorno.Servidor.Opciones() with { SoloLectura = soloLectura, RutaBandeja = bandeja };
            return new HerramientasSsh(entorno.Servidor.Gestor(opciones), opciones);
        }

        private static string NuevaBandeja()
        {
            string bandeja = Path.Combine(Path.GetTempPath(), $"ns_homeunico_{Guid.NewGuid():N}");
            BandejaLocal.Crear(bandeja, Path.GetTempPath(), Environment.UserName).Asegurar();
            return bandeja;
        }

        // Adónde fue una operación: «DIR:<directorio>» (el del archivo tocado o leído, o el del comando) o «ERR:<mensaje>».
        // En el directorio de la cuenta 'n' contiene EN_HOME y en el del perfil EN_Y: lo leído dice de dónde vino.
        private static string DondeLeyo(string contenido, string home, string y) =>
            contenido.Contains("EN_HOME", StringComparison.Ordinal) ? $"DIR:{home}"
                : contenido.Contains("EN_Y", StringComparison.Ordinal) ? $"DIR:{y}"
                : $"ERR:leído otro contenido: {contenido}";

        private static async Task<string> MedirAsync(Func<Task<string>> paso)
        {
            try
            {
                return await paso();
            }
            catch (NativeSshException ex)
            {
                return $"ERR:{ex.Message}";
            }
        }

        // Las operaciones que dependen del directorio de partida, en un estado de la sesión ('estado'), apuntadas en 'medidas'.
        private static async Task ObservarAsync(List<(string Operacion, string Resultado)> medidas, string estado, HerramientasSsh h, string destino, string n, string home, string y, string bandeja, bool isEscribible)
        {
            medidas.Add(($"{estado}/leer relativa", await MedirAsync(async () => DondeLeyo(await h.LeerArchivoAsync(destino, n), home, y))));
            medidas.Add(($"{estado}/leer ~/", await MedirAsync(async () => DondeLeyo(await h.LeerArchivoAsync(destino, "~/" + n), home, y))));
            string local = $"{estado.Replace(' ', '_')}_{n}";
            medidas.Add(($"{estado}/bajar relativa", await MedirAsync(async () =>
            {
                ResultadoComando r = await h.BajarArchivoAsync(destino, n, local, overwrite: true, esperarSegundos: 60).ComoComando();
                return r.Estado == EstadoPeticionEnum.Completado ? DondeLeyo(await File.ReadAllTextAsync(Path.Combine(bandeja, "recv", local)), home, y) : $"ERR:{r.Estado} {r.Aviso}";
            })));
            medidas.Add(($"{estado}/ssh_info $HOME", await MedirAsync(async () =>
            {
                string info = await h.InformarHerramientaAsync(destino, refresh: true, detalle: true);
                string linea = info.Split('\n').FirstOrDefault(l => l.Contains("$HOME", StringComparison.Ordinal) && l.Contains("usuario", StringComparison.Ordinal)) ?? string.Empty;
                return linea.Contains($"$HOME «{home}»", StringComparison.Ordinal) ? $"DIR:{home}" : linea.Contains($"$HOME «{y}»", StringComparison.Ordinal) ? $"DIR:{y}" : $"ERR:{linea}";
            })));
            if (!isEscribible)
            {
                medidas.Add(($"{estado}/ssh_set_cwd vacío y leer relativa", await MedirAsync(async () =>
                {
                    _ = await h.FijarDirectorioAsync(destino, string.Empty);
                    return DondeLeyo(await h.LeerArchivoAsync(destino, n), home, y);
                })));
                return;
            }

            medidas.Add(($"{estado}/escribir relativa", await MedirAsync(async () => $"DIR:{Path.GetDirectoryName((await h.EscribirArchivoAsync(destino, $"{n}.{estado.Replace(' ', '_')}.rel", "W\n")).Ruta)}")));
            medidas.Add(($"{estado}/escribir ~/", await MedirAsync(async () => $"DIR:{Path.GetDirectoryName((await h.EscribirArchivoAsync(destino, $"~/{n}.{estado.Replace(' ', '_')}.til", "W\n")).Ruta)}")));
            medidas.Add(($"{estado}/ssh_set_cwd vacío y pwd", await MedirAsync(async () =>
            {
                _ = await h.FijarDirectorioAsync(destino, string.Empty);
                ResultadoComando c = await h.EjecutarAsync(destino, "pwd -P", 30, 30).ComoComando();
                return c.Estado == EstadoPeticionEnum.Completado ? $"DIR:{c.Salida.TrimEnd('\n')}" : $"ERR:{c.Estado} {c.Aviso}";
            })));
        }

        // Todo el recorrido: solo lectura (sin shell), escribible antes del shell, con el shell abierto y tras ssh_reset_shell.
        private async Task<List<(string Operacion, string Resultado)>> RecorrerAsync(Entorno entorno, string n, string home, string y)
        {
            List<(string, string)> medidas = [];
            string bandeja = NuevaBandeja();
            try
            {
                HerramientasSsh soloLectura = HerramientasSoloLectura(entorno, bandeja);
                await ObservarAsync(medidas, "solo lectura", soloLectura, entorno.Destino, n, home, y, bandeja, isEscribible: false);
                HerramientasSsh h = new(entorno.Gestor, entorno.Servidor.Opciones() with { RutaBandeja = bandeja });
                medidas.Add(("sin shell/leer relativa", await MedirAsync(async () => DondeLeyo(await h.LeerArchivoAsync(entorno.Destino, n), home, y))));
                medidas.Add(("sin shell/leer ~/", await MedirAsync(async () => DondeLeyo(await h.LeerArchivoAsync(entorno.Destino, "~/" + n), home, y))));
                // Abre el shell (el comando puede fallar sin directorio de partida: el shell queda abierto igual).
                ResultadoComando apertura = await h.EjecutarAsync(entorno.Destino, "true", 30, 30).ComoComando();
                salida.WriteLine($"  apertura del shell: {apertura.Estado} {apertura.Aviso}");
                await ObservarAsync(medidas, "con shell", h, entorno.Destino, n, home, y, bandeja, isEscribible: true);
                _ = h.ReiniciarShell(entorno.Destino);
                await ObservarAsync(medidas, "tras reset", h, entorno.Destino, n, home, y, bandeja, isEscribible: true);
            }
            finally
            {
                Directory.Delete(bandeja, recursive: true);
            }

            foreach ((string operacion, string resultado) in medidas)
                salida.WriteLine($"  {operacion}: {resultado}");
            return medidas;
        }

        private static void PrepararArchivos(Entorno entorno, string home, string y, string n) =>
            _ = entorno.Root("printf 'EN_HOME\\n' > \"$1/$3\"; printf 'EN_Y\\n' > \"$2/$3\"; chown \"$4:$4\" \"$1/$3\" \"$2/$3\"", home, y, n, entorno.Servidor.Usuario);

        private static void BorrarArchivos(Entorno entorno, string home, string y, string n) =>
            _ = entorno.Root("rm -f -- \"$1/$3\" \"$1/$3\".* \"$2/$3\" \"$2/$3\".*", home, y, n);

        // Un perfil que solo entra en otro directorio no cambia el directorio de partida: todo va al de la cuenta, también en
        // solo lectura y antes de abrir el shell (antes, las lecturas sin shell fallaban con una causa falsa).
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian, null)]
        [InlineData(ContenedorSudo.CentOs, null)]
        [InlineData(ContenedorSudo.CentOs, ". ~/.bashrc")]
        public async Task HomeUnico_BashrcQueSoloHaceCd_TodoVaAlDirectorioDeLaCuenta(string distro, string? bashProfile)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            string y = entorno.DirectorioUsuario;
            string home = $"/home/{entorno.Servidor.Usuario}";
            string n = $"hu_cd_{Guid.NewGuid():N}.txt";
            PrepararArchivos(entorno, home, y, n);
            List<(string Operacion, string Resultado)> medidas = [];
            await ConArchivosDePerfilAsync(entorno, $"cd '{y}'", bashProfile, async () =>
            {
                // Act
                salida.WriteLine($"{distro}, ~/.bashrc «cd Y», ~/.bash_profile «{bashProfile}»:");
                medidas = await RecorrerAsync(entorno, n, home, y);
            });
            string enY = entorno.Root("ls -A -- \"$1\"", y);
            BorrarArchivos(entorno, home, y, n);

            // Assert
            _ = medidas.Should().OnlyContain(m => m.Resultado == $"DIR:{home}", "con un perfil que solo hace 'cd', todo va al directorio de la cuenta");
            _ = enY.Should().Be($"{n}\n");
        }

        // Un perfil que exporta otro HOME (con o sin entrar en él), que leen los canales exec y, según el perfil del login, el
        // shell: nada relativo ni '~' va al directorio del perfil. Sin shell (también en solo lectura) no hay directorio de
        // partida y todo falla cerrado; como lo midió primero un canal exec sin directorio, la conexión se queda sin él y ni el
        // shell abierto ni ssh_reset_shell lo restauran, aunque su perfil no cambie HOME. Antes, con el shell abierto, lo
        // decidía lo que medía el shell: el orden de las medidas decidía.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian, "export HOME='{0}'; cd \"$HOME\"", null)]
        [InlineData(ContenedorSudo.Debian, "export HOME='{0}'", ":")]
        [InlineData(ContenedorSudo.CentOs, "export HOME='{0}'; cd \"$HOME\"", null)]
        [InlineData(ContenedorSudo.CentOs, "export HOME='{0}'", ":")]
        [InlineData(ContenedorSudo.CentOs, "export HOME='{0}'; cd \"$HOME\"", ". ~/.bashrc")]
        public async Task HomeUnico_BashrcQueExportaOtroHome_NadaVaAlDelPerfilYNingunShellLoRestaura(string distro, string bashrc, string? bashProfile)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            string y = entorno.DirectorioUsuario;
            string home = $"/home/{entorno.Servidor.Usuario}";
            string n = $"hu_exp_{Guid.NewGuid():N}.txt";
            PrepararArchivos(entorno, home, y, n);
            List<(string Operacion, string Resultado)> medidas = [];
            await ConArchivosDePerfilAsync(entorno, string.Format(System.Globalization.CultureInfo.InvariantCulture, bashrc, y), bashProfile, async () =>
            {
                // Act
                salida.WriteLine($"{distro}, ~/.bashrc «{bashrc}», ~/.bash_profile «{bashProfile}»:");
                medidas = await RecorrerAsync(entorno, n, home, y);
            });
            string enY = entorno.Root("ls -A -- \"$1\"", y);
            string enHome = entorno.Root("ls -A -- \"$1\" | grep -F -- \"$2\" || true", home, n);
            BorrarArchivos(entorno, home, y, n);

            // Assert
            _ = medidas.Should().OnlyContain(m => m.Resultado.StartsWith("ERR:", StringComparison.Ordinal) || m.Resultado == $"DIR:{home}", "nada relativo ni '~' va al directorio del perfil");
            _ = medidas.Where(m => m.Operacion.StartsWith("solo lectura", StringComparison.Ordinal) || m.Operacion.StartsWith("sin shell", StringComparison.Ordinal))
                .Should().OnlyContain(m => m.Resultado.StartsWith("ERR:", StringComparison.Ordinal), "sin shell, los canales exec no dan directorio de partida");
            _ = medidas.Where(m => m.Operacion.StartsWith("con shell", StringComparison.Ordinal) || m.Operacion.StartsWith("tras reset", StringComparison.Ordinal))
                .Should().OnlyContain(m => m.Resultado.StartsWith("ERR:", StringComparison.Ordinal), "la conexión se quedó sin directorio de partida y ningún shell lo restaura");
            _ = enY.Should().Be($"{n}\n");
            // En el de la cuenta no se escribe nada: la conexión no tiene directorio de partida.
            _ = enHome.Split('\n', StringSplitOptions.RemoveEmptyEntries).Should().OnlyContain(l => l == n);
        }

        // La cadena de un modelo que edita un archivo: lo lee con una ruta relativa y lo sobrescribe entero con la misma ruta.
        // Las dos tienen que ser el mismo archivo (o fallar las dos): antes la lectura daba el del perfil y la escritura pisaba
        // el de la cuenta con ese contenido.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.CentOs, null)]
        [InlineData(ContenedorSudo.Debian, null)]
        [InlineData(ContenedorSudo.CentOs, ":")]
        public async Task HomeUnico_LeerYSobrescribirLaMismaRelativa_EsElMismoArchivo(string distro, string? bashProfile)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            string y = entorno.DirectorioUsuario;
            string home = $"/home/{entorno.Servidor.Usuario}";
            string n = $"hu_p2b_{Guid.NewGuid():N}.conf";
            _ = entorno.Root("printf 'clave=HOME\\n' > \"$1/$3\"; printf 'clave=Y\\n' > \"$2/$3\"; chown \"$4:$4\" \"$1/$3\" \"$2/$3\"", home, y, n, entorno.Servidor.Usuario);
            string leido = string.Empty;
            string escrito = string.Empty;
            await ConArchivosDePerfilAsync(entorno, $"export HOME='{y}'; cd \"$HOME\"", bashProfile, async () =>
            {
                HerramientasSsh h = entorno.Herramientas();

                // Act
                leido = await MedirAsync(() => h.LeerArchivoAsync(entorno.Destino, n));
                escrito = await MedirAsync(async () => (await h.EscribirArchivoAsync(entorno.Destino, n, "clave=EDITADA\n", overwrite: true)).Ruta);
            });
            string enHome = entorno.Root("cat -- \"$1/$2\"", home, n);
            string enY = entorno.Root("cat -- \"$1/$2\"", y, n);
            _ = entorno.Root("rm -f -- \"$1/$3\" \"$2/$3\"", home, y, n);

            // Assert
            salida.WriteLine($"{distro} (~/.bash_profile «{bashProfile}»): lectura: {leido}\nescritura: {escrito}\nhome: {enHome}y: {enY}");
            _ = enY.Should().Be("clave=Y\n", "el archivo del directorio del perfil no se toca");
            if (escrito.StartsWith("ERR:", StringComparison.Ordinal))
            {
                _ = enHome.Should().Be("clave=HOME\n");
                _ = leido.Should().StartWith("ERR:", "si la escritura relativa no tiene directorio, la lectura relativa tampoco");
            }
            else
            {
                _ = escrito.Should().Be($"{home}/{n}");
                _ = leido.Should().Contain("clave=HOME", "lo leído es el archivo que se sobrescribe");
            }
        }

        // La cuenta está en passwd pero su directorio no existe (sshd abre la sesión en '/') y el perfil del login (el de todo
        // el sistema: el ~/.bash_profile de un directorio que no existe no se lee) exporta otro HOME y entra en él: no hay
        // directorio de partida, ni el del perfil ni '/'.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.CentOs)]
        public async Task HomeUnico_DirectorioDePasswdInexistenteYPerfilQueExportaOtroHome_NoHayDirectorioDePartida(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            string y = entorno.DirectorioUsuario;
            string n = $"hu_nohome_{Guid.NewGuid():N}.txt";
            _ = entorno.Root("printf 'EN_Y\\n' > \"$1/$2\" && chown \"$3:$3\" \"$1/$2\"", y, n, entorno.Servidor.Usuario);
            Exception? escritura = null;
            Exception? lectura = null;
            ResultadoComando? pwd = null;
            await ConHomeEnPasswdAsync(entorno, "/home/ns_no_existe", () => ConPerfilDelSistemaAsync(entorno, $"export HOME='{y}'; cd \"$HOME\"", async () =>
            {
                HerramientasSsh h = entorno.Herramientas();

                // Act
                escritura = await Record.ExceptionAsync(() => h.EscribirArchivoAsync(entorno.Destino, n + ".rel", "NUEVO\n"));
                pwd = await h.EjecutarAsync(entorno.Destino, "command touch testigo_hu_nohome; pwd -P", 30, 30).ComoComando();
                lectura = await Record.ExceptionAsync(() => h.LeerArchivoAsync(entorno.Destino, n));
            }));
            string enY = entorno.Root("ls -A -- \"$1\"", y);

            // Assert
            salida.WriteLine($"{distro}: escritura: {escritura?.Message}\npwd: {pwd?.Estado} {pwd?.Salida} {pwd?.Aviso}\nlectura: {lectura?.Message}\ny: {enY}");
            _ = escritura.Should().BeOfType<NativeSshException>();
            _ = lectura.Should().BeOfType<NativeSshException>();
            _ = pwd!.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = enY.Should().Be($"{n}\n");
            _ = entorno.Root("ls -A /").Should().NotContain("testigo_hu_nohome");
        }
    }
}
