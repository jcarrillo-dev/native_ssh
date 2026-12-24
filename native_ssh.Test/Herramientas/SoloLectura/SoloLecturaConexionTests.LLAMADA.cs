using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas.SoloLectura
{
    // Cada llamada va atada a la sesión que resolvió al entrar, de principio a fin: el $HOME de '~', la espera a los
    // ssh_set_cwd, la validación y el export de ssh_set_cwd, la lectura y la escritura de ssh_replace_file_content y las
    // salidas guardadas de ssh_search van por esa instancia. Si ssh_disconnect la cierra o la configuración de ssh lleva el
    // destino a otra conexión en medio, la llamada falla sin crear ni conectar otra sesión, sin enviarle nada y sin mezclar
    // datos de las dos (el $HOME de un usuario nunca llega a la sesión de otro).
    public sealed partial class SoloLecturaConexionTests
    {
        private static string ConfigWebConIdentidad(string llave) =>
            $"Host prod\n  HostName 10.0.0.5\nHost web\n  HostName 10.0.0.7\n  IdentityFile {llave}\nHost *\n  User ana\n";

        private string NuevaLlave(string nombre)
        {
            string llave = Path.Combine(_directorio, nombre);
            File.WriteAllText(llave, "llave");
            return llave;
        }

        private void EscribirConfig(string texto) => File.WriteAllText(Path.Combine(_directorio, "config"), texto);

        // ssh_disconnect cuando ssh_set_cwd ya validó el directorio y va a exportarlo: el export no abre otra sesión ni fija
        // nada en ella.
        [Fact]
        public async Task SetCwd_DisconnectEntreValidacionYExport_NoCreaOtraSesionNiFijaNada()
        {
            int validado = 0;
            int hecho = 0;
            HerramientasSsh herramientas = Crear("10.0.0.5", antesDeResolver: () =>
            {
                if (Volatile.Read(ref validado) == 1 && Interlocked.Exchange(ref hecho, 1) == 0)
                    _ = _gestor!.DesconectarAsync("web").GetAwaiter().GetResult();
            });
            _ = (await herramientas.FijarDirectorioAsync("web", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            _alRecibir = comando =>
            {
                if (comando.Contains("pwd -P", StringComparison.Ordinal) && comando.Contains("ruta='/proyecto/b'", StringComparison.Ordinal))
                    _ = Interlocked.Exchange(ref validado, 1);
            };

            _ = await FluentActions.Awaiting(() => herramientas.FijarDirectorioAsync("web", "/proyecto/b")).Should().ThrowAsync<NativeSshException>();

            _ = Volatile.Read(ref hecho).Should().Be(1, "ssh_disconnect se lanzó entre la validación y la fijación");
            _ = _fabrica.Conexiones.Should().Be(1, "tras ssh_disconnect no se abre otra conexión para la fijación");
            _ = _gestor!.ListarSesiones().Should().BeEmpty("no queda ninguna sesión creada por la llamada");
            _ = _fabrica.Ultima!.Fijaciones("/proyecto/b").Should().Be(0);
        }

        // La identidad del alias cambia mientras corre la validación: el export no va a la sesión nueva (ni la crea) y la de la
        // validación sigue en su directorio.
        [Fact]
        public async Task SetCwd_CambioDeIdentidadEntreValidacionYExport_NoExportaEnOtraSesion()
        {
            string llave = NuevaLlave("id_dos");
            HerramientasSsh herramientas = Crear("10.0.0.5");
            _ = (await herramientas.FijarDirectorioAsync("web", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            SesionShell primera = _gestor!.ListarSesiones().Single();
            _alRecibir = comando =>
            {
                if (comando.Contains("pwd -P", StringComparison.Ordinal) && comando.Contains("ruta='/proyecto/b'", StringComparison.Ordinal))
                    EscribirConfig(ConfigWebConIdentidad(llave));
            };

            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.FijarDirectorioAsync("web", "/proyecto/b")).Should().ThrowAsync<NativeSshException>()).Which;

            _ = _fabrica.Conexiones.Should().Be(1);
            _ = _gestor.ListarSesiones().Should().ContainSingle().Which.Should().BeSameAs(primera);
            _ = primera.DirectorioTrabajo.Should().Be("/proyecto/a");
            _ = _fabrica.Ultima!.Fijaciones("/proyecto/b").Should().Be(0);
            _ = error.Message.Should().Contain("/proyecto/a");
        }

        // La identidad cambia mientras la fijación corre en la sesión de la llamada: native_ssh no fija el directorio en
        // ninguna sesión (en el shell no queda nada que deshacer: E entra en el de native_ssh antes de cada comando) y la
        // respuesta no da el cambio por hecho. Antes lo fijaba en esa sesión, cuyo shell ya había exportado __NS_CWD.
        [Fact]
        public async Task SetCwd_CambioDeIdentidadDuranteLaFijacion_NoFijaEnNingunaSesion()
        {
            string llave = NuevaLlave("id_dos");
            HerramientasSsh herramientas = Crear("10.0.0.5");
            _ = (await herramientas.FijarDirectorioAsync("web", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");
            SesionShell primera = _gestor!.ListarSesiones().Single();
            ConexionFalsa conexion = _fabrica.Ultima!;
            _alRecibir = comando =>
            {
                if (comando == ConexionFalsa.ComandoFijacion && CanalFalso.DirectorioEnCurso == "/srv/nuevo")
                    EscribirConfig(ConfigWebConIdentidad(llave));
            };

            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.FijarDirectorioAsync("web", "/srv/nuevo")).Should().ThrowAsync<NativeSshException>()).Which;

            _ = error.Message.Should().StartWith("No se ha fijado el directorio de trabajo: el destino lleva ahora a otra conexión");
            _ = _fabrica.Conexiones.Should().Be(1);
            _ = _gestor.ListarSesiones().Should().ContainSingle().Which.Should().BeSameAs(primera);
            _ = conexion.Fijaciones("/srv/nuevo").Should().Be(1, "la fijación llegó al shell de la sesión de la llamada");
            _ = primera.DirectorioTrabajo.Should().Be("/proyecto/a", "no se fija en ninguna sesión");
            _alRecibir = null;
            EscribirConfig("Host prod\n  HostName 10.0.0.5\nHost web\n  HostName 10.0.0.7\nHost *\n  User ana\n");
            _ = await EjecutarHastaTerminar(herramientas, "web");
            _ = conexion.ComandosConDirectorio.Last().Should().Be("[en /proyecto/a]\ntouch marca", "el comando siguiente corre en el directorio de native_ssh, que no cambió");
        }

        // Destino de solo lectura (sin shell): ssh_disconnect mientras se valida por el canal exec. No se recrea la sesión.
        [Fact]
        public async Task SetCwdSoloLectura_DisconnectDuranteLaValidacion_NoRecreaLaSesion()
        {
            HerramientasSsh herramientas = Crear("10.0.0.7");
            _ = await herramientas.LeerArchivoAsync("web", "/etc/hostname");
            _alRecibir = comando =>
            {
                if (comando.Contains("pwd -P", StringComparison.Ordinal))
                    _ = _gestor!.DesconectarAsync("web").GetAwaiter().GetResult();
            };

            _ = await FluentActions.Awaiting(() => herramientas.FijarDirectorioAsync("web", "/srv/solo_lectura")).Should().ThrowAsync<NativeSshException>();

            _ = _gestor!.ListarSesiones().Should().BeEmpty();
            _ = _fabrica.Conexiones.Should().Be(1);
        }

        // ssh_set_cwd(destinoDeSoloLectura, "") sin sesión: ya está en $HOME y no se crea ninguna.
        [Fact]
        public async Task SetCwdSoloLectura_VueltaAHomeSinSesion_NoCreaSesion()
        {
            HerramientasSsh herramientas = Crear("10.0.0.5");

            ResultadoDirectorioTrabajo resultado = await herramientas.FijarDirectorioAsync("prod", "");

            _ = resultado.Directorio.Should().BeNull();
            _ = _gestor!.ListarSesiones().Should().BeEmpty();
            _ = _fabrica.Conexiones.Should().Be(0);
        }

        // ssh_replace_file_content con ruta absoluta o con '~': la identidad del alias cambia (a otra máquina) entre la lectura
        // y la escritura. La escritura no va a la otra sesión ni la crea.
        [Theory]
        [InlineData("/tmp/abs.txt")]
        [InlineData("~/abs.txt")]
        public async Task ReemplazoAbsolutoOConTilde_CambioDeIdentidadEntreLecturaYEscritura_NoEscribeEnOtraSesion(string ruta)
        {
            string llave = NuevaLlave("id_dos");
            _guionExtra = comando => FabricaFalsa.IdBloqueHome(comando) is { } idHome ? new RespuestaFalsa(FabricaFalsa.BloqueHome(idHome, "/home/ana", "/home/ana"), IsSinMarcaLectura: true) : null;
            HerramientasSsh herramientas = Crear("10.0.0.5", antesDeEncolarReemplazo: fase =>
            {
                if (fase == "escritura")
                    EscribirConfig($"Host prod\n  HostName 10.0.0.5\nHost web\n  HostName 10.0.0.8\n  IdentityFile {llave}\nHost *\n  User ana\n");
                return Task.CompletedTask;
            });

            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.ReemplazarContenidoArchivoAsync("web", ruta, "hola", "adios")).Should().ThrowAsync<NativeSshException>()).Which;

            string rutaExpandida = ruta.StartsWith('~') ? "/home/ana/abs.txt" : ruta;
            _ = _fabrica.Conexiones.Should().Be(1);
            _ = _gestor!.ListarSesiones().Should().ContainSingle();
            _ = _fabrica.Ultima!.Comandos.Should().NotContain(c => c.Contains(rutaExpandida, StringComparison.Ordinal) && !c.Contains("cat -- \"$ruta\" | base64", StringComparison.Ordinal), "solo se envió la lectura");
            _ = error.Message.Should().Contain($"'{rutaExpandida}' no se ha modificado");
        }

        // Lo mismo con ssh_disconnect entre la lectura y la escritura: no reconecta ni deja sesión.
        [Theory]
        [InlineData("/tmp/abs.txt")]
        [InlineData("~/abs.txt")]
        public async Task ReemplazoAbsolutoOConTilde_DisconnectEntreLecturaYEscritura_NoReconecta(string ruta)
        {
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _guionExtra = comando => FabricaFalsa.IdBloqueHome(comando) is { } idHome ? new RespuestaFalsa(FabricaFalsa.BloqueHome(idHome, "/home/ana", "/home/ana"), IsSinMarcaLectura: true) : null;
            HerramientasSsh? herramientas = null;
            herramientas = Crear("10.0.0.5", isConConfiguracion: false, antesDeEncolarReemplazo: async fase =>
            {
                if (fase == "escritura")
                    _ = await herramientas!.DesconectarAsync("ventana.ejemplo");
            });

            _ = await FluentActions.Awaiting(() => herramientas.ReemplazarContenidoArchivoAsync("ventana.ejemplo", ruta, "hola", "adios")).Should().ThrowAsync<NativeSshException>();

            _ = _fabrica.Conexiones.Should().Be(1);
            _ = _gestor!.ListarSesiones().Should().BeEmpty();
        }

        // Ruta relativa con un ssh_set_cwd en curso: si ssh_disconnect cierra la sesión mientras la llamada lo espera, no sigue
        // en una sesión nueva en $HOME (otro archivo).
        [Fact]
        public async Task ReemplazoRelativo_DisconnectMientrasEsperaUnSetCwd_NoAbreOtraSesion()
        {
            // Sin solo lectura configurado, nada espera antes de la espera al ssh_set_cwd: la llamada ya está en ella al volver.
            HerramientasSsh herramientas = Crear("");
            _ = (await herramientas.FijarDirectorioAsync("web", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");

            Task<ResultadoEscritura> reemplazo;
            using (_gestor!.CambiosDirectorio.Iniciar(_gestor.ParsearDestino("web").ClaveSesion))
            {
                reemplazo = herramientas.ReemplazarContenidoArchivoAsync("web", "rel.txt", "hola", "adios");
                _ = reemplazo.IsCompleted.Should().BeFalse("espera al ssh_set_cwd en curso");
                _ = await herramientas.DesconectarAsync("web");
            }

            _ = await FluentActions.Awaiting(() => reemplazo.WaitAsync(Limite)).Should().ThrowAsync<NativeSshException>();
            _ = _fabrica.Conexiones.Should().Be(1);
            _ = _gestor.ListarSesiones().Should().BeEmpty();
        }

        // ssh_write_file con ruta relativa: lo mismo.
        [Fact]
        public async Task EscrituraRelativa_DisconnectMientrasEsperaUnSetCwd_NoAbreOtraSesion()
        {
            HerramientasSsh herramientas = Crear("");
            _ = (await herramientas.FijarDirectorioAsync("web", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");

            Task<ResultadoEscritura> escritura;
            using (_gestor!.CambiosDirectorio.Iniciar(_gestor.ParsearDestino("web").ClaveSesion))
            {
                escritura = herramientas.EscribirArchivoAsync("web", "rel_escrito.txt", "x", overwrite: true);
                _ = escritura.IsCompleted.Should().BeFalse("espera al ssh_set_cwd en curso");
                _ = await herramientas.DesconectarAsync("web");
            }

            _ = await FluentActions.Awaiting(() => escritura.WaitAsync(Limite)).Should().ThrowAsync<NativeSshException>();
            _ = _fabrica.Conexiones.Should().Be(1);
            _ = _gestor.ListarSesiones().Should().BeEmpty();
            _ = ComandosEnviados("rel_escrito.txt").Should().Be(0);
        }

        // ssh_exec con un ssh_set_cwd en curso: ssh_disconnect mientras espera. El comando no corre en una sesión nueva en $HOME.
        [Fact]
        public async Task Exec_DisconnectMientrasEsperaUnSetCwd_NoAbreOtraSesion()
        {
            // Sin solo lectura configurado, nada espera antes de la espera al ssh_set_cwd: la llamada ya está en ella al volver.
            HerramientasSsh herramientas = Crear("");
            _ = (await herramientas.FijarDirectorioAsync("web", "/proyecto/a")).Directorio.Should().Be("/proyecto/a");

            Task<ResultadoComando> exec;
            using (CambioDirectorio cambio = _gestor!.CambiosDirectorio.Iniciar(_gestor.ParsearDestino("web").ClaveSesion))
            {
                exec = herramientas.EjecutarAsync("web", "touch sin_sesion", esperarSegundos: 10).ComoComando();
                _ = exec.IsCompleted.Should().BeFalse("espera al ssh_set_cwd en curso");
                _ = await herramientas.DesconectarAsync("web");
                // El ssh_set_cwd simulado se fija: sin la marca, lo que lo esperaba no se enviaría.
                cambio.MarcarFijado();
            }

            ResultadoComando resultado = await exec.WaitAsync(Limite);
            _ = resultado.Estado.Should().Be(EstadoPeticionEnum.Error);
            _ = _fabrica.Conexiones.Should().Be(1);
            _ = _gestor.ListarSesiones().Should().BeEmpty();
            _ = ComandosEnviados("touch sin_sesion").Should().Be(0);
        }

        // El usuario del alias cambia (mismo servidor, misma huella) mientras se lee $HOME para '~': ese $HOME se queda en la
        // sesión que lo leyó; la del otro usuario lee el suyo.
        [Fact]
        public async Task Tilde_CambioDeUsuarioDelAliasMientrasSeLeeHome_NoLlegaAlaSesionDelOtro()
        {
            _fabrica.HuellaHost = "ssh-ed25519 SHA256:misma-maquina";
            ConcurrentQueue<string> enviados = new();
            HerramientasSsh herramientas = Crear("10.0.0.5");
            _alRecibir = enviados.Enqueue;
            _guionExtra = comando =>
            {
                if (FabricaFalsa.IdBloqueHome(comando) is null)
                    return null;
                EscribirConfig("Host prod\n  HostName 10.0.0.5\nHost web\n  HostName 10.0.0.7\n  User pedro\nHost *\n  User ana\n");
                return new RespuestaFalsa(FabricaFalsa.BloqueHome(FabricaFalsa.IdBloqueHome(comando)!, "/home/ana", "/home/ana"), IsSinMarcaLectura: true);
            };

            _ = await FluentActions.Awaiting(() => herramientas.LeerArchivoAsync("web", "~/uno.txt")).Should().ThrowAsync<NativeSshException>();
            _guionExtra = comando => FabricaFalsa.IdBloqueHome(comando) is { } idHome ? new RespuestaFalsa(FabricaFalsa.BloqueHome(idHome, "/home/pedro", "/home/pedro"), IsSinMarcaLectura: true) : null;
            _ = await herramientas.LeerArchivoAsync("web", "~/dos.txt");

            SesionShell pedro = _gestor!.ListarSesiones().Single(s => s.Destino.Usuario == "pedro");
            SesionShell ana = _gestor.ListarSesiones().Single(s => s.Destino.Usuario == "ana");
            _ = pedro.HomeDeLaConexion!.Directorio.Should().Be("/home/pedro");
            _ = ana.HomeDeLaConexion!.Directorio.Should().Be("/home/ana");
            _ = enviados.Should().NotContain(c => c.Contains("/home/ana/", StringComparison.Ordinal), "ninguna lectura usa el $HOME de ana");
            _ = enviados.Should().Contain(c => c.Contains("'/home/pedro/dos.txt'", StringComparison.Ordinal));
        }

        // La identidad del alias cambia mientras se lee $HOME: la lectura no va a la sesión nueva con el $HOME de la otra.
        [Fact]
        public async Task Tilde_CambioDeIdentidadMientrasSeLeeHome_NoLeeEnOtraSesion()
        {
            string llave = NuevaLlave("id_b");
            HerramientasSsh herramientas = Crear("");
            _guionExtra = comando =>
            {
                if (FabricaFalsa.IdBloqueHome(comando) is null)
                    return null;
                EscribirConfig(ConfigWebConIdentidad(llave));
                return new RespuestaFalsa(FabricaFalsa.BloqueHome(FabricaFalsa.IdBloqueHome(comando)!, "/home/alice", "/home/alice"), IsSinMarcaLectura: true);
            };

            _ = await FluentActions.Awaiting(() => herramientas.LeerArchivoAsync("web", "~/secreto.txt")).Should().ThrowAsync<NativeSshException>();

            _ = _fabrica.Conexiones.Should().Be(1);
            _ = _gestor!.ListarSesiones().Should().ContainSingle().Which.Destino.ClaveSesion.Should().NotContain("id_b");
            _ = ComandosEnviados("/home/alice/secreto.txt").Should().Be(0);
        }

        // ssh_disconnect mientras se lee $HOME: ni sesión recreada ni conexión nueva.
        [Fact]
        public async Task Tilde_DisconnectMientrasSeLeeHome_NoRecreaLaSesion()
        {
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _guionExtra = comando =>
            {
                if (FabricaFalsa.IdBloqueHome(comando) is null)
                    return null;
                _ = herramientas.DesconectarAsync("ventana.ejemplo").GetAwaiter().GetResult();
                return new RespuestaFalsa(FabricaFalsa.BloqueHome(FabricaFalsa.IdBloqueHome(comando)!, "/home/ana", "/home/ana"), IsSinMarcaLectura: true);
            };

            _ = await FluentActions.Awaiting(() => herramientas.LeerArchivoAsync("ventana.ejemplo", "~/archivo.txt")).Should().ThrowAsync<NativeSshException>();

            _ = _fabrica.Conexiones.Should().Be(1);
            _ = _gestor!.ListarSesiones().Should().BeEmpty();
        }

        // ssh_write_file con '~': el destino pasa a otro usuario y otra máquina justo antes de que el shell mida $HOME (una
        // escritura lo mide por el shell). La escritura no va allí, ni se abre nada en la otra máquina.
        [Fact]
        public async Task EscrituraConTilde_CambioDeSesionMientrasSeLeeHome_NoEscribeEnOtraSesion()
        {
            HerramientasSsh herramientas = Crear("10.0.0.5");
            herramientas.AntesDeAbrirShellParaElHomePrueba = () =>
            {
                EscribirConfig("Host prod\n  HostName 10.0.0.5\nHost web\n  HostName 10.0.0.8\n  User pedro\nHost *\n  User ana\n");
                return Task.CompletedTask;
            };

            _ = await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync("web", "~/nota.txt", "secreto", overwrite: true)).Should().ThrowAsync<NativeSshException>();

            _ = _fabrica.Conexiones.Should().Be(0, "el cambio llega antes de abrir el shell: no se conecta a ninguna de las dos máquinas");
            _ = ComandosEnviados("nota.txt").Should().Be(0);
        }

        // Un $HOME con un salto de línea (o un retorno de carro), otro carácter de control (una secuencia de terminal) o un
        // separador de línea no sirve para expandir '~': error sin enviar nada más (la ruta expandida iría en las respuestas).
        [Theory]
        [InlineData("/home/ana\nINYECTADO")]
        [InlineData("/home/ana\rINYECTADO")]
        [InlineData("/home/ana\u001b]0;titulo\u0007")]
        [InlineData("/home/ana\u2028INYECTADO")]
        public async Task Tilde_HomeConSaltoDeLinea_SeRechazaSinEnviarNada(string home)
        {
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", isConConfiguracion: false);
            _guionExtra = comando => FabricaFalsa.IdBloqueHome(comando) is { } idHome ? new RespuestaFalsa(FabricaFalsa.BloqueHome(idHome, home, home), IsSinMarcaLectura: true) : null;
            // Una escritura mide '~' por el shell (su captura); una lectura, por un canal exec (el guion).
            _fabrica.HomeShell = home;
            _fabrica.HomeLogin = home;

            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync("ventana.ejemplo", "~/nota.txt", "x", overwrite: true)).Should().ThrowAsync<NativeSshException>()).Which;
            NativeSshException lectura = (await FluentActions.Awaiting(() => herramientas.LeerArchivoAsync("ventana.ejemplo", "~/nota.txt")).Should().ThrowAsync<NativeSshException>()).Which;

            _ = error.Message.Should().Contain("No se ha hecho nada");
            _ = lectura.Message.Should().Contain("No se ha hecho nada");
            _ = ComandosEnviados("nota.txt").Should().Be(0);
        }

        // ssh_search: el alias cambia de máquina durante la búsqueda. Las salidas guardadas se reconocen con la sesión en que se
        // buscó, no con la nueva.
        [Fact]
        public async Task Busqueda_CambioDeAliasDuranteLaLectura_ReconoceLasSalidasDeLaSesionEnQueBusco()
        {
            EscribirConfig("Host web\n  HostName 10.0.0.7\nHost *\n  User ana\n");
            HerramientasSsh herramientas = Crear("");
            const string IdGuardado = "0123456789abcdef0123456789abcdee";
            HerramientasSsh.SalidasGuardadas.Recordar(IdGuardado, "ana@10.0.0.7:22", "SELECT * FROM tabla_llamada");
            _guionExtra = comando =>
            {
                if (!comando.Contains("__NS_MOTOR_", StringComparison.Ordinal))
                    return null;
                EscribirConfig("Host web\n  HostName 10.0.0.8\nHost *\n  User ana\n");
                int pos = comando.IndexOf("__NS_MOTOR_", StringComparison.Ordinal);
                string prefijo = comando[pos..(pos + "__NS_MOTOR_".Length + 32)] + ":";
                return new RespuestaFalsa($"{prefijo}rg\n/tmp/ns/{IdGuardado}.out\01:fila1\n", 0, IsSinMarcaLectura: true);
            };

            string salida = await herramientas.BuscarAsync("web", "fila1", "/tmp/ns");

            _ = salida.Should().Contain("SELECT * FROM tabla_llamada").And.NotContain("no recuerda el comando");
        }

        // Resolución del destino con una acción delante (ver Crear).
        private sealed class ResolutorConGancho(IResolutorDestino interno, Action antes) : IResolutorDestino
        {
            public DestinoSsh Resolver(DestinoSsh destino, bool isUsuarioExplicito, bool isPuertoExplicito)
            {
                antes();
                return interno.Resolver(destino, isUsuarioExplicito, isPuertoExplicito);
            }

            public string? HostNameDeEntrada(string? usuario, string servidor, int? puerto) => interno.HostNameDeEntrada(usuario, servidor, puerto);
        }
    }
}
