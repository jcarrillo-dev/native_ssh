using System.Linq;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // Un 'exit' en ~/.bashrc donde lo ejecuta todo comando que lanza sshd (en Debian, delante de su comprobación de shell
    // interactivo; en la familia Red Hat, cuyo ~/.bashrc de serie no la tiene, al final): el shell de login sale antes del
    // programa de los canales exec (ConstructorComandoExec), con código 0 y sin escribir nada. Ningún canal exec debe dar
    // por hecho lo que no se hizo: la casa no se guarda, las salidas guardadas y el temporal de una subida no se dan por
    // borrados, la vista previa dice por qué falta y los trozos de una transferencia fallan diciendo la causa. El
    // ~/.bashrc del usuario de prueba se restaura siempre al terminar.
    public sealed partial class ContenedorSudoTests
    {
        private const string MensajeShellSinPrograma = "terminó antes de ejecutar la orden de native_ssh";

        private static string RutaBashrc(Entorno entorno) => $"/home/{entorno.Servidor.Usuario}/.bashrc";

        // Guarda el ~/.bashrc del usuario de prueba en /root/ns_bashrc (lo devuelve RestaurarBashrc).
        private static void GuardarBashrc(Entorno entorno) => _ = entorno.Root("cp -p \"$1\" /root/ns_bashrc", RutaBashrc(entorno));

        private static void RestaurarBashrc(Entorno entorno) => _ = entorno.Root("[ ! -e /root/ns_bashrc ] || { cp -p /root/ns_bashrc \"$1\" && rm -f /root/ns_bashrc; }", RutaBashrc(entorno));

        // Como root: guarda ~/.bashrc y le pone 'linea' donde la ejecuta todo comando de sshd.
        private static void RomperBashrc(Entorno entorno, string linea = "exit")
        {
            GuardarBashrc(entorno);
            _ = entorno.Root(entorno.Servidor.IsDebian
                ? "t=$(mktemp) && { printf '%s\\n' \"$2\"; cat \"$1\"; } > \"$t\" && cat \"$t\" > \"$1\" && rm -f \"$t\""
                : "printf '%s\\n' \"$2\" >> \"$1\"", RutaBashrc(entorno), linea);
        }

        // Lo mismo, como orden del propio usuario (para ejecutarla por ssh_exec con el shell ya abierto).
        private static string OrdenRomperBashrc(Entorno entorno) => entorno.Servidor.IsDebian
            ? "t=$(mktemp) && { printf 'exit\\n'; cat ~/.bashrc; } > \"$t\" && cat \"$t\" > ~/.bashrc && rm -f \"$t\""
            : "printf 'exit\\n' >> ~/.bashrc";

        // La casa ($HOME, para '~') no se guarda con lo que escribió el perfil antes de salir: error y, con el perfil ya
        // reparado, '~' es el $HOME de verdad.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        public async Task PerfilExit_Casa_ErrorYNoGuardaLaRutaFalsa(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas();
            RomperBashrc(entorno, "printf /ruta/falsa; exit");
            try
            {
                // Act
                Exception? roto = await Record.ExceptionAsync(() => h.LeerArchivoAsync(entorno.Destino, "~/.bashrc", 1, 1));
                string? casa = entorno.Gestor.ObtenerSesion(entorno.Destino).HomeDeLaConexion?.Directorio;
                RestaurarBashrc(entorno);
                string reparado = await h.LeerArchivoAsync(entorno.Destino, "~/.bashrc", 1, 1);

                // Assert
                _ = roto.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain(MensajeShellSinPrograma);
                _ = casa.Should().BeNull();
                _ = entorno.Gestor.ObtenerSesion(entorno.Destino).HomeDeLaConexion!.Directorio.Should().Be($"/home/{entorno.Servidor.Usuario}");
                _ = reparado.Should().StartWith("[Líneas 1-1 de ");
            }
            finally
            {
                RestaurarBashrc(entorno);
            }
        }

        // ssh_reset_shell no da por borradas las salidas guardadas si su borrado no dio señal de arrancar: ssh_disconnect lo
        // vuelve a intentar y dice que no se pudo comprobar si se borraron (sin ninguna marca de inicio no se sabe: el perfil
        // pudo cerrar las dos salidas en lugar de salir), y siguen en el servidor. Sin reset, lo mismo al desconectar.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian, true)]
        [InlineData(ContenedorSudo.Debian, false)]
        [InlineData(ContenedorSudo.CentOs, true)]
        [InlineData(ContenedorSudo.CentOs, false)]
        [InlineData(ContenedorSudo.Ubi, true)]
        [InlineData(ContenedorSudo.Ubi, false)]
        public async Task PerfilExit_SalidasGuardadas_NoSeDanPorBorradas(string distro, bool isConReset)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas();
            GuardarBashrc(entorno);
            string? directorio = null;
            try
            {
                ResultadoComando r = await h.EjecutarAsync(entorno.Destino, $"seq 1 3; {OrdenRomperBashrc(entorno)}", esperarSegundos: 30, guardarSalida: true).ComoComando();
                directorio = r.Archivo is { } archivo ? archivo[..archivo.LastIndexOf('/')] : null;

                // Act
                if (isConReset)
                    _ = h.ReiniciarShell(entorno.Destino);
                ResultadoAccion desconexion = await h.DesconectarAsync(entorno.Destino);
                string tras = entorno.Root("[ -e \"$1\" ] && echo sigue || echo borrado", directorio ?? "/nada");

                // Assert
                salida.WriteLine($"{r.Estado} {r.Archivo}\n{desconexion.Mensaje}");
                _ = (r.Estado, r.CodigoSalida).Should().Be((EstadoPeticionEnum.Completado, 0), r.Salida);
                _ = desconexion.Mensaje.Should().Contain("No se pudo comprobar si se borraron").And.NotContain("Se borraron del servidor");
                _ = tras.Should().Be("sigue\n");
            }
            finally
            {
                RestaurarBashrc(entorno);
                if (directorio is not null)
                    _ = entorno.Servidor.RootConCodigo("rm -rf -- \"$1\"", directorio);
            }
        }

        // La vista previa de guardarSalida (canal exec al terminar el comando) dice por qué falta, en lugar de una salida vacía.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        public async Task PerfilExit_VistaPreviaDeGuardarSalida_DiceQueNoSePudoLeer(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas();
            GuardarBashrc(entorno);
            string? directorio = null;
            try
            {
                // Act
                ResultadoComando r = await h.EjecutarAsync(entorno.Destino, $"seq 1 3; {OrdenRomperBashrc(entorno)}", esperarSegundos: 30, guardarSalida: true).ComoComando();
                directorio = r.Archivo is { } archivo ? archivo[..archivo.LastIndexOf('/')] : null;

                // Assert
                salida.WriteLine($"{r.Estado} {r.Lineas} «{r.Salida}» {r.Aviso}");
                _ = (r.Estado, r.Lineas).Should().Be((EstadoPeticionEnum.Completado, 3L));
                _ = r.Salida.Should().BeEmpty();
                _ = r.Aviso.Should().Contain("Sin vista previa").And.Contain(MensajeShellSinPrograma);
            }
            finally
            {
                RestaurarBashrc(entorno);
                if (directorio is not null)
                    _ = entorno.Servidor.RootConCodigo("rm -rf -- \"$1\"", directorio);
            }
        }

        // ssh_cancel de una subida por la vía exec: si el borrado del temporal no dio señal de arrancar, no dice que lo borró
        // (ni que no lo borró: no se puede saber); el temporal sigue en el servidor y ssh_status lo lista.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        public async Task PerfilExit_SubidaCancelada_NoDiceQueBorroElTemporal(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            (HerramientasSsh h, string bandeja) = HerramientasTransferencia(entorno, canales: 1, pausa: TimeSpan.FromSeconds(5));
            string subidas = $"/var/tmp/native_ssh-{entorno.Servidor.Usuario}/subidas";
            try
            {
                await File.WriteAllBytesAsync(Path.Combine(bandeja, "send", "a.bin"), Datos(4 * TrozoContenedor));
                ResultadoComando enCurso = await h.SubirArchivoAsync(entorno.Destino, "a.bin", $"{entorno.DirectorioUsuario}/a.bin", esperarSegundos: 0).ComoComando();
                await EsperasPrueba.EsperarHastaAsync(() => h.Estado().Transferencias!.Single(t => t.Id == enCurso.Id).Bytes > 0, TimeSpan.FromSeconds(30));
                RomperBashrc(entorno);

                // Act
                ResultadoComando cancelada = await FinAsync(h, await h.CancelarAsync(enCurso.Id).ComoComando());
                string restos = entorno.Servidor.ComoUsuario("ls -A \"$1\" 2>/dev/null; true", subidas);
                string[]? listados = h.Estado().Sesiones.Single().TemporalesSubida;

                // Assert
                salida.WriteLine($"{cancelada.Estado}: {cancelada.Salida}\n{cancelada.Aviso}");
                _ = cancelada.Estado.Should().Be(EstadoPeticionEnum.Cancelado);
                _ = $"{cancelada.Salida}\n{cancelada.Aviso}".Should().Contain("No se pudo comprobar si se borró lo subido").And.NotContain("Se borró lo subido");
                _ = restos.Should().NotBeEmpty("el temporal sigue en el servidor");
                _ = listados.Should().ContainSingle();
            }
            finally
            {
                RestaurarBashrc(entorno);
                _ = entorno.Servidor.RootConCodigo("rm -rf -- \"$1\"", subidas);
                Directory.Delete(bandeja, recursive: true);
            }
        }

        // Los trozos de una subida o una bajada por la vía exec: el que no llega a ejecutarse falla diciendo la causa. El
        // segundo trozo espera (en el envoltorio de su flujo, antes de abrir su canal) a que la prueba haya roto el perfil: con
        // una pausa fija entre trozos, bajo carga el 'podman exec' que lo rompe tardaba más que lo que quedaba de transferencia
        // y esta terminaba entera.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian, true)]
        [InlineData(ContenedorSudo.Debian, false)]
        [InlineData(ContenedorSudo.CentOs, true)]
        [InlineData(ContenedorSudo.CentOs, false)]
        [InlineData(ContenedorSudo.Ubi, true)]
        [InlineData(ContenedorSudo.Ubi, false)]
        public async Task PerfilExit_TrozosPorExec_FallanDiciendoLaCausa(string distro, bool isSubida)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            using ManualResetEventSlim perfilRoto = new();
            int trozos = 0;
            Stream TrasRomperElPerfil(Stream flujo) => Interlocked.Increment(ref trozos) > 1 && !perfilRoto.Wait(TimeSpan.FromSeconds(60))
                ? throw new TimeoutException("la prueba no rompió el perfil en 60 s")
                : flujo;
            (HerramientasSsh h, string bandeja) = isSubida
                ? HerramientasTransferencia(entorno, canales: 1, envolver: TrasRomperElPerfil)
                : HerramientasTransferencia(entorno, canales: 1, envolverDestino: TrasRomperElPerfil);
            string subidas = $"/var/tmp/native_ssh-{entorno.Servidor.Usuario}/subidas";
            try
            {
                byte[] datos = Datos(4 * TrozoContenedor);
                string ruta = $"{entorno.DirectorioUsuario}/t.bin";
                if (isSubida)
                    await File.WriteAllBytesAsync(Path.Combine(bandeja, "send", "t.bin"), datos);
                else
                {
                    string temporal = Path.Combine(Path.GetTempPath(), $"ns_cont_{Guid.NewGuid():N}");
                    await File.WriteAllBytesAsync(temporal, datos);
                    _ = ContenedorSudo_Copiar(entorno, temporal, ruta);
                    File.Delete(temporal);
                }

                ResultadoComando enCurso = isSubida
                    ? await h.SubirArchivoAsync(entorno.Destino, "t.bin", ruta, timeoutSegundos: 40, esperarSegundos: 0).ComoComando()
                    : await h.BajarArchivoAsync(entorno.Destino, ruta, "t.bin", timeoutSegundos: 40, esperarSegundos: 0).ComoComando();
                await EsperasPrueba.EsperarHastaAsync(() => h.Estado().Transferencias!.Single(t => t.Id == enCurso.Id).Bytes > 0, TimeSpan.FromSeconds(30));

                // Act
                System.Diagnostics.Stopwatch romper = System.Diagnostics.Stopwatch.StartNew();
                RomperBashrc(entorno);
                romper.Stop();
                perfilRoto.Set();
                ResultadoComando fin = await FinAsync(h, enCurso);

                // Assert
                salida.WriteLine($"perfil roto en {romper.ElapsedMilliseconds} ms; trozos empezados: {Volatile.Read(ref trozos)}");
                salida.WriteLine($"{fin.Estado}: {fin.Salida}\n{fin.Aviso}");
                _ = fin.Estado.Should().Be(EstadoPeticionEnum.Error);
                _ = $"{fin.Salida}\n{fin.Aviso}".Should().Contain(MensajeShellSinPrograma);
            }
            finally
            {
                RestaurarBashrc(entorno);
                _ = entorno.Servidor.RootConCodigo("rm -rf -- \"$1\"", subidas);
                Directory.Delete(bandeja, recursive: true);
            }
        }
    }
}
