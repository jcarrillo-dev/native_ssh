using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Integracion.Transferencia
{
    public abstract partial class TransferenciaIntegracionTests
    {
        [Fact]
        public async Task SoloLectura_LaSubidaSeRechazaSinEnviarNadaYLaBajadaSePermite()
        {
            // Arrange
            _ = DestinosSoloLectura.TryParsear("127.0.0.1", out DestinosSoloLectura soloLectura, out _).Should().BeTrue();
            OpcionesNativeSsh opciones = Opciones with { SoloLectura = soloLectura };
            await using GestorSesiones gestor = new(_sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones);
            _ = EnEnvio("a.bin", Aleatorio(100));
            byte[] remoto = Aleatorio(300);
            await File.WriteAllBytesAsync(Remoto("b.bin"), remoto);

            // Act
            Func<Task> subir = () => h.SubirArchivoAsync(Destino, "a.bin", Remoto("a.bin"));
            ResultadoComando bajada = await h.BajarArchivoAsync(Destino, Remoto("b.bin"), "b.bin", esperarSegundos: 60).ComoComando();

            // Assert
            _ = (await subir.Should().ThrowAsync<NativeSshException>()).Which.Message.Should().Contain("solo lectura");
            _ = File.Exists(Remoto("a.bin")).Should().BeFalse();
            _ = Directory.Exists(DirectorioParciales).Should().BeFalse("no se envió nada, ni el script de preparación");
            _ = bajada.Estado.Should().Be(EstadoPeticionEnum.Completado, bajada.Salida);
            _ = File.ReadAllBytes(Path.Combine(Recepcion, "b.bin")).Should().Equal(remoto);
        }

        // Integración de S y T: lo activado con ssh_set_readonly rechaza la subida igual que la configuración.
        [Fact]
        public async Task SoloLecturaActivadaEnSesion_LaSubidaSeRechazaSinEnviarNadaYLaBajadaSePermite()
        {
            // Arrange
            OpcionesNativeSsh opciones = Opciones with { SoloLecturaEnSesion = DestinosSoloLectura.VaciaEnSesion() };
            await using GestorSesiones gestor = new(_sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones);
            _ = EnEnvio("a.bin", Aleatorio(100));
            byte[] remoto = Aleatorio(300);
            await File.WriteAllBytesAsync(Remoto("b.bin"), remoto);
            ResultadoAccion activado = await h.ActivarSoloLectura(Destino);

            // Act
            Func<Task> subir = () => h.SubirArchivoAsync(Destino, "a.bin", Remoto("a.bin"));
            ResultadoComando bajada = await h.BajarArchivoAsync(Destino, Remoto("b.bin"), "b.bin", esperarSegundos: 60).ComoComando();

            // Assert
            _ = activado.IsHecho.Should().BeTrue(activado.Mensaje);
            _ = (await subir.Should().ThrowAsync<NativeSshException>()).Which.Message.Should().Contain("solo lectura").And.Contain("ssh_set_readonly");
            _ = File.Exists(Remoto("a.bin")).Should().BeFalse();
            _ = Directory.Exists(DirectorioParciales).Should().BeFalse("no se envió nada, ni el script de preparación");
            _ = bajada.Estado.Should().Be(EstadoPeticionEnum.Completado, bajada.Salida);
            _ = File.ReadAllBytes(Path.Combine(Recepcion, "b.bin")).Should().Equal(remoto);
        }

        // La sesión repite la comprobación con la dirección de la conexión justo antes de escribir (la herramienta ya la
        // hizo, pero ssh_set_readonly pudo llegar después): también con lo activado en esta sesión, por sftp y por exec.
        [Fact]
        public async Task SoloLecturaActivadaConLaSesionAbierta_LaConexionRechazaLaEscrituraDeUnaTransferencia()
        {
            // Arrange
            OpcionesNativeSsh opciones = Opciones with { SoloLecturaEnSesion = DestinosSoloLectura.VaciaEnSesion() };
            await using GestorSesiones gestor = new(_sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones);
            await File.WriteAllBytesAsync(Remoto("b.bin"), Aleatorio(300));
            ResultadoComando bajada = await h.BajarArchivoAsync(Destino, Remoto("b.bin"), "b.bin", esperarSegundos: 60).ComoComando();
            DestinoSsh destino = gestor.ParsearDestino(Destino);
            SesionShell sesion = gestor.Seleccionar(destino).Should().ContainSingle().Subject;
            _ = opciones.SoloLecturaEnSesion.TryAnadir("127.0.0.1", out string? error).Should().BeTrue(error);
            EscrituraPedida escritura = new(destino, "ssh_upload_file");

            // Act
            Func<Task> porSftp = () => sesion.UsarSftpAsync(escritura, static _ => 0, CancellationToken.None);
            Func<Task> porExec = () => sesion.EjecutarExecConFlujoAsync("true", null, null, static _ => { }, TimeSpan.FromSeconds(30), escritura, CancellationToken.None);

            // Assert
            _ = bajada.Estado.Should().Be(EstadoPeticionEnum.Completado, bajada.Salida);
            _ = (await porSftp.Should().ThrowAsync<NativeSshException>()).Which.Message.Should().Contain("solo lectura").And.Contain("ssh_set_readonly");
            _ = (await porExec.Should().ThrowAsync<NativeSshException>()).Which.Message.Should().Contain("solo lectura").And.Contain("ssh_set_readonly");
        }

        // ssh_set_readonly con una subida en curso: la sesión lo comprueba antes de cada trozo, por sftp y por exec. No salen
        // más trozos (solo el que iba por exec, cuyo origen se abre antes de la comprobación), no se coloca nada y el error dice
        // lo que llegó al servidor. El temporal no se borra: la conexión va ya a un destino de solo lectura, donde native_ssh no
        // borra nada; el error lo dice y ssh_status lo lista.
        [Fact]
        public async Task SoloLecturaActivadoDuranteLaSubida_ParaEnElTrozoSiguienteYNoBorraElTemporal()
        {
            // Arrange
            OpcionesNativeSsh opciones = Opciones with { SoloLecturaEnSesion = DestinosSoloLectura.VaciaEnSesion(), CanalesTransferencia = 1 };
            await using GestorSesiones gestor = new(_sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            int empezados = 0;
            HerramientasSsh h = new(gestor, opciones)
            {
                PausaEntreTrozos = TimeSpan.FromMilliseconds(150),
                EnvolverOrigenPrueba = origen =>
                {
                    _ = Interlocked.Increment(ref empezados);
                    return origen;
                }
            };
            _ = EnEnvio("a.bin", Aleatorio(Trozo * 30));

            // Act
            ResultadoComando enCurso = await h.SubirArchivoAsync(Destino, "a.bin", Remoto("a.bin"), esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => Volatile.Read(ref empezados) >= 2, TimeSpan.FromSeconds(60));
            ResultadoAccion activado = await h.ActivarSoloLectura(Destino);
            int alActivar = Volatile.Read(ref empezados);
            ResultadoComando final = await EsperarFinAsync(h, enCurso.Id);
            string[] temporales = Directory.Exists(DirectorioParciales) ? Directory.GetFiles(DirectorioParciales) : [];

            // Assert
            _ = activado.IsHecho.Should().BeTrue(activado.Mensaje);
            _ = final.Estado.Should().Be(EstadoPeticionEnum.Error, final.Salida);
            _ = Volatile.Read(ref empezados).Should().BeLessThanOrEqualTo(alActivar + 1, "tras activarlo no empieza ningún trozo más que el que ya iba");
            _ = File.Exists(Remoto("a.bin")).Should().BeFalse();
            string temporal = temporales.Should().ContainSingle("en un destino de solo lectura no se borra nada, tampoco el temporal").Subject;
            _ = final.Salida.Should().Contain("solo lectura").And.Contain("se detuvo a medias").And.Contain("no empezó ninguno más")
                .And.Contain($"No se ha borrado lo subido ({temporal}): la conexión de la sesión con {Destino} va a un destino de solo lectura y native_ssh no borra nada en él.").And.NotContain("Se borró lo subido");
            _ = h.Estado().Sesiones[0].TemporalesSubida.Should().ContainSingle(t => t.StartsWith(temporal, StringComparison.Ordinal));
            _ = final.Salida.Should().NotContain("no se ha enviado al servidor", "parte ya estaba en el servidor").And.NotContain("repite la misma llamada");
        }

        // ssh_write_file con un contenido volcado usa la misma vía: para igual, y su error tampoco dice que no se envió nada.
        [Fact]
        public async Task SoloLecturaActivadoDuranteUnaEscrituraVolcada_ParaEnElTrozoSiguiente()
        {
            // Arrange
            OpcionesNativeSsh opciones = Opciones with { SoloLecturaEnSesion = DestinosSoloLectura.VaciaEnSesion(), CanalesTransferencia = 1 };
            await using GestorSesiones gestor = new(_sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            int empezados = 0;
            HerramientasSsh h = new(gestor, opciones)
            {
                PausaEntreTrozos = TimeSpan.FromMilliseconds(150),
                EnvolverOrigenPrueba = origen =>
                {
                    _ = Interlocked.Increment(ref empezados);
                    return origen;
                }
            };
            ContenidosEntrantes contenidos = Contenidos();
            (string marca, RequestContext<CallToolRequestParams> contexto, ContenidoVolcado _) = Volcar(contenidos, new string('z', Trozo * 30));

            // Act
            Task<ResultadoEscritura> escritura = h.EscribirArchivoAsync(Destino, Remoto("v.txt"), marca, contexto: contexto);
            await EsperasPrueba.EsperarHastaAsync(() => Volatile.Read(ref empezados) >= 2, TimeSpan.FromSeconds(60));
            ResultadoAccion activado = await h.ActivarSoloLectura(Destino);
            int alActivar = Volatile.Read(ref empezados);
            Func<Task> terminar = () => escritura;
            string mensaje = (await terminar.Should().ThrowAsync<NativeSshException>()).Which.Message;

            // Assert
            _ = activado.IsHecho.Should().BeTrue(activado.Mensaje);
            _ = Volatile.Read(ref empezados).Should().BeLessThanOrEqualTo(alActivar + 1);
            _ = File.Exists(Remoto("v.txt")).Should().BeFalse();
            string temporal = ParcialesQueQuedan().Should().ContainSingle("en un destino de solo lectura no se borra nada, tampoco el temporal").Subject;
            _ = mensaje.Should().Contain("solo lectura").And.Contain("se detuvo a medias").And.Contain("no empezó ninguno más").And.NotContain("no se ha enviado al servidor")
                .And.Contain($"No se ha borrado lo subido ({temporal}): ").And.Contain("va a un destino de solo lectura y native_ssh no borra nada en él");
        }

        // Si la comprobación no se pudo hacer (aquí, el DNS caído para una entrada activada a mitad de subida), el destino puede
        // no ser de solo lectura: la subida para, pero el temporal se conserva y la misma llamada la reanuda.
        [Fact]
        public async Task SoloLecturaSinPoderComprobarDuranteLaSubida_ConservaElTemporalYSeReanuda()
        {
            // Arrange
            bool isDnsCaido = true;
            Task<IPAddress[]> Resolver(string nombre, CancellationToken token) => Volatile.Read(ref isDnsCaido)
                ? throw new SocketException((int)SocketError.TryAgain)
                : Task.FromResult<IPAddress[]>([IPAddress.Parse("10.0.0.9")]);
            OpcionesNativeSsh opciones = Opciones with { SoloLecturaEnSesion = DestinosSoloLectura.VaciaEnSesion(Resolver), CanalesTransferencia = 1 };
            await using GestorSesiones gestor = new(_sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            int empezados = 0;
            HerramientasSsh h = new(gestor, opciones)
            {
                PausaEntreTrozos = TimeSpan.FromMilliseconds(100),
                EnvolverOrigenPrueba = origen =>
                {
                    _ = Interlocked.Increment(ref empezados);
                    return origen;
                }
            };
            byte[] datos = Aleatorio(Trozo * 20);
            _ = EnEnvio("a.bin", datos);

            // Act
            ResultadoComando enCurso = await h.SubirArchivoAsync(Destino, "a.bin", Remoto("a.bin"), esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => Volatile.Read(ref empezados) >= 2, TimeSpan.FromSeconds(60));
            _ = opciones.SoloLecturaEnSesion.TryAnadir("sin-dns.invalid", out string? error).Should().BeTrue(error);
            ResultadoComando detenida = await EsperarFinAsync(h, enCurso.Id);
            string[] temporales = Directory.Exists(DirectorioParciales) ? Directory.GetFiles(DirectorioParciales) : [];
            Volatile.Write(ref isDnsCaido, false);
            ResultadoComando reanudada = await h.SubirArchivoAsync(Destino, "a.bin", Remoto("a.bin"), esperarSegundos: 60).ComoComando();

            // Assert
            _ = detenida.Estado.Should().Be(EstadoPeticionEnum.Error, detenida.Salida);
            _ = temporales.Should().ContainSingle("no consta que sea de solo lectura: lo subido sirve para reanudar");
            _ = detenida.Salida.Should().Contain("no se pudo comprobar").And.Contain("se detuvo a medias").And.Contain("Lo subido se conserva").And.Contain($"repite la llamada con la ruta '{Remoto("a.bin")}' para reanudar");
            _ = detenida.Salida.Should().NotContain("Se borró").And.NotContain("no se ha enviado al servidor");
            _ = reanudada.Estado.Should().Be(EstadoPeticionEnum.Completado, reanudada.Salida);
            _ = reanudada.Salida.Should().Contain("Reanudada");
            _ = File.ReadAllBytes(Remoto("a.bin")).Should().Equal(datos);
        }

        // ssh_set_readonly justo antes de preparar la subida: el rechazo llega antes de abrir el canal, así que el script de
        // preparación no salió y el mensaje no puede dudar de si creó el temporal.
        [Fact]
        public async Task SoloLecturaActivadoAntesDePreparar_NoDudaDeSiSeCreoElTemporal()
        {
            // Arrange
            OpcionesNativeSsh opciones = Opciones with { SoloLecturaEnSesion = DestinosSoloLectura.VaciaEnSesion() };
            await using GestorSesiones gestor = new(_sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones)
            {
                AntesDePrepararSubidaPrueba = () => opciones.SoloLecturaEnSesion.TryAnadir("*", out string? error) ? Task.CompletedTask : throw new InvalidOperationException(error)
            };
            _ = EnEnvio("a.bin", Aleatorio(100));

            // Act
            ResultadoComando enCurso = await h.SubirArchivoAsync(Destino, "a.bin", Remoto("a.bin"), esperarSegundos: 0).ComoComando();
            ResultadoComando final = await EsperarFinAsync(h, enCurso.Id);

            // Assert
            _ = final.Estado.Should().Be(EstadoPeticionEnum.Error, final.Salida);
            _ = final.Salida.Should().Contain("no se ha enviado al servidor").And.Contain("Esta llamada no ha creado nada en el servidor");
            _ = final.Salida.Should().NotContain("No se pudo comprobar si la preparación");
            _ = Directory.Exists(DirectorioParciales).Should().BeFalse("el script de preparación no salió");
        }

        // Un volcado con trozos ya enviados por canales, el canal rechazado y ssh_set_readonly antes de seguir por el shell: la
        // preparación por el shell se rechaza sin enviarse, así que lo subido por canales sigue ahí. El error lo dice; no se
        // borra (la conexión va ya a un destino de solo lectura), y el error y ssh_status lo dicen.
        [Fact]
        public async Task CanalRechazadoYSoloLecturaAlSeguirPorElShell_DiceLoEnviadoYNoBorraElTemporal()
        {
            // Arrange
            (HerramientasSsh h, GestorSesiones gestor, ContenidosEntrantes contenidos, string marca, RequestContext<CallToolRequestParams> contexto) = PrepararRechazoEnElShell(alRechazar: null);
            await using GestorSesiones abierto = gestor;

            // Act
            Func<Task> escribir = () => h.EscribirArchivoAsync(Destino, Remoto("v.txt"), marca, contexto: contexto);
            string mensaje = (await escribir.Should().ThrowAsync<NativeSshException>()).Which.Message;

            // Assert
            string temporal = ParcialesQueQuedan().Should().ContainSingle("en un destino de solo lectura no se borra nada, tampoco el temporal").Subject;
            _ = mensaje.Should().Contain("solo lectura").And.Contain("se detuvo a medias").And.Contain($"No se ha borrado lo subido ({temporal}): ").And.Contain("va a un destino de solo lectura y native_ssh no borra nada en él").And.NotContain("Se borró lo subido");
            _ = mensaje.Should().NotContain("no se ha enviado al servidor", "parte ya estaba en el servidor").And.NotContain("No se pudo comprobar si quedó");
            _ = (mensaje.Split("se ha modificado", StringSplitOptions.None).Length - 1).Should().Be(1, $"dice una vez que el archivo no se ha modificado: {mensaje}");
            _ = File.Exists(Remoto("v.txt")).Should().BeFalse();
            _ = h.Estado().Sesiones[0].TemporalesSubida.Should().ContainSingle(t => t.StartsWith(temporal, StringComparison.Ordinal));
        }

        // Lo mismo con el temporal convertido en un directorio (que el borrado no podría quitar): no se intenta borrar, el error
        // lo nombra, ssh_status no lo da por en curso y no promete un barrido que en un destino de solo lectura no llega.
        [Fact]
        public async Task CanalRechazadoYSoloLecturaSinPoderBorrar_NombraElTemporal()
        {
            // Arrange
            string? temporal = null;
            void Cambiar()
            {
                temporal = ParcialesQueQuedan().Should().ContainSingle().Subject;
                File.Delete(temporal);
                _ = Directory.CreateDirectory(temporal);
            }

            (HerramientasSsh h, GestorSesiones gestor, ContenidosEntrantes _, string marca, RequestContext<CallToolRequestParams> contexto) = PrepararRechazoEnElShell(Cambiar);
            await using GestorSesiones abierto = gestor;

            try
            {
                // Act
                Func<Task> escribir = () => h.EscribirArchivoAsync(Destino, Remoto("v.txt"), marca, contexto: contexto);
                string mensaje = (await escribir.Should().ThrowAsync<NativeSshException>()).Which.Message;

                // Assert
                _ = mensaje.Should().Contain("se detuvo a medias").And.Contain($"No se ha borrado lo subido ({temporal}): ").And.Contain("va a un destino de solo lectura y native_ssh no borra nada en él");
                _ = mensaje.Should().NotContain("se borra solo si pasa 24 h");
                _ = h.Estado().Sesiones[0].TemporalesSubida.Should().NotBeNull().And.ContainSingle(t => t.StartsWith(temporal!, StringComparison.Ordinal) && t.Contains("que no terminó", StringComparison.Ordinal));
            }
            finally
            {
                if (temporal is not null)
                    Directory.Delete(temporal);
            }
        }

        // Un volcado de muchos trozos con un solo canal: en el segundo trozo se activa el solo lectura y el canal se rechaza.
        private (HerramientasSsh H, GestorSesiones Gestor, ContenidosEntrantes Contenidos, string Marca, RequestContext<CallToolRequestParams> Contexto) PrepararRechazoEnElShell(Action? alRechazar)
        {
            OpcionesNativeSsh opciones = Opciones with { SoloLecturaEnSesion = DestinosSoloLectura.VaciaEnSesion(), CanalesTransferencia = 1 };
            GestorSesiones gestor = new(_sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            int empezados = 0;
            HerramientasSsh h = new(gestor, opciones)
            {
                EnvolverOrigenPrueba = origen =>
                {
                    if (Interlocked.Increment(ref empezados) < 2)
                        return origen;

                    alRechazar?.Invoke();
                    _ = opciones.SoloLecturaEnSesion.TryAnadir("*", out string? error).Should().BeTrue(error);
                    throw new CanalRechazadoException("Rechazado (MaxSessions).");
                }
            };
            ContenidosEntrantes contenidos = Contenidos();
            (string marca, RequestContext<CallToolRequestParams> contexto, ContenidoVolcado _) = Volcar(contenidos, new string('z', Trozo * 30));
            return (h, gestor, contenidos, marca, contexto);
        }

        // Un destino que una lista rechaza con firmeza y otra no pudo comprobar es de solo lectura: gana el rechazo firme.
        [Fact]
        public async Task SoloLectura_ListaSinComprobarYListaFirme_ElRechazoEsElFirme()
        {
            // Arrange
            static Task<IPAddress[]> SinDns(string nombre, CancellationToken token) => throw new SocketException((int)SocketError.TryAgain);
            _ = DestinosSoloLectura.TryParsear("sin-dns.invalid", out DestinosSoloLectura configurada, out _, SinDns).Should().BeTrue();
            DestinosSoloLectura enSesion = DestinosSoloLectura.VaciaEnSesion();
            _ = enSesion.TryAnadir("*", out string? error).Should().BeTrue(error);
            OpcionesNativeSsh opciones = Opciones with { SoloLectura = configurada, SoloLecturaEnSesion = enSesion };
            await using GestorSesiones gestor = new(_sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones);
            _ = EnEnvio("a.bin", Aleatorio(100));

            // Act
            Func<Task> subir = () => h.SubirArchivoAsync(Destino, "a.bin", Remoto("a.bin"));

            // Assert
            _ = (await subir.Should().ThrowAsync<NativeSshException>()).Which.Message.Should().Contain("está en modo solo lectura").And.NotContain("no se pudo comprobar");
        }

        // ssh_set_readonly con la colocación de una escritura volcada ya en la cola del shell: el contenido ya subió, y el error
        // lo dice como el de la subida. El temporal queda (no se borra nada en un destino de solo lectura) y el error lo dice.
        [Fact]
        public async Task SoloLecturaActivadoAntesDeColocarUnaEscrituraVolcada_DiceLoQueYaSeEnvio()
        {
            // Arrange
            OpcionesNativeSsh opciones = Opciones with { SoloLecturaEnSesion = DestinosSoloLectura.VaciaEnSesion() };
            await using GestorSesiones gestor = new(_sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(gestor, opciones);
            string senal = Remoto("seguir");
            ResultadoComando ocupado = await h.EjecutarAsync(Destino, $"until [ -e '{senal}' ]; do sleep 0.05; done", esperarSegundos: 0).ComoComando();
            SesionShell sesion = gestor.Seleccionar(gestor.ParsearDestino(Destino)).Should().ContainSingle().Subject;
            ContenidosEntrantes contenidos = Contenidos();
            (string marca, RequestContext<CallToolRequestParams> contexto, ContenidoVolcado _) = Volcar(contenidos, new string('z', Trozo * 3));
            // El comando que ocupa el shell, ya fuera de la cola: ComandosEnCola cuenta también el que el bucle aún no ha sacado,
            // y con él dentro la espera de abajo se cumplía antes de que la colocación de la escritura llegara a la cola.
            await EsperasPrueba.EsperarComandoEnviadoAsync(gestor, ocupado.Id);

            // Act
            Task<ResultadoEscritura> escritura = h.EscribirArchivoAsync(Destino, Remoto("v.txt"), marca, contexto: contexto);
            await EsperasPrueba.EsperarHastaAsync(() => sesion.ComandosEnCola >= 1, TimeSpan.FromSeconds(60));
            _ = opciones.SoloLecturaEnSesion.TryAnadir("*", out string? error).Should().BeTrue(error);
            await File.WriteAllTextAsync(senal, string.Empty);
            Func<Task> terminar = () => escritura;
            string mensaje = (await terminar.Should().ThrowAsync<NativeSshException>()).Which.Message;

            // Assert
            _ = ocupado.Id.Should().NotBeNullOrEmpty();
            _ = File.Exists(Remoto("v.txt")).Should().BeFalse();
            string temporal = ParcialesQueQuedan().Should().ContainSingle("en un destino de solo lectura no se borra nada, tampoco el temporal").Subject;
            _ = mensaje.Should().Contain("solo lectura").And.Contain("se detuvo a medias").And.NotContain("no se ha enviado al servidor")
                .And.Contain($"No se ha borrado lo subido ({temporal}): ").And.Contain("va a un destino de solo lectura y native_ssh no borra nada en él");
        }
    }
}
