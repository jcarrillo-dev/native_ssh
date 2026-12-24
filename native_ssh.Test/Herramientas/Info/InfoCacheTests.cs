using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Herramientas.Info
{
    // Lo guardado por ssh_info va ligado a la huella de la clave de host: con otra (o sin poder saberla), se vuelve a comprobar.
    public sealed class InfoCacheTests
    {
        private const string Destino = "ana@srv";

        private static RespuestaFalsa Guion(string comando) =>
            comando.Contains("v fin si", StringComparison.Ordinal) ? new RespuestaFalsa("motor=cmc=\nfin=c2k=\n") : new RespuestaFalsa("ok\n");

        [Fact]
        public async Task OtraHuellaDeHost_DescartaLoGuardadoYVuelveAComprobar()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(Guion) { HuellaHost = "ssh-ed25519 SHA256:nueva" };
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);
            string primera = await herramientas.InformarHerramientaAsync(Destino, herramienta: "ssh_search");
            InfoGuardada vieja = new("ssh-ed25519 SHA256:vieja");
            vieja.Secciones["ssh_search"] = new SeccionInfo(new Dictionary<string, string>(StringComparer.Ordinal) { ["motor"] = "viejo", ["fin"] = "si" }, DateTimeOffset.UtcNow, TimeSpan.Zero, null);
            gestor.ObtenerSesion(Destino).Info = vieja;

            // Act
            string segunda = await herramientas.InformarHerramientaAsync(Destino);
            string tercera = await herramientas.InformarHerramientaAsync(Destino);

            // Assert
            _ = primera.Should().Contain("ssh_search (recién comprobado, ").And.Contain("): rg ");
            _ = segunda.Should().Contain("ssh_search (recién comprobado, ").And.NotContain("«viejo»");
            _ = tercera.Should().Contain("ssh_search (guardado, comprobado a las ");
            _ = gestor.ObtenerSesion(Destino).Info!.HuellaHost.Should().Be("ssh-ed25519 SHA256:nueva");
        }

        // Lo guardado hace más de 5 minutos se da con su hora y el aviso de que puede haber cambiado.
        [Fact]
        public async Task GuardadoHaceMasDeCincoMinutos_LoAvisa()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(Guion) { HuellaHost = "ssh-ed25519 SHA256:misma" };
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);
            _ = await herramientas.InformarHerramientaAsync(Destino);
            InfoGuardada guardada = gestor.ObtenerSesion(Destino).Info!;
            foreach (string clave in guardada.Secciones.Keys)
                guardada.Secciones[clave] = guardada.Secciones[clave] with { Hora = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(10) };

            // Act
            string respuesta = await herramientas.InformarHerramientaAsync(Destino);

            // Assert
            _ = respuesta.Should().Contain("ssh_search (guardado, comprobado a las ").And.Contain("(hace 10 min)")
                .And.Contain("Aviso: lo guardado tiene más de 5 minutos").And.Contain("usa refresh: true o herramienta: X");
        }

        // Lo guardado son solo datos del servidor; lo local (aquí, el solo lectura activado con ssh_set_readonly) se compone
        // en cada llamada, también cuando la respuesta sale entera de lo guardado.
        [Fact]
        public async Task SoloLecturaActivadoTrasGuardar_LoDiceLoGuardado()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(Guion) { HuellaHost = "ssh-ed25519 SHA256:misma" };
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);
            string antes = await herramientas.InformarHerramientaAsync(Destino, detalle: true);
            _ = await herramientas.ActivarSoloLectura("*");

            // Act
            string despues = await herramientas.InformarHerramientaAsync(Destino, detalle: true);

            // Assert
            _ = antes.Should().Contain("solo lectura: no").And.NotContain("se rechazan (solo lectura)");
            _ = despues.Should().Contain("ssh_exec, ssh_input, ssh_output, ssh_cancel, ssh_set_cwd (guardado, ")
                .And.Contain("ssh_exec y ssh_input se rechazan (solo lectura)")
                .And.Contain("ssh_upload_file se rechaza (solo lectura)")
                .And.Contain("se rechazan: destino de solo lectura")
                .And.Contain("solo lectura: sí (activado en esta sesión con ssh_set_readonly)");
        }

        // En un destino de solo lectura, la primera línea de la respuesta ya lo dice (un modelo lanzó
        // ssh_exec en paralelo porque el dato iba entre las secciones); sin solo lectura, la primera línea no habla de él.
        [Fact]
        public async Task SoloLectura_LoDiceLaPrimeraLinea()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(Guion) { HuellaHost = "ssh-ed25519 SHA256:misma" };
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);
            string antes = await herramientas.InformarHerramientaAsync(Destino);
            _ = await herramientas.ActivarSoloLectura("*");

            // Act
            string despues = await herramientas.InformarHerramientaAsync(Destino);

            // Assert
            _ = antes.Split('\n')[0].Should().NotContain("solo lectura");
            _ = despues.Split('\n')[0].Should().StartWith("ssh_info de ana@srv:22: solo lectura: sí (activado en esta sesión con ssh_set_readonly): se rechazan ssh_exec, ssh_input, ssh_write_file, ssh_replace_file_content y ssh_upload_file.");
        }

        // Lo comprobado queda ligado a la huella de la conexión que hizo el sondeo, no a la que haya cuando termina (aquí la
        // conexión se cae al responder el sondeo: después no hay huella vigente, y una reconexión traería otra).
        [Fact]
        public async Task ConexionCaidaTrasElSondeo_LoGuardadoLlevaLaHuellaDelSondeo()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa? fabrica = null;
            fabrica = new(comando =>
            {
                if (!comando.Contains("v fin si", StringComparison.Ordinal))
                    return new RespuestaFalsa("ok\n");
                fabrica!.HuellaHost = "ssh-ed25519 SHA256:otra";
                fabrica.Ultima!.Caer();
                return new RespuestaFalsa("motor=cmc=\nfin=c2k=\n");
            })
            { HuellaHost = "ssh-ed25519 SHA256:sondeo" };
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);

            // Act
            _ = await herramientas.InformarHerramientaAsync(Destino, herramienta: "ssh_search");

            // Assert
            _ = gestor.ObtenerSesion(Destino).Info!.HuellaHost.Should().Be("ssh-ed25519 SHA256:sondeo");
        }

        // refresh=true lo comprueba todo otra vez aunque lo guardado sea de esta misma conexión.
        [Fact]
        public async Task ConRefresh_VuelveAComprobarLoGuardado()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            int sondeos = 0;
            RespuestaFalsa Contar(string comando)
            {
                if (comando.Contains("v fin si", StringComparison.Ordinal))
                    _ = Interlocked.Increment(ref sondeos);
                return Guion(comando);
            }

            FabricaFalsa fabrica = new(Contar) { HuellaHost = "ssh-ed25519 SHA256:misma" };
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);
            _ = await herramientas.InformarHerramientaAsync(Destino);
            string guardado = await herramientas.InformarHerramientaAsync(Destino);
            int sondeosAntes = Volatile.Read(ref sondeos);

            // Act
            string refrescado = await herramientas.InformarHerramientaAsync(Destino, refresh: true);

            // Assert
            _ = guardado.Should().Contain("ssh_search (guardado, comprobado a las ");
            _ = refrescado.Should().Contain("ssh_search (recién comprobado, ");
            _ = Volatile.Read(ref sondeos).Should().Be(sondeosAntes + 1);
        }
    }
}
