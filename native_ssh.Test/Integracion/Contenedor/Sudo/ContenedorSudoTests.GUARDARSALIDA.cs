using System.Globalization;
using System.Text.RegularExpressions;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // ssh_exec con guardarSalida=true en Debian (coreutils) y Alpine (busybox): 'id -un', 'mkdir -m 700', la
    // comprobación de propietario y modo con 'ls -ld', 'wc', 'tail -c', 'cut -b', 'find -mmin'. El directorio base es el de
    // producción (/tmp/native_ssh-<usuario> del contenedor); las pruebas de la colección van de una en una.
    public sealed partial class ContenedorSudoTests
    {
        private static string BaseGuardado(Entorno entorno) => $"/tmp/native_ssh-{entorno.Servidor.Usuario}";

        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.Alpine)]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        public async Task GuardarSalida_ArchivoIntegroPermisosCodigoYLimpieza(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh herramientas = entorno.Herramientas();
            string baseGuardado = BaseGuardado(entorno);

            // Act
            ResultadoComando r = await herramientas.EjecutarAsync(entorno.Destino, "seq 1 200000; echo error >&2; (exit 4)", timeoutSegundos: 120, esperarSegundos: 90, guardarSalida: true).ComoComando();
            string permisos = entorno.Root("stat -c '%a %U' \"$1\" \"$(dirname \"$2\")\" \"$2\"; wc -c < \"$2\"; tail -n 1 \"$2\"", baseGuardado, r.Archivo ?? "/nada");
            string tramo = await herramientas.LeerArchivoAsync(entorno.Destino, r.Archivo!, 199_999, 200_001);
            string directorio = r.Archivo![..r.Archivo!.LastIndexOf('/')];
            _ = await herramientas.DesconectarAsync(entorno.Destino);
            string tras = entorno.Root("[ -e \"$1\" ] && echo sigue || echo borrado; [ -d \"$2\" ] && echo base", directorio, baseGuardado);

            // Assert
            salida.WriteLine($"{r.Estado} {r.CodigoSalida} {r.Archivo} {r.Lineas} {r.Bytes}\n{permisos}");
            _ = (r.Estado, r.CodigoSalida).Should().Be((EstadoPeticionEnum.Completado, 4));
            _ = Regex.IsMatch(r.Archivo, $"^{Regex.Escape(baseGuardado)}/[0-9a-f]{{32}}/{r.Id}\\.out$").Should().BeTrue(r.Archivo);
            string[] lineas = permisos.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            string usuario = entorno.Servidor.Usuario;
            _ = lineas[..3].Should().Equal($"700 {usuario}", $"700 {usuario}", $"600 {usuario}");
            _ = r.Bytes.Should().Be(long.Parse(lineas[3].Trim(), CultureInfo.InvariantCulture));
            _ = lineas[4].Should().Be("error");
            _ = r.Lineas.Should().Be(200_001);
            _ = r.Salida.Should().Be("1\n2\n3\n4\n5\n");
            _ = tramo.Should().Be("[Líneas 199999-200001 de 200001]\n199999\n200000\nerror\n");
            _ = tras.Should().Be("borrado\nbase\n");
        }

        // RC3: la vista previa de una barra de progreso es lo último que mostró, también con el sed de busybox.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.Alpine)]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        public async Task GuardarSalida_BarraDeProgreso_VistaPreviaComoEnUnTerminal(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh herramientas = entorno.Herramientas();
            const string Comando = "printf 'a 10%%\\rb 20%%\\rc 30%%\\n'; for i in $(seq 1 200); do printf 'progreso %d%%\\r' $i; done; printf '\\r\\nfin\\n'";

            // Act
            ResultadoComando r = await herramientas.EjecutarAsync(entorno.Destino, Comando, timeoutSegundos: 120, esperarSegundos: 90, guardarSalida: true).ComoComando();

            // Assert
            _ = r.Salida.Should().Be("c 30%\nprogreso 200%\nfin\n");
        }

        // Directorio base creado antes por otro usuario (aquí root): con 1777 (el de prueba podría escribir en él) o con 700
        // (el modo coincide: solo el propietario lo delata). Error claro, el comando no se ejecuta y no se escribe nada dentro.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian, "1777")]
        [InlineData(ContenedorSudo.Alpine, "1777")]
        [InlineData(ContenedorSudo.Debian, "700")]
        [InlineData(ContenedorSudo.Alpine, "700")]
        [InlineData(ContenedorSudo.CentOs, "1777")]
        [InlineData(ContenedorSudo.CentOs, "700")]
        [InlineData(ContenedorSudo.Ubi, "1777")]
        [InlineData(ContenedorSudo.Ubi, "700")]
        public async Task GuardarSalida_BaseDeOtroUsuario_ErrorSinEscribir(string distro, string modo)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh herramientas = entorno.Herramientas();
            string baseGuardado = BaseGuardado(entorno);
            _ = entorno.Root("rm -rf -- \"$1\" && mkdir -m \"$2\" \"$1\"", baseGuardado, modo);
            string testigo = $"{entorno.DirectorioUsuario}/ejecutado";
            try
            {
                // Act
                ResultadoComando r = await herramientas.EjecutarAsync(entorno.Destino, $"touch {testigo}; echo x", esperarSegundos: 30, guardarSalida: true).ComoComando();
                string dentro = entorno.Root("ls -A \"$1\"; [ -e \"$2\" ] && echo ejecutado || true", baseGuardado, testigo);

                // Assert
                salida.WriteLine($"{r.Estado} '{r.Aviso}'");
                _ = r.Estado.Should().Be(EstadoPeticionEnum.Error);
                _ = r.Aviso.Should().StartWith("El comando NO se ejecutó").And.Contain(baseGuardado).And.Contain("otro usuario");
                _ = dentro.Should().BeEmpty();
            }
            finally
            {
                _ = entorno.Root("rm -rf -- \"$1\"", baseGuardado);
            }
        }

        // El directorio que contiene el base (en producción /tmp) sin el bit sticky y escribible por otros: cualquiera podría
        // renombrar el base y poner otro entre la comprobación y el uso, así que no se escribe nada; con el sticky, sí.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.Alpine)]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        public async Task GuardarSalida_PadreSinSticky_ErrorSinEscribir(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            string padre = $"{entorno.DirectorioRoot}/tmp_comun";
            _ = entorno.Root("mkdir -m 0777 \"$1\" && chmod 0777 \"$1\"", padre);
            OpcionesNativeSsh opciones = entorno.Servidor.Opciones() with { PrefijoGuardado = $"{padre}/native_ssh" };
            await using GestorSesiones gestor = entorno.Servidor.Gestor(opciones);
            HerramientasSsh herramientas = new(gestor, opciones);
            string testigo = $"{entorno.DirectorioUsuario}/ejecutado";

            // Act
            ResultadoComando sinSticky = await herramientas.EjecutarAsync(entorno.Destino, $"touch {testigo}", esperarSegundos: 30, guardarSalida: true).ComoComando();
            string dentro = entorno.Root("ls -A \"$1\"; [ -e \"$2\" ] && echo ejecutado || true", padre, testigo);
            _ = entorno.Root("chmod 1777 \"$1\"", padre);
            ResultadoComando conSticky = await herramientas.EjecutarAsync(entorno.Destino, "echo hola", esperarSegundos: 30, guardarSalida: true).ComoComando();

            // Assert
            salida.WriteLine($"{sinSticky.Estado} '{sinSticky.Aviso}'");
            _ = sinSticky.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = sinSticky.Aviso.Should().StartWith("El comando NO se ejecutó").And.Contain("bit sticky").And.Contain(padre);
            _ = dentro.Should().BeEmpty();
            _ = (conSticky.Estado, conSticky.Salida).Should().Be((EstadoPeticionEnum.Completado, "hola\n"));
            _ = conSticky.Archivo.Should().StartWith($"{padre}/native_ssh-{entorno.Servidor.Usuario}/");
        }

        // Barrido con 'find -mmin' (también el de busybox) y con bash 4.2: un resto de shell sin cambios en 24 h se borra al
        // crear el directorio de un shell; uno con un archivo reciente se queda, y uno que no es de un shell (aquí 'recv', como
        // la bandeja local de un native_ssh del mismo usuario en esa máquina), aunque lleve 24 h sin cambios, también.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.Alpine)]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        [InlineData(CentOs7)]
        public async Task GuardarSalida_BarreLosRestosViejos(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh herramientas = entorno.Herramientas();
            string baseGuardado = BaseGuardado(entorno);
            string viejo = $"{baseGuardado}/{new string('a', 32)}";
            string reciente = $"{baseGuardado}/{new string('b', 32)}";
            string ajeno = $"{baseGuardado}/recv";
            _ = entorno.Servidor.ComoUsuario("mkdir -p -m 700 \"$1\" && chmod 700 \"$1\" && mkdir -m 700 \"$2\" \"$3\" \"$4\" && echo v > \"$2/x.out\" && echo r > \"$3/x.out\" && echo b > \"$4/bajado.txt\" && touch -d '2020-01-01 00:00' \"$2/x.out\" \"$2\" \"$3\" \"$4/bajado.txt\" \"$4\"", baseGuardado, viejo, reciente, ajeno);

            // Act
            ResultadoComando r = await herramientas.EjecutarAsync(entorno.Destino, "echo hola", esperarSegundos: 30, guardarSalida: true).ComoComando();
            string quedan = entorno.Root("[ -e \"$1\" ] && echo viejo; [ -e \"$2\" ] && echo reciente; [ -e \"$3/bajado.txt\" ] && echo ajeno; true", viejo, reciente, ajeno);

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Aviso);
            _ = quedan.Should().Be("reciente\najeno\n");
        }

        // Con una ACL por defecto en el directorio que contiene el base (aquí uno del usuario con 1777, como /tmp): el busybox
        // de Alpine no la muestra en 'ls -ld' y el base se acepta; los chmod explícitos tras crear (700 y 600) dejan la máscara
        // sin permisos ('mask::---': ninguna entrada con nombre da acceso) y 'other' sin permisos en el base, el directorio
        // del shell y el archivo (la ACL por defecto anula la umask al crear el archivo: sin el chmod quedaba 'other::rw-').
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Alpine)]
        public async Task GuardarSalida_AclPorDefectoEnElPadre_LaMascaraQuedaSinPermisos(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            string padre = $"{entorno.DirectorioUsuario}/tmp_acl";
            _ = entorno.Servidor.ComoUsuario("mkdir -m 1777 \"$1\" && chmod 1777 \"$1\" && setfacl -d -m u:nobody:rwx \"$1\"", padre);
            OpcionesNativeSsh opciones = entorno.Servidor.Opciones() with { PrefijoGuardado = $"{padre}/native_ssh" };
            await using GestorSesiones gestor = entorno.Servidor.Gestor(opciones);
            HerramientasSsh herramientas = new(gestor, opciones);
            string baseGuardado = $"{padre}/native_ssh-{entorno.Servidor.Usuario}";

            // Act
            ResultadoComando r = await herramientas.EjecutarAsync(entorno.Destino, "echo hola", esperarSegundos: 30, guardarSalida: true).ComoComando();
            string acl = entorno.Root("for f in \"$1\" \"$(dirname \"$2\")\" \"$2\"; do getfacl -p \"$f\" | grep -E '^(mask|other)::' | tr '\\n' ' '; echo; done", baseGuardado, r.Archivo ?? "/nada");

            // Assert
            salida.WriteLine($"{r.Estado} '{r.Aviso}'\n{acl}");
            _ = (r.Estado, r.Salida).Should().Be((EstadoPeticionEnum.Completado, "hola\n"));
            _ = acl.Split('\n', StringSplitOptions.RemoveEmptyEntries).Should().Equal("mask::--- other::--- ", "mask::--- other::--- ", "mask::--- other::--- ");
        }

        // Con POSIXLY_CORRECT, GNU no permuta las opciones: 'chmod 600 -- f' toma '--' por un archivo y fallaba con un motivo
        // falso sin ejecutar el comando.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.Alpine)]
        public async Task GuardarSalida_ConPosixlyCorrect_EjecutaElComando(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh herramientas = entorno.Herramientas();
            ResultadoComando exportado = await herramientas.EjecutarAsync(entorno.Destino, "export POSIXLY_CORRECT=1", esperarSegundos: 30).ComoComando();
            _ = exportado.CodigoSalida.Should().Be(0);

            // Act
            ResultadoComando r = await herramientas.EjecutarAsync(entorno.Destino, "echo hola", esperarSegundos: 30, guardarSalida: true).ComoComando();

            // Assert
            salida.WriteLine($"{r.Estado} '{r.Aviso}'");
            _ = (r.Estado, r.Salida).Should().Be((EstadoPeticionEnum.Completado, "hola\n"));
        }
    }
}
