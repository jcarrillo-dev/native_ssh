using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // RC2 y RC4, con el perfil real de Debian (login → ~/.profile → ~/.bashrc): un ~/.bashrc roto al final ('sleep', 'exit')
    // deja sin shell a ssh_exec, ssh_write_file y ssh_replace_file_content; el error dice que las lecturas siguen funcionando
    // y que ssh_reset_shell con sinPerfil=true abre un shell sin perfil, con el que se repara; un reset normal vuelve al
    // login (que exporta NS_PERFIL desde ~/.bashrc; el shell sin perfil no). El ~/.bashrc del usuario de prueba se
    // restaura al terminar.
    public sealed partial class ContenedorSudoTests
    {
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian, "sleep 20")]
        [InlineData(ContenedorSudo.Debian, "exit")]
        [InlineData(ContenedorSudo.Debian, "read -r ns_linea; sleep 20")]
        public async Task PerfilRoto_ErrorConLaSalidaYSinPerfilLoRepara(string distro, string linea)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            string bashrc = $"/home/{entorno.Servidor.Usuario}/.bashrc";
            _ = entorno.Root("cp -p \"$1\" /root/ns_bashrc && printf 'export NS_PERFIL=si\\n%s\\n' \"$2\" >> \"$1\"", bashrc, linea);
            try
            {
                OpcionesNativeSsh opciones = entorno.Servidor.Opciones() with { TimeoutInicializacionShell = TimeSpan.FromSeconds(6) };
                await using GestorSesiones gestor = entorno.Servidor.Gestor(opciones);
                HerramientasSsh h = new(gestor, opciones);

                // Act
                ResultadoComando roto = await h.EjecutarAsync(entorno.Destino, "echo hola", esperarSegundos: 60).ComoComando();
                NativeSshException escritura = (await FluentActions.Awaiting(() => h.EscribirArchivoAsync(entorno.Destino, $"{entorno.DirectorioUsuario}/x.txt", "x")).Should().ThrowAsync<NativeSshException>()).Which;
                string leido = await h.LeerArchivoAsync(entorno.Destino, bashrc, -1);
                _ = h.ReiniciarShell(entorno.Destino, sinPerfil: true);
                ResultadoEscritura reparado = await h.ReemplazarContenidoArchivoAsync(entorno.Destino, bashrc, linea + "\n", "");
                ResultadoComando sinPerfil = await h.EjecutarAsync(entorno.Destino, "echo \"perfil=${NS_PERFIL:-no}\"", esperarSegundos: 30).ComoComando();
                _ = h.ReiniciarShell(entorno.Destino);
                ResultadoComando login = await h.EjecutarAsync(entorno.Destino, "echo \"perfil=${NS_PERFIL:-no}\"", esperarSegundos: 60).ComoComando();

                // Assert
                salida.WriteLine($"{roto.Estado}: {roto.Aviso}\n{escritura.Message}");
                _ = roto.Estado.Should().Be(EstadoPeticionEnum.Error);
                _ = roto.Aviso.Should().Contain("ssh_exec, ssh_write_file, ssh_replace_file_content, ssh_set_cwd y la colocación de ssh_upload_file").And.Contain("siguen funcionando").And.Contain("sinPerfil=true");
                _ = escritura.Message.Should().Contain("ssh_exec, ssh_write_file, ssh_replace_file_content, ssh_set_cwd y la colocación de ssh_upload_file").And.Contain("sinPerfil=true").And.Contain("no se ha modificado");
                _ = leido.Should().EndWith(linea + "\n");
                _ = reparado.Reemplazos.Should().Be(1);
                _ = (sinPerfil.Estado, sinPerfil.Salida).Should().Be((EstadoPeticionEnum.Completado, "perfil=no\n"));
                _ = (login.Estado, login.Salida).Should().Be((EstadoPeticionEnum.Completado, "perfil=si\n"));
            }
            finally
            {
                _ = entorno.Root("cp -p /root/ns_bashrc \"$1\" && rm -f /root/ns_bashrc", bashrc);
            }
        }

        // Límite de la familia Red Hat (medido en CentOS Stream 10 y UBI 9): su bash lee ~/.bashrc en todo '-c' que lanza sshd
        // (con y sin pseudoterminal) y el ~/.bashrc de serie no comprueba si el shell es interactivo, así que lo que se añada
        // al final se ejecuta en cada comando, también en el shell sin perfil (ssh_reset_shell con sinPerfil=true), que no lo
        // puede evitar (el error lo dice). Con 'sleep 20', las lecturas siguen funcionando (con 'exit', dan un error que lo
        // dice: PerfilExit_Lecturas_ElShellSaleAntesDelScript). El ~/.bashrc del usuario de prueba se restaura al terminar.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.CentOs, "exit")]
        [InlineData(ContenedorSudo.Ubi, "exit")]
        [InlineData(ContenedorSudo.CentOs, "sleep 20")]
        [InlineData(ContenedorSudo.Ubi, "sleep 20")]
        public async Task PerfilRoto_FamiliaRedHat_ElBashrcSeLeeEnTodoComando_SinPerfilNoLoEvita(string distro, string linea)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            string bashrc = $"/home/{entorno.Servidor.Usuario}/.bashrc";
            _ = entorno.Root("cp -p \"$1\" /root/ns_bashrc && printf 'export NS_PERFIL=si\\n%s\\n' \"$2\" >> \"$1\"", bashrc, linea);
            try
            {
                OpcionesNativeSsh opciones = entorno.Servidor.Opciones() with { TimeoutInicializacionShell = TimeSpan.FromSeconds(6) };
                await using GestorSesiones gestor = entorno.Servidor.Gestor(opciones);
                HerramientasSsh h = new(gestor, opciones);

                // Act
                ResultadoComando roto = await h.EjecutarAsync(entorno.Destino, "echo hola", esperarSegundos: 60).ComoComando();
                _ = h.ReiniciarShell(entorno.Destino, sinPerfil: true);
                Exception? reparacion = await Record.ExceptionAsync(() => h.ReemplazarContenidoArchivoAsync(entorno.Destino, bashrc, linea + "\n", ""));
                string leido = linea == "exit" ? string.Empty : await h.LeerArchivoAsync(entorno.Destino, bashrc, -1);

                // Assert
                salida.WriteLine($"{roto.Estado}: {roto.Aviso}\nreparación: {reparacion?.Message ?? "sin error"}");
                _ = roto.Estado.Should().Be(EstadoPeticionEnum.Error);
                _ = reparacion.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("Este shell ya era SIN PERFIL").And.Contain("sí puede serlo de ~/.bashrc").And.Contain("familia Red Hat");
                _ = entorno.Root("tail -n 1 \"$1\"", bashrc).Should().Be(linea + "\n", "no se ha podido reparar");
                if (linea != "exit")
                    _ = leido.Should().EndWith(linea + "\n");
            }
            finally
            {
                _ = entorno.Root("cp -p /root/ns_bashrc \"$1\" && rm -f /root/ns_bashrc", bashrc);
            }
        }

        // Con un 'exit' en ~/.bashrc donde lo ejecuta todo comando de sshd (en Debian, delante de su comprobación de shell
        // interactivo; en la familia Red Hat, al final), el shell de login sale antes del script de los canales exec: las
        // lecturas dan un error que lo dice, nunca «vacío» ni «no se encontraron» (hasta la v2.5 respondían así, sin error,
        // también en el paquete 2.0.0). Tampoco el shell de ssh_exec se abre, ni con sinPerfil=true: lo que dice el error.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        public async Task PerfilExit_Lecturas_ElShellSaleAntesDelScript_ErrorQueLoDice(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas();
            RomperBashrc(entorno);
            try
            {
                // Act
                Exception? lectura = await Record.ExceptionAsync(() => h.LeerArchivoAsync(entorno.Destino, "/etc/os-release"));
                Exception? busqueda = await Record.ExceptionAsync(() => h.BuscarAsync(entorno.Destino, "ID", "/etc/os-release"));
                Exception? porNombre = await Record.ExceptionAsync(() => h.BuscarPorNombreAsync(entorno.Destino, "os-release", "/etc", profundidadMax: 1));
                Exception? directorios = await Record.ExceptionAsync(() => h.ListarDirectoriosAsync(entorno.Destino, "/"));
                _ = h.ReiniciarShell(entorno.Destino, sinPerfil: true);
                ResultadoComando sinPerfil = await h.EjecutarAsync(entorno.Destino, "echo hola", esperarSegundos: 30).ComoComando();

                // Assert
                Exception?[] errores = [lectura, busqueda, porNombre, directorios];
                _ = errores.Should().AllBeOfType<NativeSshException>();
                foreach (Exception? error in errores)
                    _ = error!.Message.Should().Contain(MensajeShellSinPrograma).And.Contain("~/.bashrc");
                _ = sinPerfil.Estado.Should().Be(EstadoPeticionEnum.Error, sinPerfil.Aviso);
            }
            finally
            {
                RestaurarBashrc(entorno);
            }
        }

        // Un ~/.bashrc que escribe en stdout sin salir (un 'echo' donde lo ejecuta todo comando de sshd): ssh_read_file y
        // ssh_search descartan lo que va delante de su marca, así que no se toma por el contenido ni por una coincidencia.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        public async Task PerfilConEco_LecturaYBusqueda_SinElEcoDelPerfil(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas();
            string archivo = $"{entorno.DirectorioUsuario}/a.txt";
            _ = entorno.Servidor.ComoUsuario("printf 'uno\\ndos\\n' > \"$1\"", archivo);
            RomperBashrc(entorno, "echo Bienvenido-al-servidor");
            try
            {
                // Act
                string leido = await h.LeerArchivoAsync(entorno.Destino, archivo);
                string encontrado = await h.BuscarAsync(entorno.Destino, "dos", archivo);

                // Assert
                _ = leido.Should().Be("[Líneas 1-2 de 2]\nuno\ndos\n");
                _ = encontrado.Should().StartWith($"{archivo}:2:dos\n").And.NotContain("Bienvenido");
            }
            finally
            {
                RestaurarBashrc(entorno);
            }
        }

        // B.ii: con el 'echo' del perfil en stdout, '~' es el $HOME de verdad (antes, «$HOME no es una ruta absoluta»), la
        // bajada por exec trae el archivo tal cual (antes, el eco delante: más bytes que el trozo) y el primer nombre de
        // ssh_find y ssh_list_dir no lleva el eco pegado. El adaptador recorta stdout hasta la marca de inicio del programa.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        public async Task PerfilConEco_Casa_EsElHomeDeVerdad(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas();
            RomperBashrc(entorno, "echo Bienvenido-al-servidor");
            try
            {
                // Act
                string leido = await h.LeerArchivoAsync(entorno.Destino, "~/.bashrc", 1, 1);

                // Assert
                _ = leido.Should().StartWith("[Líneas 1-1 de ");
                _ = entorno.Gestor.ObtenerSesion(entorno.Destino).HomeDeLaConexion!.Directorio.Should().Be($"/home/{entorno.Servidor.Usuario}");
            }
            finally
            {
                RestaurarBashrc(entorno);
            }
        }

        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        public async Task PerfilConEco_BajadaPorExec_ElArchivoTalCual(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            (HerramientasSsh h, string bandeja) = HerramientasTransferencia(entorno, canales: 1);
            byte[] datos = Datos((2 * TrozoContenedor) + 77);
            string temporal = Path.Combine(Path.GetTempPath(), $"ns_cont_{Guid.NewGuid():N}");
            await File.WriteAllBytesAsync(temporal, datos);
            _ = ContenedorSudo_Copiar(entorno, temporal, $"{entorno.DirectorioUsuario}/b.bin");
            File.Delete(temporal);
            RomperBashrc(entorno, "echo Bienvenido-al-servidor");
            try
            {
                // Act
                ResultadoComando bajada = await FinAsync(h, await h.BajarArchivoAsync(entorno.Destino, $"{entorno.DirectorioUsuario}/b.bin", "b.bin", esperarSegundos: 0).ComoComando());

                // Assert
                _ = bajada.Estado.Should().Be(EstadoPeticionEnum.Completado, $"{bajada.Salida} {bajada.Aviso}");
                _ = (await File.ReadAllBytesAsync(Path.Combine(bandeja, "recv", "b.bin"))).Should().Equal(datos);
            }
            finally
            {
                RestaurarBashrc(entorno);
                Directory.Delete(bandeja, recursive: true);
            }
        }

        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        public async Task PerfilConEco_FindYListDir_ElPrimerNombreSinElEco(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas();
            _ = entorno.Servidor.ComoUsuario(": > \"$1/a.txt\" && : > \"$1/b.txt\"", entorno.DirectorioUsuario);
            RomperBashrc(entorno, "echo Bienvenido-al-servidor");
            try
            {
                // Act
                string porNombre = await h.BuscarPorNombreAsync(entorno.Destino, "*.txt", entorno.DirectorioUsuario);
                string listado = await h.ListarDirectoriosAsync(entorno.Destino, entorno.DirectorioUsuario, incluirArchivos: true);

                // Assert
                _ = porNombre.Should().Be("a.txt\nb.txt");
                _ = listado.Should().Be("a.txt\nb.txt");
            }
            finally
            {
                RestaurarBashrc(entorno);
            }
        }
    }
}
