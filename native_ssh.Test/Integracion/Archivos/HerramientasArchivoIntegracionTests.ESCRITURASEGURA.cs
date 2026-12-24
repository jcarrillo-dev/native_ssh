using System.Linq;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Archivos
{
    // Garantías de seguridad de datos de las escrituras: tipo del destino, atributos que se conservan, escritura en el sitio
    // con copia de seguridad y comprobación de que el archivo no cambió entre la lectura y la escritura.
    public sealed partial class HerramientasArchivoIntegracionTests
    {
        public static TheoryData<string, string, bool> DestinosNoRegulares
        {
            get
            {
                TheoryData<string, string, bool> datos = [];
                foreach (string destino in new[] { "fifo", "enlace_fifo", "enlace_dev_null" })
                    foreach (string operacion in new[] { "sobrescribir", "reemplazar", "anexar" })
                        foreach (bool isSudo in new[] { false, true })
                            datos.Add(destino, operacion, isSudo);
                return datos;
            }
        }

        // Una FIFO, un socket o un dispositivo no se sustituyen por un archivo regular ni se abren para escribir o leer: una
        // FIFO sin lector bloquearía hasta el timeout y /dev/null se "escribiría" sin guardar nada. Error sin tocar nada.
        [Theory]
        [MemberData(nameof(DestinosNoRegulares))]
        public async Task Escrituras_DestinoQueNoEsUnArchivoRegular_FallanSinTocarlo(string destino, string operacion, bool isSudo)
        {
            // Arrange
            string carpeta = Ruta("datos");
            _ = Directory.CreateDirectory(carpeta);
            string fifo = Path.Combine(carpeta, "fifo");
            _ = Bash($"mkfifo '{fifo}'");
            string ruta = Path.Combine(carpeta, destino);
            bool isEnlaceFifo = destino == "enlace_fifo";
            if (isEnlaceFifo)
                _ = File.CreateSymbolicLink(ruta, "fifo");
            else if (destino == "enlace_dev_null")
                _ = File.CreateSymbolicLink(ruta, "/dev/null");
            string[] entradas = Directory.GetFileSystemEntries(carpeta);
            HerramientasSsh herramientas = Herramientas(timeout: TimeSpan.FromSeconds(10));
            if (isSudo)
                await SimularSudoAsync(herramientas);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => operacion switch
                {
                    "sobrescribir" => herramientas.EscribirArchivoAsync(Destino, ruta, "x\n", overwrite: true, sudo: isSudo),
                    "reemplazar" => herramientas.ReemplazarContenidoArchivoAsync(Destino, ruta, "x", "y", sudo: isSudo),
                    _ => herramientas.EscribirArchivoAsync(Destino, ruta, "x\n", append: true, sudo: isSudo)
                })
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("no es un archivo regular").And.Contain("No se ha modificado");
            _ = Bash($"[ -p '{fifo}' ] && echo fifo").Should().Be("fifo");
            _ = Directory.GetFileSystemEntries(carpeta).Should().BeEquivalentTo(entradas);
            if (destino != "fifo")
                _ = new FileInfo(ruta).LinkTarget.Should().Be(isEnlaceFifo ? "fifo" : "/dev/null");
        }

        // PATH del shell remoto con todo /usr/bin salvo las herramientas indicadas.
        [SupportedOSPlatform("linux")]
        private async Task QuitarDelPathAsync(HerramientasSsh herramientas, params string[] excluidas)
        {
            string granja = GranjaBinarios.Crear(Ruta("granja"), excluidas);
            await FijarPathAsync(herramientas, $"export PATH='{granja}'; hash -r");
        }

        // Los atributos extendidos (y las ACL) se copian al temporal con cp de GNU coreutils y se renombra encima: la
        // escritura es atómica aunque no haya getfattr ni getfacl para detectarlos. La fecha de modificación es la de la
        // escritura, no la del original.
        [Theory]
        [InlineData("getfattr", false, false)]
        [InlineData("getfattr", true, false)]
        [InlineData("getfattr getfacl", false, false)]
        [InlineData("getfattr getfacl", true, false)]
        [InlineData("getfattr", false, true)]
        [InlineData("getfattr getfacl", true, true)]
        [SupportedOSPlatform("linux")]
        public async Task Sobrescribir_ConAtributosExtendidosSinGetfattrEnElPath_LosConservaYEsAtomica(string excluidas, bool isReplace, bool hasAcl)
        {
            // Arrange
            string carpeta = Ruta("datos");
            _ = Directory.CreateDirectory(carpeta);
            string archivo = Path.Combine(carpeta, "con_atributos.txt");
            await File.WriteAllTextAsync(archivo, "antes\n");
            _ = Bash($"chmod 640 '{archivo}' && setfattr -n user.marca -v valor '{archivo}' && touch -d '2001-01-01' '{archivo}'");
            if (hasAcl)
                _ = Bash($"setfacl -m u:nobody:r '{archivo}'");
            string atributos = AclYAtributos(archivo);
            HerramientasSsh herramientas = Herramientas();
            await QuitarDelPathAsync(herramientas, excluidas.Split(' '));
            DateTime antesDeEscribir = DateTime.UtcNow.AddSeconds(-2);

            // Act
            ResultadoEscritura resultado = isReplace
                ? await herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "antes", "despues")
                : await herramientas.EscribirArchivoAsync(Destino, archivo, "despues\n", overwrite: true);

            // Assert
            _ = atributos.Should().Contain("user.marca=\"valor\"");
            _ = hasAcl ? atributos.Should().Contain("user:nobody:r--") : atributos.Should().NotContain("nobody");
            _ = resultado.IsAtomica.Should().BeTrue();
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("despues\n");
            _ = AclYAtributos(archivo).Should().Be(atributos);
            _ = Stat(archivo).Should().StartWith("640 ");
            _ = File.GetLastWriteTimeUtc(archivo).Should().BeAfter(antesDeEscribir);
            _ = Directory.GetFileSystemEntries(carpeta).Should().ContainSingle();
        }

        // Sin cp de GNU coreutils (sin --attributes-only, como el de busybox) no se pueden copiar ni comprobar los
        // atributos: se escribe en el sitio, que los conserva todos.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Sobrescribir_SinCpDeGnuCoreutils_EscribeEnElSitioConservandoLosAtributos(bool isReplace)
        {
            // Arrange
            string archivo = Ruta("con_atributos.txt");
            await File.WriteAllTextAsync(archivo, "antes\n");
            _ = Bash($"setfattr -n user.marca -v valor '{archivo}'");
            string atributos = AclYAtributos(archivo);
            string stat = Stat(archivo);
            HerramientasSsh herramientas = Herramientas();
            await SustituirComandoAsync(herramientas, "cp", "case \" $* \" in *' --attributes-only '*) echo \"cp: unrecognized option '--attributes-only'\" >&2; exit 1 ;; esac\nexec /usr/bin/cp \"$@\"");

            // Act
            ResultadoEscritura resultado = isReplace
                ? await herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "antes", "despues")
                : await herramientas.EscribirArchivoAsync(Destino, archivo, "despues\n", overwrite: true);

            // Assert
            _ = resultado.IsAtomica.Should().BeFalse();
            _ = resultado.Mensaje.Should().Contain("no atómica");
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("despues\n");
            _ = AclYAtributos(archivo).Should().Be(atributos);
            _ = Stat(archivo).Should().Be(stat);
        }

        // stat -c %a no rellena con ceros (060 sale como '60'; 004, como '4'; 000, como '0'): esos modos también se copian. Y el
        // temporal hereda la ACL sin permisos para su dueño: hasta colocarlo se le dan, o no se podría llenar ni comprobar.
        [Theory]
        [InlineData("d:u::---,d:g::rw-,d:o::---", "60", false)]
        [InlineData("d:u::---,d:g::rw-,d:o::---", "60", true)]
        [InlineData("d:u::---,d:g::---,d:o::r--", "4", false)]
        [InlineData("d:u::---,d:g::---,d:o::---", "0", false)]
        [InlineData("d:u::rw-,d:g::---,d:o::---", "600", false)]
        public async Task Crear_ConAclPorDefectoYModoDeMenosDeTresCifras_QuedaComoConRedireccion(string acl, string modoEsperado, bool isSobrescribir)
        {
            // Arrange
            string carpeta = Ruta("acl_modo_corto");
            _ = Directory.CreateDirectory(carpeta);
            _ = Bash($"setfacl -m '{acl}' '{carpeta}'");
            string archivo = Path.Combine(carpeta, "nuevo.txt");
            string referencia = Path.Combine(carpeta, "referencia.txt");
            HerramientasSsh herramientas = Herramientas();
            ResultadoComando creado = await herramientas.EjecutarAsync(Destino, $"umask 022; : > '{referencia}'", esperarSegundos: 10).ComoComando();
            _ = creado.CodigoSalida.Should().Be(0);

            // Act
            _ = await herramientas.EscribirArchivoAsync(Destino, archivo, "x\n", overwrite: isSobrescribir);

            // Assert
            _ = Bash($"stat -c %a -- '{referencia}'").Should().Be(modoEsperado);
            _ = Bash($"stat -c %a -- '{archivo}'").Should().Be(modoEsperado);
            _ = Directory.GetFileSystemEntries(carpeta).Should().HaveCount(2);
        }

        // Un archivo con enlaces duros se sobrescribe en el sitio con una copia de seguridad, que nace con la ACL heredada: sin
        // permisos para su dueño, la copia no se podía llenar y la escritura fallaba con la línea cruda de bash.
        [Fact]
        public async Task Sobrescribir_EnElSitioConAclSinPermisosParaElDueno_HaceLaCopiaYEscribe()
        {
            // Arrange
            string carpeta = Ruta("acl_copia_en_sitio");
            _ = Directory.CreateDirectory(carpeta);
            string archivo = Path.Combine(carpeta, "orig.txt");
            await File.WriteAllTextAsync(archivo, "viejo\n");
            _ = Bash($"ln '{archivo}' '{carpeta}/otro'; setfacl -m 'd:u::---,d:g::rw-,d:o::---' '{carpeta}'");
            HerramientasSsh herramientas = Herramientas();

            // Act
            ResultadoEscritura escrito = await herramientas.EscribirArchivoAsync(Destino, archivo, "nuevo\n", overwrite: true);

            // Assert
            _ = escrito.IsAtomica.Should().BeFalse("tiene enlaces duros");
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("nuevo\n");
            _ = (await File.ReadAllTextAsync(Path.Combine(carpeta, "otro"))).Should().Be("nuevo\n");
            _ = Directory.GetFileSystemEntries(carpeta).Should().HaveCount(2, "ni la copia ni el temporal quedan");
        }

        // Sin enlaces duros en el sistema de archivos (aquí, un ln que falla) el archivo nuevo se crea con cat. El temporal ya
        // tiene su modo final, que puede no dejar leerlo a su dueño: el destino debe quedar con el contenido, no vacío.
        [Theory]
        [InlineData("d:u::---,d:g::rw-,d:o::---", "60")]
        [InlineData("d:u::rw-,d:g::---,d:o::---", "600")]
        [System.Runtime.Versioning.SupportedOSPlatform("linux")]
        public async Task Crear_SinEnlacesDurosYConModoSinLecturaParaElDueno_NoDejaElDestinoVacio(string acl, string modoEsperado)
        {
            // Arrange
            string bin = Ruta("ln_que_falla");
            _ = Directory.CreateDirectory(bin);
            string ln = Path.Combine(bin, "ln");
            await File.WriteAllTextAsync(ln, "#!/bin/sh\nexit 1\n");
            ArchivoEjecutable.Reinstalar(ln, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string carpeta = Ruta("sin_enlaces_duros");
            _ = Directory.CreateDirectory(carpeta);
            _ = Bash($"setfacl -m '{acl}' '{carpeta}'");
            string archivo = Path.Combine(carpeta, "nuevo.txt");
            HerramientasSsh herramientas = Herramientas();
            await FijarPathAsync(herramientas, $"export PATH='{bin}':\"$PATH\"");

            // Act
            ResultadoEscritura escrito = await herramientas.EscribirArchivoAsync(Destino, archivo, "contenido\n");

            // Assert
            _ = escrito.Bytes.Should().Be(10);
            _ = Bash($"stat -c %a -- '{archivo}'").Should().Be(modoEsperado);
            _ = Bash($"chmod u+r '{archivo}'; cat -- '{archivo}'").Should().Be("contenido");
            _ = Directory.GetFileSystemEntries(carpeta).Should().ContainSingle("el temporal no queda");
        }

        // Una señal entre crear el archivo modelo y borrarlo (aquí, mientras se mide su modo): la limpieza de salida lo recoge.
        [Fact]
        [System.Runtime.Versioning.SupportedOSPlatform("linux")]
        public async Task Crear_InterrumpidaMidiendoElModo_NoDejaElArchivoModelo()
        {
            // Arrange
            string bin = Ruta("stat_que_interrumpe");
            _ = Directory.CreateDirectory(bin);
            string stat = Path.Combine(bin, "stat");
            // El TERM va al script (el padre de la subshell que lanza 'stat'), solo si sigue siendo su ancestro, es un bash y
            // desciende del maestro del sshd propio: con el script ya muerto, el padre de la subshell sería el subreaper.
            string rechazo = Path.Combine(bin, "senal_rechazada");
            await File.WriteAllTextAsync(stat, $"#!/bin/bash\ncase \"$*\" in *.ns_modo.*) {SenalesComprobadas.OrdenAlAncestro("TERM", _sshd.MaestroAnotado(), 2, "bash", rechazo)} ;; esac\nexec '{Bash("command -v stat")}' \"$@\"\n");
            ArchivoEjecutable.Reinstalar(stat, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string carpeta = Ruta("modelo_interrumpido");
            _ = Directory.CreateDirectory(carpeta);
            HerramientasSsh herramientas = Herramientas();
            await FijarPathAsync(herramientas, $"export PATH='{bin}':\"$PATH\"");

            // Act
            Func<Task> escribir = () => herramientas.EscribirArchivoAsync(Destino, Path.Combine(carpeta, "nuevo.txt"), "x\n", overwrite: true);

            // Assert
            _ = await escribir.Should().ThrowAsync<NativeSshException>();
            _ = File.Exists(rechazo).Should().BeFalse(File.Exists(rechazo) ? File.ReadAllText(rechazo) : string.Empty);
            _ = Directory.GetFileSystemEntries(carpeta).Should().BeEmpty("ni el destino, ni el temporal, ni el modelo");
        }

        // Un archivo nuevo en un directorio con ACL por defecto queda como con '>': el núcleo ignora la umask y hereda la máscara
        // de la ACL; un chmod con el modo calculado desde la umask se la recortaba (mask::r-- en lugar de mask::rw-).
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Crear_EnDirectorioConAclPorDefecto_QuedaComoConRedireccion(bool isSobrescribir)
        {
            // Arrange
            string carpeta = Ruta("acl_defecto_nuevo");
            _ = Directory.CreateDirectory(carpeta);
            _ = Bash($"setfacl -d -m u:nobody:rwx '{carpeta}'");
            string archivo = Path.Combine(carpeta, "nuevo.txt");
            string referencia = Path.Combine(carpeta, "referencia.txt");
            HerramientasSsh herramientas = Herramientas();
            ResultadoComando creado = await herramientas.EjecutarAsync(Destino, $"umask 027; : > '{referencia}'", esperarSegundos: 10).ComoComando();
            _ = creado.CodigoSalida.Should().Be(0);

            // Act
            _ = await herramientas.EscribirArchivoAsync(Destino, archivo, "x\n", overwrite: isSobrescribir);

            // Assert
            _ = Bash($"getfacl -cp -- '{archivo}'").Should().Be(Bash($"getfacl -cp -- '{referencia}'")).And.Contain("mask::rw-");
            _ = Bash($"stat -c %a -- '{archivo}'").Should().Be(Bash($"stat -c %a -- '{referencia}'"));
            _ = Directory.GetFileSystemEntries(carpeta).Should().HaveCount(2);
        }

        // Sin ACL manda la umask.
        [Theory]
        [InlineData("0027", "640")]
        [InlineData("0077", "600")]
        public async Task Crear_SinAcl_RespetaLaUmask(string umask, string modo)
        {
            // Arrange
            string archivo = Ruta($"umask_{umask}.txt");
            HerramientasSsh herramientas = Herramientas();
            ResultadoComando fijada = await herramientas.EjecutarAsync(Destino, $"umask {umask}", esperarSegundos: 10).ComoComando();
            _ = fijada.CodigoSalida.Should().Be(0);

            // Act
            _ = await herramientas.EscribirArchivoAsync(Destino, archivo, "x\n");

            // Assert
            _ = Bash($"stat -c %a -- '{archivo}'").Trim().Should().Be(modo);
        }

        // El sondeo 'mv -T --help' daba 1 en busybox 1.37, que sí tiene -T, y se tomaba el camino con ventana. Un mv y un ln
        // como los de busybox: rechazan --help y admiten -T.
        [Fact]
        public async Task Colocacion_MvYLnConMenosTQueRechazanHelp_UsanMenosT()
        {
            // Arrange
            string registro = Ruta("registro_t");
            string existente = Ruta("existente.txt");
            string nuevo = Ruta("nuevo_t.txt");
            await File.WriteAllTextAsync(existente, "antes\n");
            HerramientasSsh herramientas = Herramientas();
            await SustituirComandoAsync(herramientas, "mv", $"case \" $* \" in *' --help '*) exit 1 ;; esac\nprintf 'mv %s\\n' \"$1 $2\" >> '{registro}'\nexec /usr/bin/mv \"$@\"");
            await SustituirComandoAsync(herramientas, "ln", $"case \" $* \" in *' --help '*) exit 1 ;; esac\nprintf 'ln %s\\n' \"$1\" >> '{registro}'\nexec /usr/bin/ln \"$@\"");

            // Act
            _ = await herramientas.EscribirArchivoAsync(Destino, existente, "despues\n", overwrite: true);
            _ = await herramientas.EscribirArchivoAsync(Destino, nuevo, "nuevo\n");

            // Assert
            _ = (await File.ReadAllTextAsync(registro)).Should().Be("mv -f -T\nln -T\n");
            _ = (await File.ReadAllTextAsync(existente)).Should().Be("despues\n");
            _ = (await File.ReadAllTextAsync(nuevo)).Should().Be("nuevo\n");
        }

        // Un mv y un ln sin -T siguen colocando el archivo (con la comprobación previa del destino), sin dejar temporales.
        [Fact]
        public async Task Colocacion_MvYLnSinMenosT_ColocanElArchivoSinEnsuciarLaSalida()
        {
            // Arrange
            string carpeta = Ruta("sin_t");
            _ = Directory.CreateDirectory(carpeta);
            string existente = Path.Combine(carpeta, "existente.txt");
            string nuevo = Path.Combine(carpeta, "nuevo.txt");
            await File.WriteAllTextAsync(existente, "antes\n");
            HerramientasSsh herramientas = Herramientas();
            await SustituirComandoAsync(herramientas, "mv", "case \" $* \" in *' -T '*) echo 'mv: invalid option -- T' >&2; exit 1 ;; esac\nexec /usr/bin/mv \"$@\"");
            await SustituirComandoAsync(herramientas, "ln", "case \" $* \" in *' -T '*) echo 'ln: invalid option -- T' >&2; exit 1 ;; esac\nexec /usr/bin/ln \"$@\"");

            // Act
            ResultadoEscritura sobrescrita = await herramientas.EscribirArchivoAsync(Destino, existente, "despues\n", overwrite: true);
            ResultadoEscritura creada = await herramientas.EscribirArchivoAsync(Destino, nuevo, "nuevo\n");

            // Assert
            _ = sobrescrita.Mensaje.Should().NotContain("invalid option");
            _ = creada.Mensaje.Should().NotContain("invalid option");
            _ = (await File.ReadAllTextAsync(existente)).Should().Be("despues\n");
            _ = (await File.ReadAllTextAsync(nuevo)).Should().Be("nuevo\n");
            _ = Directory.GetFileSystemEntries(carpeta).Should().HaveCount(2);
        }

        // El fragmento de un anexado va a un temporal del /tmp de la sesión (el TMPDIR del shell no llega al script: el
        // lanzador le da un entorno vacío) y no queda allí al terminar.
        [Fact]
        public async Task Anexar_ElFragmentoVaAlTmpDeLaSesionYNoQueda()
        {
            // Arrange
            string carpeta = Ruta("anexo");
            _ = Directory.CreateDirectory(carpeta);
            string archivo = Path.Combine(carpeta, "f.txt");
            await File.WriteAllTextAsync(archivo, "uno\n");
            HerramientasSsh herramientas = Herramientas();
            await RegistrarTemporalesAsync(herramientas);

            // Act
            _ = await herramientas.EscribirArchivoAsync(Destino, archivo, "dos\n", append: true);

            // Assert
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("uno\ndos\n");
            _ = Directory.GetFileSystemEntries(carpeta).Should().ContainSingle();
            ComprobarSinRestosFuera(".ns_anexo.");
        }

        // Sin poder crear el fragmento en /tmp (lleno, de solo lectura), el anexado usa el directorio del archivo, como la
        // sobrescritura al revés, y no deja nada. Antes la prueba exportaba un TMPDIR inservible en el shell, que no llega
        // al script: el fragmento iba a /tmp y la vuelta al directorio del archivo no se recorría.
        [Fact]
        public async Task Anexar_SinPoderCrearElFragmentoEnTmp_UsaElDirectorioDelArchivo()
        {
            // Arrange
            string carpeta = Ruta("anexo_sin_tmp");
            _ = Directory.CreateDirectory(carpeta);
            string archivo = Path.Combine(carpeta, "f.txt");
            await File.WriteAllTextAsync(archivo, "uno\n");
            HerramientasSsh herramientas = Herramientas();
            await RegistrarTemporalesAsync(herramientas, "case \"$*\" in '-- /tmp/.ns_anexo.'*) exit 1 ;; esac");

            // Act
            _ = await herramientas.EscribirArchivoAsync(Destino, archivo, "dos\n", append: true);

            // Assert
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("uno\ndos\n");
            _ = Directory.GetFileSystemEntries(carpeta).Should().ContainSingle();
            _ = TemporalesRegistrados().Should().Contain(t => t.StartsWith(Path.Combine(carpeta, ".ns_anexo."), StringComparison.Ordinal), "el fragmento se creó junto al archivo");
            ComprobarSinRestosFuera();
        }

        // Un directorio sin permiso de escritura no admite el temporal ni el renombrado, pero el archivo sí se puede
        // escribir: se sobrescribe en el sitio en lugar de fallar, con el temporal y la copia de seguridad en el /tmp de la
        // sesión (el TMPDIR del shell no llega al script: el lanzador le da un entorno vacío), y ninguno de los dos queda
        // allí al terminar. Un archivo nuevo no se puede crear ahí.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Sobrescribir_DirectorioSinPermisoDeEscrituraConArchivoEscribible_EscribeEnElSitio(bool isReplace)
        {
            // Arrange
            string carpeta = Ruta("solo_lectura");
            _ = Directory.CreateDirectory(carpeta);
            string archivo = Path.Combine(carpeta, "f.txt");
            await File.WriteAllTextAsync(archivo, "antes\n");
            string stat = Stat(archivo);
            _ = Bash($"chmod 555 '{carpeta}'");
            HerramientasSsh herramientas = Herramientas();
            await RegistrarTemporalesAsync(herramientas);

            // Act
            ResultadoEscritura resultado = isReplace
                ? await herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "antes", "despues")
                : await herramientas.EscribirArchivoAsync(Destino, archivo, "despues\n", overwrite: true);
            NativeSshException errorNuevo = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync(Destino, Path.Combine(carpeta, "nuevo.txt"), "x\n", overwrite: true))
                .Should().ThrowAsync<NativeSshException>()).Which;
            _ = Bash($"chmod 755 '{carpeta}'");

            // Assert
            _ = resultado.IsAtomica.Should().BeFalse();
            _ = resultado.Mensaje.Should().Contain("no atómica");
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("despues\n");
            _ = Stat(archivo).Should().Be(stat);
            _ = errorNuevo.Message.Should().Contain("no se pudo crear el archivo temporal");
            _ = Directory.GetFileSystemEntries(carpeta).Should().ContainSingle();
            ComprobarSinRestosFuera(".ns_escritura.", ".ns_original.");
        }

        // Archivo con ACL propia en un directorio con ACL por defecto: el temporal hereda la del directorio, pero cp le pone la
        // del original y la comprobación ve que coinciden: atómica, con la ACL y el modo del original.
        [Fact]
        public async Task Sobrescribir_ArchivoConAclEnDirectorioConAclPorDefecto_ConservaSuAclYEsAtomica()
        {
            // Arrange
            string carpeta = Ruta("con_acl_defecto");
            _ = Directory.CreateDirectory(carpeta);
            string archivo = Path.Combine(carpeta, "f.txt");
            await File.WriteAllTextAsync(archivo, "antes\n");
            _ = Bash($"chmod 640 '{archivo}' && setfacl -m u:nobody:r '{archivo}' && setfacl -d -m u:nobody:rwx '{carpeta}'");
            string atributos = AclYAtributos(archivo);
            string stat = Stat(archivo);
            HerramientasSsh herramientas = Herramientas();

            // Act
            ResultadoEscritura resultado = await herramientas.EscribirArchivoAsync(Destino, archivo, "despues\n", overwrite: true);

            // Assert
            _ = atributos.Should().Contain("user:nobody:r--").And.NotContain("rwx");
            _ = resultado.IsAtomica.Should().BeTrue();
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("despues\n");
            _ = AclYAtributos(archivo).Should().Be(atributos);
            _ = Stat(archivo).Split(' ')[..2].Should().Equal(stat.Split(' ')[..2]);
            _ = Directory.GetFileSystemEntries(carpeta).Should().ContainSingle();
        }

        // Interrumpida antes de colocar el temporal (un 'cp' lento; Ctrl+C al vencer el timeout o al cancelar el token):
        // el original no se toca y la trampa de salida borra el temporal.
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public async Task Sobrescribir_InterrumpidaAntesDeColocarElTemporal_NoTocaElArchivoNiDejaTemporales(bool isSudo, bool isPorToken)
        {
            // Arrange
            string carpeta = Ruta("datos");
            _ = Directory.CreateDirectory(carpeta);
            string archivo = Path.Combine(carpeta, "f.txt");
            await File.WriteAllTextAsync(archivo, "antes\n");
            string stat = Stat(archivo);
            HerramientasSsh herramientas = Herramientas(timeout: isPorToken ? null : TimeSpan.FromSeconds(2));
            string marca = Ruta("marca");
            await SustituirComandoAsync(herramientas, "cp", $"case \" $* \" in *' --attributes-only '*) : > '{marca}'; sleep 30 ;; esac\nexec /usr/bin/cp \"$@\"");
            if (isSudo)
                await SimularSudoAsync(herramientas);
            using CancellationTokenSource cancelacion = new(isPorToken ? TimeSpan.FromSeconds(2) : Timeout.InfiniteTimeSpan);

            // Act
            Exception? error = await Record.ExceptionAsync(() => herramientas.EscribirArchivoAsync(Destino, archivo, "despues\n", overwrite: true, sudo: isSudo, cancellationToken: cancelacion.Token));

            // Assert
            _ = error.Should().BeAssignableTo(isPorToken ? typeof(OperationCanceledException) : typeof(NativeSshException));
            _ = error!.Message.Should().Contain($"No se llegó a modificar '{archivo}'").And.MatchRegex("petición [0-9a-f]{32}").And.NotContain("pueden quedar");
            _ = File.Exists(marca).Should().BeTrue("el temporal ya existía cuando se interrumpió");
            await EsperasPrueba.EsperarHastaAsync(() => Directory.GetFileSystemEntries(carpeta).Length == 1, TimeSpan.FromSeconds(10));
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("antes\n");
            _ = Stat(archivo).Should().Be(stat);
        }

        // Archivo con un enlace duro (se sobrescribe en el sitio) en su propia carpeta, con los temporales de los scripts
        // anotados (RegistrarTemporalesAsync; antesDeMktemp: su 'antes').
        private async Task<(string Carpeta, string Archivo)> PrepararEscrituraEnElSitioAsync(HerramientasSsh herramientas, string antesDeMktemp = ":")
        {
            string carpeta = Ruta("datos");
            _ = Directory.CreateDirectory(carpeta);
            string archivo = Path.Combine(carpeta, "f.txt");
            await File.WriteAllTextAsync(archivo, "original completo\n");
            _ = Bash($"ln '{archivo}' '{Path.Combine(carpeta, "f2.txt")}'");
            await RegistrarTemporalesAsync(herramientas, antesDeMktemp);
            return (carpeta, archivo);
        }

        // 'cat' falso para la escritura en el sitio: al copiar el contenido nuevo (el temporal, '*.tmp.*') o la copia de
        // seguridad ('*.orig.*') sobre el destino escribe solo 3 bytes y después ejecuta la acción indicada (null = el cat
        // real). Cualquier otra copia, como la que hace la copia de seguridad, usa el cat real.
        private static string CatFalso(string? accionEscritura, string? accionRestauracion = null) =>
            $"case \"$2\" in\n" +
            (accionEscritura is null ? string.Empty : $"  *.tmp.*) head -c 3 -- \"$2\"; {accionEscritura} ;;\n") +
            (accionRestauracion is null ? string.Empty : $"  *.orig.*) head -c 3 -- \"$2\"; {accionRestauracion} ;;\n") +
            "esac\nexec /usr/bin/cat \"$@\"";

        // Acción del 'cat' falso que se queda esperando hasta 'segundos' (un 'read' de bash sobre una FIFO sin escritor, en
        // el propio proceso del falso, que así se puede localizar por su pid anotado) y después falla: solo termina antes si una
        // señal lo mata (no si la hereda ignorada, como en la trampa de salida), y nunca da por buena una copia a medias.
        private string EsperaInterrumpible(int segundos = 20)
        {
            string fifo = Ruta("espera");
            if (!File.Exists(fifo))
                _ = Bash($"mkfifo '{fifo}'");
            return $"read -t {segundos} -r _ <> '{fifo}'; exit 1";
        }

        // Comandos falsos vivos cuya línea de órdenes contiene 'texto' (el primero, el que arrancó antes).
        private string[] ProcesosFalsos(string texto) => _falsos.Vivos(o => o.Contains(texto, StringComparison.Ordinal));

        private bool HasProcesos(string texto) => ProcesosFalsos(texto).Length > 0;

        [GeneratedRegex("petición ([0-9a-f]{32})", RegexOptions.CultureInvariant)]
        private static partial Regex RegexIdPeticion();

        // Id de la petición que nombra el error de una escritura interrumpida.
        private static string IdDelError(string mensaje) => RegexIdPeticion().Match(mensaje).Groups[1].Value;

        // La petición interna de la escritura en ssh_status (ssh_output no da la de una petición interna).
        private static ResumenPeticion EstadoDe(HerramientasSsh herramientas, string id) => herramientas.Estado().Peticiones.Single(p => p.Id == id);

        // La escritura en el sitio trunca el destino: si falla a mitad, el original se restaura desde la copia de seguridad
        // hecha antes (mktemp 0600 en su directorio) y no queda ninguna de las dos copias.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task EscrituraEnElSitio_FallaAMitad_RestauraElOriginalYNoDejaCopias(bool isReplace)
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas();
            (string carpeta, string archivo) = await PrepararEscrituraEnElSitioAsync(herramientas);
            string stat = Stat(archivo);
            await SustituirComandoAsync(herramientas, "cat", CatFalso("exit 1"));

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => isReplace
                    ? herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "original", "nuevo")
                    : herramientas.EscribirArchivoAsync(Destino, archivo, "nuevo\n", overwrite: true))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("falló la escritura en el sitio").And.Contain("se ha restaurado su contenido original").And.NotContain("__NS_");
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("original completo\n");
            _ = Stat(archivo).Split(' ')[2].Should().Be(stat.Split(' ')[2]);
            _ = Directory.GetFileSystemEntries(carpeta).Should().HaveCount(2);
            ComprobarSinRestosFuera();
        }

        // El 'cat' que escribe en el sitio muere por una señal a mitad (ha escrito el primer KiB, como al superar una cuota o el
        // LimitFSIZE de un servicio): bash avisa en su stderr de la muerte del hijo («línea N: PID Terminado cat ...»), pero
        // ese aviso no llega al error, que es el del script: escritura fallida y original restaurado. El producto solo ve el
        // código con que el script ve morir al 'cat' y el aviso de bash, que quita por su forma (InformeEscritura, con «`core'
        // generado» o sin él: InformeEscrituraTests). La muerte es por SIGKILL (la del OOM killer): no vuelca (con SIGXFSZ y
        // 'ulimit -f 1' cada pasada dejaba dos entradas de systemd-coredump en el journal del anfitrión aunque 'ulimit -c 0'
        // impidiera el volcado) y, como SIGXFSZ, el script no la atrapa. SIGTERM no sirve: el script la atrapa ('interrumpir
        // 143'), y con la señal atrapada bash avisa de otra forma («Terminado  cat …», sin la línea ni el PID; medido).
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task EscrituraEnElSitio_CatMuertoPorUnaSenal_ElErrorNoLlevaElAvisoDeBash(bool isSudo)
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas();
            (string carpeta, string archivo) = await PrepararEscrituraEnElSitioAsync(herramientas);
            string stat = Stat(archivo);
            await SustituirComandoAsync(herramientas, "cat", "case \"$2\" in *.tmp.*) /usr/bin/head -c 1024 -- \"$2\"; kill -KILL \"$$\" ;; esac\nexec /usr/bin/cat \"$@\"");
            if (isSudo)
                await SimularSudoAsync(herramientas);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync(Destino, archivo, new string('n', 6000) + "\n", overwrite: true, sudo: isSudo))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Be($"Error: falló la escritura en el sitio de {archivo}; se ha restaurado su contenido original.");
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("original completo\n");
            _ = Stat(archivo).Should().Be(stat);
            _ = Directory.GetFileSystemEntries(carpeta).Should().HaveCount(2);
            ComprobarSinRestosFuera();
        }

        // Si tampoco se puede restaurar, no se borra nada: el error da las rutas de la copia del original y del contenido
        // nuevo, que siguen ahí.
        [Fact]
        public async Task EscrituraEnElSitio_FallanLaEscrituraYLaRestauracion_ConservaAmbasCopiasYDaSusRutas()
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas();
            (string carpeta, string archivo) = await PrepararEscrituraEnElSitioAsync(herramientas);
            await SustituirComandoAsync(herramientas, "cat", CatFalso("exit 1", "exit 1"));

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync(Destino, archivo, "nuevo contenido\n", overwrite: true))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            string copia = Directory.GetFiles(carpeta, ".f.txt.orig.*").Should().ContainSingle().Which;
            string nuevo = Directory.GetFiles(carpeta, ".f.txt.tmp.*").Should().ContainSingle().Which;
            _ = (await File.ReadAllTextAsync(copia)).Should().Be("original completo\n");
            _ = (await File.ReadAllTextAsync(nuevo)).Should().Be("nuevo contenido\n");
            _ = error.Message.Should().Contain("no se pudo restaurar").And.Contain(copia).And.Contain(nuevo).And.NotContain("__NS_");
            _ = Bash($"stat -c %a '{copia}'").Should().Be("600");
        }

        // Interrumpida a mitad (Ctrl+C al vencer el timeout), la trampa de salida restaura el original desde la copia y lo
        // dice el error, con el id de la petición.
        [Fact]
        public async Task EscrituraEnElSitio_InterrumpidaAMitadPorElTimeout_RestauraElOriginalYLoDice()
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas(timeout: TimeSpan.FromSeconds(2));
            (string carpeta, string archivo) = await PrepararEscrituraEnElSitioAsync(herramientas);
            await SustituirComandoAsync(herramientas, "cat", CatFalso(EsperaInterrumpible()));

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync(Destino, archivo, "nuevo\n", overwrite: true))
                .Should().ThrowAsync<NativeSshException>()).Which;
            ResumenPeticion salida = EstadoDe(herramientas, IdDelError(error.Message));

            // Assert: el script restaura y limpia al salir, tras el Ctrl+C.
            _ = error.Message.Should().Contain("TiempoAgotado").And.Contain($"Se restauró el contenido original de '{archivo}'").And.NotContain("__NS_");
            _ = salida.Estado.Should().Be(EstadoPeticionEnum.TiempoAgotado);
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("original completo\n");
            _ = Directory.GetFileSystemEntries(carpeta).Should().HaveCount(2);
            ComprobarSinRestosFuera();
        }

        // Falla la escritura en el sitio y la restauración se interrumpe (Ctrl+C al vencer el timeout): la trampa la reintenta,
        // ya sin que la corten las señales (tampoco el cierre del canal cuando el Ctrl+C no responde), y también se cuelga
        // hasta que el cat falso se rinde (6 s) y falla. La copia del original no se borra nunca mientras el destino no esté
        // restaurado, y el error da su ruta, la del contenido nuevo y el id de la petición.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task EscrituraEnElSitio_FallaLaEscrituraYSeInterrumpeLaRestauracion_ConservaLaCopiaYDaSusRutas(bool isReplace)
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas(timeout: TimeSpan.FromSeconds(2));
            (string carpeta, string archivo) = await PrepararEscrituraEnElSitioAsync(herramientas);
            await SustituirComandoAsync(herramientas, "cat", CatFalso("exit 1", EsperaInterrumpible(6)));

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => isReplace
                    ? herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "original completo", "nuevo contenido")
                    : herramientas.EscribirArchivoAsync(Destino, archivo, "nuevo contenido\n", overwrite: true))
                .Should().ThrowAsync<NativeSshException>()).Which;
            await EsperasPrueba.EsperarHastaAsync(() => !HasProcesos(Programa("cat")), TimeSpan.FromSeconds(15));
            ResumenPeticion salida = EstadoDe(herramientas, IdDelError(error.Message));
            ResultadoComando siguiente = await herramientas.EjecutarAsync(Destino, "echo vivo", esperarSegundos: 10).ComoComando();

            // Assert
            string copia = Directory.GetFiles(carpeta, ".f.txt.orig.*").Should().ContainSingle().Which;
            string nuevo = Directory.GetFiles(carpeta, ".f.txt.tmp.*").Should().ContainSingle().Which;
            _ = (await File.ReadAllTextAsync(copia)).Should().Be("original completo\n");
            _ = (await File.ReadAllTextAsync(nuevo)).Should().Be("nuevo contenido\n");
            _ = error.Message.Should().Contain("TiempoAgotado").And.Contain("a medio escribir").And.Contain($"'{copia}'").And.Contain($"'{nuevo}'").And.NotContain("__NS_");
            // La salida del script va en el error, pero nunca el contenido ni su base64.
            _ = error.Message.Should().NotContain("nuevo contenido").And.NotContain("original completo").And.NotContain(Convert.ToBase64String("nuevo contenido\n"u8.ToArray())[..12]);
            _ = salida.Estado.Should().Be(EstadoPeticionEnum.TiempoAgotado);
            _ = siguiente.Salida.Should().Be("vivo\n");
        }

        // Se interrumpe la escritura en el sitio (al vencer el timeout o al cancelar el token) y falla la restauración: no se
        // borra nada y el error da las dos rutas y el id de la petición.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task EscrituraEnElSitio_SeInterrumpeLaEscrituraYFallaLaRestauracion_ConservaAmbasCopiasYDaSusRutas(bool isPorToken)
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas(timeout: isPorToken ? null : TimeSpan.FromSeconds(2));
            (string carpeta, string archivo) = await PrepararEscrituraEnElSitioAsync(herramientas);
            await SustituirComandoAsync(herramientas, "cat", CatFalso(EsperaInterrumpible(), "exit 1"));
            using CancellationTokenSource cancelacion = new(isPorToken ? TimeSpan.FromSeconds(2) : Timeout.InfiniteTimeSpan);

            // Act
            Exception? error = await Record.ExceptionAsync(() => herramientas.EscribirArchivoAsync(Destino, archivo, "nuevo contenido\n", overwrite: true, cancellationToken: cancelacion.Token));
            await EsperasPrueba.EsperarHastaAsync(() => !HasProcesos(Programa("cat")), TimeSpan.FromSeconds(15));

            // Assert
            _ = error.Should().BeAssignableTo(isPorToken ? typeof(OperationCanceledException) : typeof(NativeSshException));
            string copia = Directory.GetFiles(carpeta, ".f.txt.orig.*").Should().ContainSingle().Which;
            string nuevo = Directory.GetFiles(carpeta, ".f.txt.tmp.*").Should().ContainSingle().Which;
            _ = (await File.ReadAllTextAsync(copia)).Should().Be("original completo\n");
            _ = (await File.ReadAllTextAsync(nuevo)).Should().Be("nuevo contenido\n");
            _ = error!.Message.Should().Contain(isPorToken ? "Cancelado" : "TiempoAgotado").And.Contain("no se pudo restaurar").And.Contain($"'{copia}'").And.Contain($"'{nuevo}'").And.NotContain("__NS_");
            _ = EstadoDe(herramientas, IdDelError(error.Message)).Estado.Should().Be(isPorToken ? EstadoPeticionEnum.Cancelado : EstadoPeticionEnum.TiempoAgotado);
        }

        // Al escribir en un archivo, el núcleo le quita los bits setuid y setgid (este, si el grupo tiene ejecución): la
        // escritura en el sitio los devuelve (chmod) y lo comprueba. Un setgid sin ejecución de grupo no se toca.
        [Theory]
        [InlineData("4755", false)]
        [InlineData("6755", false)]
        [InlineData("2755", true)]
        [InlineData("2745", false)]
        [InlineData("4750", true)]
        public async Task EscrituraEnElSitio_ArchivoSetuidOSetgid_LeDevuelveElModo(string modo, bool isReplace)
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas();
            (_, string archivo) = await PrepararEscrituraEnElSitioAsync(herramientas);
            _ = Bash($"chmod {modo} '{archivo}'");

            // Act
            ResultadoEscritura resultado = isReplace
                ? await herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "original", "nuevo")
                : await herramientas.EscribirArchivoAsync(Destino, archivo, "nuevo completo\n", overwrite: true);

            // Assert
            _ = resultado.IsAtomica.Should().BeFalse();
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("nuevo completo\n");
            _ = Stat(archivo).Should().StartWith($"{modo} ");
            _ = resultado.Mensaje.Should().Contain("setuid y setgid").And.NotContain("ATENCIÓN");
        }

        // Si la escritura en el sitio falla y se restaura el original, también se le devuelven los bits que el núcleo le
        // quitó al restaurarlo.
        [Fact]
        public async Task EscrituraEnElSitio_FallaEnUnArchivoSetuid_RestauraContenidoYModo()
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas();
            (_, string archivo) = await PrepararEscrituraEnElSitioAsync(herramientas);
            _ = Bash($"chmod 4755 '{archivo}'");
            await SustituirComandoAsync(herramientas, "cat", CatFalso("exit 1"));

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync(Destino, archivo, "nuevo\n", overwrite: true))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("se ha restaurado su contenido original").And.NotContain("ATENCIÓN");
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("original completo\n");
            _ = Stat(archivo).Should().StartWith("4755 ");
        }

        // Sin sudo, el propietario no puede devolver el setgid de un archivo de un grupo al que no pertenece (chmod lo ignora
        // en silencio): la respuesta lo dice. Necesita los subgid de la simulación de sudo para tener un grupo ajeno.
        [Fact]
        public async Task EscrituraEnElSitio_SetgidQueNoSePuedeDevolver_LoDiceLaRespuesta()
        {
            // Arrange: el archivo es del usuario y de un grupo ajeno (gid 2 de la simulación), 2775.
            SudoSimulado.ExigirOtrosUsuarios();
            HerramientasSsh herramientas = Herramientas();
            (_, string archivo) = await PrepararEscrituraEnElSitioAsync(herramientas);
            _ = SudoSimulado.ComoRoot("chgrp 2 -- \"$1\" && chmod 2775 -- \"$1\"", archivo);

            // Act
            ResultadoEscritura resultado = await herramientas.EscribirArchivoAsync(Destino, archivo, "nuevo completo\n", overwrite: true);

            // Assert
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("nuevo completo\n");
            _ = Stat(archivo).Should().StartWith("775 ");
            _ = resultado.Mensaje.Should().Contain("ATENCIÓN").And.Contain("bit setgid").And.NotContain("bit setuid");
        }

        // El núcleo borra security.capability al escribir, incluso como root. Con sudo se devuelve (setfattr) y se comprueba;
        // sin sudo no se puede, y la respuesta lo dice con el valor original para poder devolverlo.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task EscrituraEnElSitio_ArchivoConCapacidades_LasDevuelveConSudoOAvisaDeQueSePerdieron(bool isSudo)
        {
            // Arrange: un ejecutable con una capacidad (puesta como "root" de la simulación) y un enlace duro.
            HerramientasSsh herramientas = Herramientas();
            (_, string archivo) = await PrepararEscrituraEnElSitioAsync(herramientas);
            _ = Bash($"chmod 755 '{archivo}'");
            _ = SudoSimulado.ComoRoot("setcap cap_net_bind_service+ep \"$1\"", archivo);
            string capacidad = Bash($"getcap '{archivo}'");
            if (isSudo)
                await SimularSudoAsync(herramientas);

            // Act
            ResultadoEscritura resultado = await herramientas.EscribirArchivoAsync(Destino, archivo, "nuevo completo\n", overwrite: true, sudo: isSudo);

            // Assert
            _ = capacidad.Should().Be($"{archivo} cap_net_bind_service=ep");
            _ = resultado.IsAtomica.Should().BeFalse();
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("nuevo completo\n");
            _ = Bash($"getcap '{archivo}'").Should().Be(isSudo ? capacidad : string.Empty);
            _ = Stat(archivo).Should().StartWith("755 ");
            _ = isSudo
                ? resultado.Mensaje.Should().NotContain("ATENCIÓN")
                : resultado.Mensaje.Should().Contain("ATENCIÓN").And.Contain("security.capability").And.Contain("setfattr -n security.capability -v 0x01000003");
        }

        // Sin getfattr ni getcap no se puede saber si el archivo tenía capacidades, sea o no ejecutable (el núcleo las borra al
        // escribir en cualquiera): la respuesta lo dice y no afirma que se devolvieron ni que se comprobaron. Con una
        // capacidad real en un archivo no ejecutable, se pierde de verdad.
        [Theory]
        [InlineData("755", false)]
        [InlineData("644", false)]
        [InlineData("644", true)]
        [SupportedOSPlatform("linux")]
        public async Task EscrituraEnElSitio_SinGetfattrNiGetcap_AvisaDeQueNoSePudieronComprobarLasCapacidades(string modo, bool hasCapacidad)
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas();
            (_, string archivo) = await PrepararEscrituraEnElSitioAsync(herramientas);
            _ = Bash($"chmod {modo} '{archivo}'");
            if (hasCapacidad)
                _ = SudoSimulado.ComoRoot("setcap cap_net_bind_service+ep \"$1\"", archivo);
            string capacidad = Bash($"getcap '{archivo}'");
            await QuitarDelPathAsync(herramientas, "getfattr", "getcap");

            // Act
            ResultadoEscritura resultado = await herramientas.EscribirArchivoAsync(Destino, archivo, "nuevo completo\n", overwrite: true);

            // Assert
            _ = capacidad.Should().Be(hasCapacidad ? $"{archivo} cap_net_bind_service=ep" : string.Empty);
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("nuevo completo\n");
            _ = Bash($"getcap '{archivo}'").Should().BeEmpty();
            _ = Stat(archivo).Should().StartWith($"{modo} ");
            _ = resultado.Mensaje.Should().Contain("ATENCIÓN").And.Contain("no se pudo comprobar si el archivo tenía capacidades")
                .And.NotContain("se devolvieron y se comprobaron");
        }

        // Escrito en el sitio sin sudo, un archivo setuid de otro usuario (4777) pierde el bit (el núcleo lo quita a quien no
        // tiene CAP_FSETID) y su escritor no puede devolverlo (chmod u+s solo lo puede hacer el propietario): la respuesta
        // lo dice. Necesita los subuid de la simulación de sudo para tener un propietario ajeno.
        [Fact]
        public async Task EscrituraEnElSitio_SetuidQueNoSePuedeDevolver_LoDiceLaRespuesta()
        {
            // Arrange: el archivo es del uid 1 de la simulación, 4777.
            SudoSimulado.ExigirOtrosUsuarios();
            HerramientasSsh herramientas = Herramientas();
            (_, string archivo) = await PrepararEscrituraEnElSitioAsync(herramientas);
            _ = SudoSimulado.ComoRoot("chown 1 -- \"$1\" && chmod 4777 -- \"$1\"", archivo);

            // Act
            ResultadoEscritura resultado = await herramientas.EscribirArchivoAsync(Destino, archivo, "nuevo completo\n", overwrite: true);
            string modo = Stat(archivo).Split(' ')[0];
            _ = SudoSimulado.ComoRoot("chown 0 -- \"$1\"", archivo);

            // Assert
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("nuevo completo\n");
            _ = modo.Should().Be("777");
            _ = resultado.IsAtomica.Should().BeFalse();
            _ = resultado.Mensaje.Should().Contain("ATENCIÓN").And.Contain("bit setuid").And.NotContain("bit setgid")
                .And.NotContain("se devolvieron y se comprobaron");
        }

        // Si el destino se convierte en un directorio entre las comprobaciones y la colocación, el temporal no puede acabar
        // dentro de él: mv -T y ln -T (GNU) fallan. La sustitución se inyecta con un 'mv' falso (justo antes del renombrado
        // de un archivo existente) o con un 'chmod' falso (justo antes de colocar un archivo nuevo, tras darle su modo).
        [Theory]
        [InlineData("sobrescribir_existente")]
        [InlineData("sobrescribir_nuevo")]
        [InlineData("crear")]
        public async Task Colocacion_DestinoConvertidoEnDirectorioJustoAntes_NoMeteElTemporalDentro(string caso)
        {
            // Arrange
            string carpeta = Ruta("datos");
            _ = Directory.CreateDirectory(carpeta);
            string archivo = Path.Combine(carpeta, "f.txt");
            bool isSobrescribirExistente = caso == "sobrescribir_existente";
            if (isSobrescribirExistente)
                await File.WriteAllTextAsync(archivo, "antes\n");
            HerramientasSsh herramientas = Herramientas();
            if (isSobrescribirExistente)
                await SustituirComandoAsync(herramientas, "mv", $"case \" $* \" in *' --help '*) exec /usr/bin/mv \"$@\" ;; esac\nrm -f -- '{archivo}'; mkdir -- '{archivo}'\nexec /usr/bin/mv \"$@\"");
            else
                await SustituirComandoAsync(herramientas, "chmod", $"[ -e '{archivo}' ] || mkdir -- '{archivo}'\nexec /usr/bin/chmod \"$@\"");

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync(Destino, archivo, "nuevo\n", overwrite: caso != "crear"))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert: el directorio sigue vacío y en la carpeta no queda ningún temporal.
            _ = error.Message.Should().Contain(caso == "crear" ? "ya existe" : "se ha convertido en un directorio");
            _ = Directory.Exists(archivo).Should().BeTrue();
            _ = Directory.GetFileSystemEntries(archivo).Should().BeEmpty();
            _ = Directory.GetFileSystemEntries(carpeta).Should().ContainSingle();
        }

        // Con un mv o un ln sin -T (no de GNU) se comprueba justo antes de colocar que el destino no es un directorio (queda
        // una ventana entre esa comprobación y el renombrado, que solo -T cierra).
        [Theory]
        [InlineData("mv", true)]
        [InlineData("ln", false)]
        public async Task Colocacion_SinOpcionT_CompruebaJustoAntesQueElDestinoNoEsUnDirectorio(string programa, bool isSobrescribir)
        {
            // Arrange
            string carpeta = Ruta("datos");
            _ = Directory.CreateDirectory(carpeta);
            string archivo = Path.Combine(carpeta, "f.txt");
            HerramientasSsh herramientas = Herramientas();
            await SustituirComandoAsync(herramientas, programa, $"case \" $* \" in *' -T '*) echo \"{programa}: invalid option -- 'T'\" >&2; exit 1 ;; esac\nexec /usr/bin/{programa} \"$@\"");
            await SustituirComandoAsync(herramientas, "chmod", $"[ -e '{archivo}' ] || mkdir -- '{archivo}'\nexec /usr/bin/chmod \"$@\"");

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync(Destino, archivo, "nuevo\n", overwrite: isSobrescribir))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain(isSobrescribir ? "se ha convertido en un directorio" : "ya existe");
            _ = Directory.GetFileSystemEntries(archivo).Should().BeEmpty();
            _ = Directory.GetFileSystemEntries(carpeta).Should().ContainSingle();
        }

        // Nombres de 255 bytes (NAME_MAX): ASCII, con caracteres de 3 bytes que el recorte a 242 bytes partiría tras su
        // primer byte o tras el segundo, y con caracteres de 4 bytes.
        public static TheoryData<string> NombresDe255Bytes => [new string('a', 251) + ".txt", "a" + string.Concat(Enumerable.Repeat("€", 84)) + "ñ", string.Concat(Enumerable.Repeat("€", 85)), string.Concat(Enumerable.Repeat("😀", 63)) + "abc"];

        // El temporal ".<nombre>.tmp.XXXXXX" y la copia ".<nombre>.orig.XXXXXX" deben caber en NAME_MAX: con un nombre de 255
        // bytes la parte del nombre se recorta por bytes sin partir caracteres UTF-8. Sin recorte, mktemp fallaba: un
        // archivo nuevo no se podía crear y uno existente se escribía en el sitio (temporal en TMPDIR) en vez de atómico.
        [Theory]
        [MemberData(nameof(NombresDe255Bytes))]
        public async Task Escrituras_NombreDe255Bytes_CreanSobrescribenYReemplazanConElTemporalJuntoAlArchivo(string nombre)
        {
            // Arrange
            string carpeta = Ruta("datos");
            _ = Directory.CreateDirectory(carpeta);
            string archivo = Path.Combine(carpeta, nombre);
            HerramientasSsh herramientas = Herramientas();
            await RegistrarTemporalesAsync(herramientas);

            // Act
            ResultadoEscritura creado = await herramientas.EscribirArchivoAsync(Destino, archivo, "uno\n");
            ResultadoEscritura sobrescrito = await herramientas.EscribirArchivoAsync(Destino, archivo, "dos\n", overwrite: true);
            ResultadoEscritura reemplazado = await herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "dos", "tres");

            // Assert
            _ = Encoding.UTF8.GetByteCount(nombre).Should().Be(255);
            _ = new[] { creado, sobrescrito, reemplazado }.Should().AllSatisfy(resultado => resultado.IsAtomica.Should().BeTrue());
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("tres\n");
            _ = Directory.GetFileSystemEntries(carpeta).Should().ContainSingle();
            ComprobarSinRestosFuera();
        }

        // Escritura en el sitio de un archivo con un nombre de 255 bytes que falla y no se puede restaurar: la copia y el
        // temporal quedan en su directorio, con nombres que caben en NAME_MAX y son UTF-8 válido (sin caracteres partidos).
        [Theory]
        [MemberData(nameof(NombresDe255Bytes))]
        public async Task EscrituraEnElSitio_NombreDe255Bytes_LaCopiaYElTemporalVanAlDirectorioConNombresValidos(string nombre)
        {
            // Arrange
            string carpeta = Ruta("datos");
            _ = Directory.CreateDirectory(carpeta);
            string archivo = Path.Combine(carpeta, nombre);
            await File.WriteAllTextAsync(archivo, "original completo\n");
            _ = Bash($"ln '{archivo}' '{Path.Combine(carpeta, "f2.txt")}'");
            HerramientasSsh herramientas = Herramientas();
            await RegistrarTemporalesAsync(herramientas);
            await SustituirComandoAsync(herramientas, "cat", CatFalso("exit 1", "exit 1"));

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync(Destino, archivo, "nuevo contenido\n", overwrite: true))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            string copia = Directory.GetFiles(carpeta, "*.orig.*").Should().ContainSingle().Which;
            string nuevo = Directory.GetFiles(carpeta, "*.tmp.*").Should().ContainSingle().Which;
            _ = new[] { Path.GetFileName(copia), Path.GetFileName(nuevo) }.Should().AllSatisfy(restante =>
            {
                _ = Encoding.UTF8.GetByteCount(restante).Should().BeLessThanOrEqualTo(255);
                _ = restante.Should().NotContain("\uFFFD").And.StartWith("." + nombre[..10]);
            });
            _ = (await File.ReadAllTextAsync(copia)).Should().Be("original completo\n");
            _ = (await File.ReadAllTextAsync(nuevo)).Should().Be("nuevo contenido\n");
            _ = error.Message.Should().Contain("no se pudo restaurar").And.Contain(copia).And.Contain(nuevo);
            ComprobarSinRestosFuera();
        }

        // Sin copia de seguridad no se escribe en el sitio: si no se puede crear (ni en el directorio ni en /tmp), error
        // sin tocar nada.
        [Fact]
        public async Task EscrituraEnElSitio_SinPoderCrearLaCopiaDeSeguridad_FallaSinTocarlo()
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas();
            (string carpeta, string archivo) = await PrepararEscrituraEnElSitioAsync(herramientas, "case \"$*\" in *.orig.*|*.ns_original.*) exit 1 ;; esac");
            string stat = Stat(archivo);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync(Destino, archivo, "nuevo\n", overwrite: true))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("copia de seguridad").And.Contain("No se ha modificado");
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("original completo\n");
            _ = Stat(archivo).Should().Be(stat);
            _ = Directory.GetFileSystemEntries(carpeta).Should().HaveCount(2);
            ComprobarSinRestosFuera();
        }

        // Y si se crea pero el original no cabe entero en ella (el disco casi lleno), tampoco: restaurar desde una copia a medias dejaría
        // el archivo cortado y el error diría que se restauró. El 'cat' falso falla solo al copiar en un archivo (la lectura del
        // reemplazo va por una tubería): en la copia de seguridad y, si se llegara, en la escritura.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task EscrituraEnElSitio_LaCopiaDeSeguridadSeQuedaAMedias_FallaSinTocarlo(bool isReplace)
        {
            // Arrange
            HerramientasSsh herramientas = Herramientas();
            (string carpeta, string archivo) = await PrepararEscrituraEnElSitioAsync(herramientas);
            string stat = Stat(archivo);
            await SustituirComandoAsync(herramientas, "cat", "if [ -f /dev/stdout ]; then\n  case \"$2\" in */f.txt|*.tmp.*) head -c 3 -- \"$2\"; exit 1 ;; esac\nfi\nexec /usr/bin/cat \"$@\"");

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => isReplace
                    ? herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "original", "nuevo")
                    : herramientas.EscribirArchivoAsync(Destino, archivo, "nuevo\n", overwrite: true))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("no se pudo hacer la copia de seguridad").And.Contain("No se ha modificado").And.NotContain("restaurado");
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("original completo\n");
            _ = Stat(archivo).Should().Be(stat);
            _ = Directory.GetFileSystemEntries(carpeta).Should().HaveCount(2);
            ComprobarSinRestosFuera();
        }

        // Lo que queda en el temporal no es lo que se mandó: aquí, un 'base64 -d' que cambia una letra sin cambiar el tamaño, o que pierde
        // el final, y sale con 0 (solo al escribir en un archivo: el lanzador también lo usa, por tuberías). Se comprueba antes de tocar
        // el archivo: ni se escribe, ni se anexa, ni se crea, y el error lo dice.
        [Theory]
        [InlineData("crear", "tr n N")]
        [InlineData("crear", "head -c 3")]
        [InlineData("sobrescribir", "tr n N")]
        [InlineData("sobrescribir", "head -c 3")]
        [InlineData("reemplazar", "tr n N")]
        [InlineData("reemplazar", "head -c 3")]
        [InlineData("anexar", "tr n N")]
        [InlineData("anexar", "head -c 3")]
        [InlineData("anexar a uno nuevo", "tr n N")]
        [InlineData("anexar a uno nuevo", "head -c 3")]
        public async Task Escritura_LoQueLlegaNoEsLoEnviado_FallaSinTocarElArchivo(string modo, string alteracion)
        {
            // Arrange
            string carpeta = Ruta("datos");
            _ = Directory.CreateDirectory(carpeta);
            string archivo = Path.Combine(carpeta, "f.txt");
            string? original = modo is "crear" or "anexar a uno nuevo" ? null : "original completo\n";
            if (original is not null)
                await File.WriteAllTextAsync(archivo, original);
            HerramientasSsh herramientas = Herramientas();
            await SustituirComandoAsync(herramientas, "base64", $"if [ \"$1\" = -d ] && [ -f /dev/stdout ]; then /usr/bin/base64 -d | {alteracion}; exit 0; fi\nexec /usr/bin/base64 \"$@\"");

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => modo == "reemplazar"
                    ? herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "original", "nuevo")
                    : herramientas.EscribirArchivoAsync(Destino, archivo, "nuevo\n", overwrite: modo == "sobrescribir", append: modo.StartsWith("anexar", StringComparison.Ordinal)))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("no llegó íntegro").And.Contain($"'{archivo}'");
            _ = (File.Exists(archivo) ? await File.ReadAllTextAsync(archivo) : null).Should().Be(original);
            _ = Directory.GetFileSystemEntries(carpeta).Should().HaveCount(original is null ? 0 : 1, "no queda ningún temporal");
        }

        // Concurrencia en ssh_replace_file_content: si el archivo cambia (o desaparece) entre la lectura y la escritura, no
        // se escribe. La modificación se inyecta con un 'mktemp' falso, que solo usa el paso de escritura (una sola vez).
        // Sin sha256sum en el PATH se compara con cksum.
        [Theory]
        [InlineData("modificado", "", false)]
        [InlineData("modificado", "", true)]
        [InlineData("modificado", "sha256sum", false)]
        [InlineData("borrado", "", false)]
        [InlineData("borrado", "sha256sum", false)]
        [SupportedOSPlatform("linux")]
        public async Task ReemplazarContenido_ArchivoQueCambiaEntreLaLecturaYLaEscritura_NoEscribe(string cambio, string excluidas, bool isSudo)
        {
            // Arrange
            string carpeta = Ruta("datos");
            _ = Directory.CreateDirectory(carpeta);
            string archivo = Path.Combine(carpeta, "f.txt");
            await File.WriteAllTextAsync(archivo, "objetivo\nsegunda\n");
            HerramientasSsh herramientas = Herramientas();
            if (excluidas.Length > 0)
                await QuitarDelPathAsync(herramientas, excluidas);
            if (isSudo)
                await SimularSudoAsync(herramientas);
            bool isModificado = cambio == "modificado";
            string accion = isModificado ? $"printf 'concurrente\\n' >> '{archivo}'" : $"rm -f -- '{archivo}'";
            string marca = Ruta("marca");
            await SustituirComandoAsync(herramientas, "mktemp", $"[ -e '{marca}' ] || {{ {accion}; : > '{marca}'; }}\nexec /usr/bin/mktemp \"$@\"");

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "objetivo", "cambiado", sudo: isSudo))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("cambió desde la lectura").And.Contain("No se ha modificado");
            _ = File.Exists(marca).Should().BeTrue();
            if (isModificado)
                _ = (await File.ReadAllTextAsync(archivo)).Should().Be("objetivo\nsegunda\nconcurrente\n");
            else
                _ = File.Exists(archivo).Should().BeFalse();
            _ = Directory.GetFileSystemEntries(carpeta).Should().HaveCount(isModificado ? 1 : 0);
        }

        // Sin sha256sum, la comprobación con cksum deja pasar el archivo que no cambió.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        [SupportedOSPlatform("linux")]
        public async Task ReemplazarContenido_SinSha256sumEnElPath_CompruebaConCksumYEscribe(bool isEnElSitio)
        {
            // Arrange
            string carpeta = Ruta("datos");
            _ = Directory.CreateDirectory(carpeta);
            string archivo = Path.Combine(carpeta, "f.txt");
            await File.WriteAllTextAsync(archivo, "objetivo\nsegunda ñ\n");
            if (isEnElSitio)
                _ = Bash($"ln '{archivo}' '{Path.Combine(carpeta, "f2.txt")}'");
            HerramientasSsh herramientas = Herramientas();
            await QuitarDelPathAsync(herramientas, "sha256sum");

            // Act
            ResultadoEscritura resultado = await herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "objetivo", "cambiado");

            // Assert
            _ = resultado.IsAtomica.Should().Be(!isEnElSitio);
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("cambiado\nsegunda ñ\n");
        }

        private static readonly string[] HerramientasDeConservarAtributos = ["bash", "grep", "sort", "ls", "cut"];

        // Lógica de conservar_atributos aislada, con un PATH mínimo: el 'cp' de cada caso (real o falso) y las herramientas
        // de comprobación disponibles. SELinux se simula (no lo hay en esta máquina) con un 'stat' falso que da el contexto
        // de cada archivo desde '<archivo>.ctx'. "si" = el temporal tiene todos los atributos y puede renombrarse encima.
        [Theory]
        [InlineData("cp_real", "getfattr getfacl", true)]
        [InlineData("contexto_copiado", "getfattr getfacl", true)]
        [InlineData("contexto_no_copiable", "getfattr getfacl", false)]
        [InlineData("xattr_omitido", "getfattr getfacl", false)]
        [InlineData("xattr_omitido", "getfacl", true)]
        [InlineData("modo_distinto", "getfattr getfacl", false)]
        [InlineData("acl_heredada", "getfattr getfacl", false)]
        [InlineData("acl_heredada", "getfacl", false)]
        [InlineData("acl_heredada", "", false)]
        [InlineData("acl_distinta", "getfattr getfacl", false)]
        [InlineData("acl_distinta", "getfacl", false)]
        [InlineData("sin_attributes_only", "getfattr getfacl", false)]
        [System.Runtime.Versioning.SupportedOSPlatform("linux")]
        public async Task ConservarAtributos_SegunLoQueCopiaCpYLoQueSePuedeComprobar(string caso, string verificadores, bool isConservado)
        {
            // Arrange: original 0640 con un atributo extendido; temporal 0600 con el contenido nuevo.
            string original = Ruta("original.txt");
            string temporal = Ruta(".original.txt.tmp.abc123");
            await File.WriteAllTextAsync(original, "antes\n");
            await File.WriteAllTextAsync(temporal, "despues\n");
            _ = Bash($"chmod 640 '{original}' && chmod 600 '{temporal}' && setfattr -n user.marca -v valor '{original}'");
            if (caso is "contexto_copiado" or "contexto_no_copiable")
            {
                await File.WriteAllTextAsync(original + ".ctx", "system_u:object_r:httpd_config_t:s0");
                await File.WriteAllTextAsync(temporal + ".ctx", "unconfined_u:object_r:user_tmp_t:s0");
            }

            if (caso == "acl_heredada")
                _ = Bash($"setfacl -m u:nobody:rw '{temporal}'");
            if (caso == "acl_distinta")
                _ = Bash($"setfacl -m u:nobody:r '{original}'");

            string bin = Ruta("bin_aislado");
            _ = Directory.CreateDirectory(bin);
            foreach (string herramienta in HerramientasDeConservarAtributos.Concat(verificadores.Split(' ', StringSplitOptions.RemoveEmptyEntries)))
                _ = File.CreateSymbolicLink(Path.Combine(bin, herramienta), Bash($"command -v {herramienta}"));
            string cp = Bash("command -v cp");
            string cuerpoCp = caso switch
            {
                "contexto_copiado" => $"case \"$2\" in *context*) '{cp}' -f -- \"$4.ctx\" \"$5.ctx\"; exec '{cp}' --attributes-only --preserve=mode,ownership,xattr -- \"$4\" \"$5\" ;; esac\nexec '{cp}' \"$@\"",
                "contexto_no_copiable" => $"case \"$2\" in *context*) echo 'cp: no se pudo conservar el contexto' >&2; exit 1 ;; esac\nexec '{cp}' \"$@\"",
                "xattr_omitido" => $"'{cp}' \"$@\" || exit\n'{Bash("command -v setfattr")}' -x user.marca -- \"$5\"",
                "modo_distinto" => $"'{cp}' \"$@\" || exit\n'{Bash("command -v chmod")}' 600 -- \"$5\"",
                "acl_distinta" => $"'{cp}' \"$@\" || exit\n'{Bash("command -v setfacl")}' -x u:nobody -m u:12345:r -- \"$5\"",
                "sin_attributes_only" => "echo \"cp: unrecognized option '--attributes-only'\" >&2; exit 1",
                _ => $"exec '{cp}' \"$@\""
            };
            string stat = Bash("command -v stat");
            await File.WriteAllTextAsync(Path.Combine(bin, "cp"), $"#!{Bash("command -v bash")}\n{cuerpoCp}\n");
            await File.WriteAllTextAsync(Path.Combine(bin, "stat"), $"#!{Bash("command -v bash")}\nif [ \"$1\" = -c ] && [ \"$2\" = %C ]; then\n  if [ -f \"$4.ctx\" ]; then '{Bash("command -v cat")}' -- \"$4.ctx\"; echo; exit 0; fi\n  echo '?'; exit 1\nfi\nexec '{stat}' \"$@\"\n");
            ArchivoEjecutable.Reinstalar(Path.Combine(bin, "cp"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            ArchivoEjecutable.Reinstalar(Path.Combine(bin, "stat"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string script = Ruta("conservar.sh");
            await File.WriteAllTextAsync(script, HerramientasSsh.DefinicionConservarAtributos + "\nif conservar_atributos \"$1\" \"$2\"; then echo si; else echo no; fi\n");

            // Act
            string resultado = Bash($"PATH='{bin}' '{bin}/bash' '{script}' '{original}' '{temporal}'");

            // Assert: sin getfattr, un atributo extendido que cp omita sin error no se detecta (se confía en cp). Dos ACL distintas con el mismo
            // modo y el mismo '+' en 'ls -l' solo las distinguen getfattr y getfacl.
            if (caso == "acl_distinta")
                _ = Bash($"stat -c %a -- '{original}' '{temporal}'; ls -ld -- '{original}' '{temporal}' | cut -c 11").Should().Be("640\n640\n+\n+", "precondición: solo cambian las entradas de la ACL");
            _ = resultado.Should().Be(isConservado ? "si" : "no");
            _ = (await File.ReadAllTextAsync(temporal)).Should().Be("despues\n");
            if (caso is "cp_real" or "contexto_copiado")
                _ = AclYAtributos(temporal).Should().Be(AclYAtributos(original));
        }

        // Un grep anterior a 3.6 aplica GREP_OPTIONS: con -q, la comparación de atributos veía dos volcados vacíos y daba por
        // iguales dos archivos con atributos distintos, y el temporal sustituía al original sin los suyos.
        [Fact]
        [System.Runtime.Versioning.SupportedOSPlatform("linux")]
        public async Task CompararAtributos_ConGrepOptions_SigueViendoLaDiferencia()
        {
            // Arrange: getfattr falso, con un atributo distinto en cada archivo, y grep que aplica la variable.
            string bin = Directory.CreateDirectory(Ruta("bin_atributos")).FullName;
            await File.WriteAllTextAsync(Path.Combine(bin, "getfattr"), "#!/bin/sh\nfor a; do f=$a; done\nprintf '# file: %s\\nuser.a=\"%s\"\\n' \"$f\" \"$f\"\n");
            await File.WriteAllTextAsync(Path.Combine(bin, "grep"), "#!/bin/sh\nexec /usr/bin/grep $GREP_OPTIONS \"$@\"\n");
            ArchivoEjecutable.Reinstalar(Path.Combine(bin, "getfattr"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            ArchivoEjecutable.Reinstalar(Path.Combine(bin, "grep"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string script = Ruta("comparar.sh");
            await File.WriteAllTextAsync(script, "set -o pipefail\n" + HerramientasSsh.DefinicionConservarAtributos + "\nif mismas_acl_y_atributos uno dos; then echo iguales; else echo distintos; fi\n");

            // Act
            string resultado = Bash($"GREP_OPTIONS=-q PATH='{bin}':\"$PATH\" bash '{script}'");

            // Assert
            _ = resultado.Should().Be("distintos");
        }

        // En un idioma UTF-8, el grep de GNU no escribe una línea con bytes que no son UTF-8: un atributo con un nombre así no se
        // comparaba, y dos archivos con valores distintos en él se daban por iguales.
        [Theory]
        [InlineData("C.UTF-8")]
        [InlineData("C")]
        [System.Runtime.Versioning.SupportedOSPlatform("linux")]
        public async Task CompararAtributos_ConUnNombreQueNoEsUtf8_SigueViendoLaDiferencia(string idioma)
        {
            // Arrange: getfattr falso; el valor del atributo es la longitud del nombre del archivo.
            string bin = Directory.CreateDirectory(Ruta("bin_atributos_bytes")).FullName;
            await File.WriteAllTextAsync(Path.Combine(bin, "getfattr"), "#!/bin/sh\nfor a; do f=$a; done\nprintf '# file: %s\\nuser.caf\\351=0x%s\\nuser.z=0x00\\n' \"$f\" \"${#f}\"\n");
            ArchivoEjecutable.Reinstalar(Path.Combine(bin, "getfattr"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string script = Ruta("comparar_bytes.sh");
            await File.WriteAllTextAsync(script, "set -o pipefail\n" + HerramientasSsh.DefinicionConservarAtributos + "\nfor b in dos tres; do if mismas_acl_y_atributos uno \"$b\"; then echo iguales; else echo distintos; fi; done\n");

            // Act
            string resultado = Bash($"LC_ALL={idioma} PATH='{bin}':\"$PATH\" bash '{script}'");

            // Assert
            _ = resultado.Should().Be("iguales\ndistintos");
        }

        // SELinux simulado (no lo hay en esta máquina): un 'stat' falso da el contexto de cada archivo desde '<archivo>.ctx'.
        // El temporal no tiene el contexto del original (cp no puede copiarlo sin SELinux en el núcleo): renombrarlo
        // cambiaría la etiqueta del archivo, así que se escribe en el sitio.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Sobrescribir_ContextoSelinuxQueNoSePuedeCopiar_EscribeEnElSitio(bool isReplace)
        {
            // Arrange
            string carpeta = Ruta("datos");
            _ = Directory.CreateDirectory(carpeta);
            string archivo = Path.Combine(carpeta, "web.conf");
            await File.WriteAllTextAsync(archivo, "antes\n");
            await File.WriteAllTextAsync(archivo + ".ctx", "system_u:object_r:httpd_config_t:s0");
            string stat = Stat(archivo);
            HerramientasSsh herramientas = Herramientas();
            await SustituirComandoAsync(herramientas, "stat", "if [ \"$1\" = -c ] && [ \"$2\" = %C ]; then\n  if [ -f \"$4.ctx\" ]; then cat -- \"$4.ctx\"; echo; exit 0; fi\n  echo '?'; exit 1\nfi\nexec /usr/bin/stat \"$@\"");

            // Act
            ResultadoEscritura resultado = isReplace
                ? await herramientas.ReemplazarContenidoArchivoAsync(Destino, archivo, "antes", "despues")
                : await herramientas.EscribirArchivoAsync(Destino, archivo, "despues\n", overwrite: true);

            // Assert
            _ = resultado.IsAtomica.Should().BeFalse();
            _ = (await File.ReadAllTextAsync(archivo)).Should().Be("despues\n");
            _ = Stat(archivo).Should().Be(stat);
            _ = Directory.GetFileSystemEntries(carpeta).Should().BeEquivalentTo([archivo, archivo + ".ctx"]);
        }
    }
}
