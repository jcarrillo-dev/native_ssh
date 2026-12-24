using System.Linq;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Herramientas.Info
{
    // ssh_search usa el motor que guardó ssh_info (sin volver a detectarlo ni abrir otro canal) mientras lo
    // guardado sea de la misma clave de host; si ese motor ya no está (127, command not found), olvida la sección y repite la
    // búsqueda una vez detectando en línea.
    public sealed class InfoGuardadoEnHerramientasTests
    {
        private const string Destino = "ana@srv";

        private volatile bool _isRgBorrado;

        private RespuestaFalsa Guion(string comando)
        {
            if (comando.Contains("v fin si", StringComparison.Ordinal))
                return new RespuestaFalsa($"motor={B64("rg")}\nfin={B64("si")}\n");
            if (!comando.Contains("__NS_MOTOR_", StringComparison.Ordinal))
                return new RespuestaFalsa("ok\n");

            // Con la detección en línea, el falso no tiene rg: grep -P. Con el motor guardado (rg), rg funciona salvo que se
            // haya desinstalado (127).
            return comando.Contains(DeteccionesServidor.CondicionRg, StringComparison.Ordinal)
                ? new RespuestaFalsa("__NS_MOTOR:grep -P\narchivo.txt\u00001:con grep\n", 0)
                : _isRgBorrado
                ? new RespuestaFalsa("__NS_MOTOR:rg\n", 127)
                : new RespuestaFalsa("__NS_MOTOR:rg\narchivo.txt\u00001:con rg\n", 0);
        }

        private static string B64(string texto) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(texto));

        private static int Busquedas(FabricaFalsa fabrica) => fabrica.Ultima!.Comandos.Count(c => c.Contains("__NS_MOTOR_", StringComparison.Ordinal));

        private static string UltimaBusqueda(FabricaFalsa fabrica) => fabrica.Ultima!.Comandos.Last(c => c.Contains("__NS_MOTOR_", StringComparison.Ordinal));

        private (FabricaFalsa Fabrica, GestorSesiones Gestor, HerramientasSsh Herramientas) Crear(string huella = "ssh-ed25519 SHA256:misma")
        {
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            FabricaFalsa fabrica = new(Guion) { HuellaHost = huella };
            GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return (fabrica, gestor, new HerramientasSsh(gestor, opciones));
        }

        [Fact]
        public async Task SinNadaGuardado_LaBusquedaDetectaEnLinea()
        {
            // Arrange
            (FabricaFalsa fabrica, GestorSesiones gestor, HerramientasSsh herramientas) = Crear();
            await using GestorSesiones liberar = gestor;

            // Act
            string resultado = await herramientas.BuscarAsync(Destino, "x");

            // Assert
            _ = UltimaBusqueda(fabrica).Should().Contain(DeteccionesServidor.CondicionRg).And.Contain(DeteccionesServidor.CondicionGrepGnu);
            _ = resultado.Should().EndWith("[motor: grep -P]");
        }

        [Fact]
        public async Task ConElMotorGuardado_LaBusquedaLoUsaSinDetectar()
        {
            // Arrange
            (FabricaFalsa fabrica, GestorSesiones gestor, HerramientasSsh herramientas) = Crear();
            await using GestorSesiones liberar = gestor;
            _ = await herramientas.InformarHerramientaAsync(Destino, herramienta: "ssh_search");
            int execAntes = fabrica.Ultima!.ComandosExec.Count;

            // Act
            string resultado = await herramientas.BuscarAsync(Destino, "x");

            // Assert
            _ = UltimaBusqueda(fabrica).Should().NotContain(DeteccionesServidor.CondicionRg).And.NotContain(DeteccionesServidor.CondicionGrepGnu);
            _ = resultado.Should().Contain("con rg").And.EndWith("[motor: rg]");
            _ = fabrica.Ultima.ComandosExec.Skip(execAntes).Count(c => !FabricaFalsa.IsMedidaHome(c)).Should().Be(1, "un solo canal: el de la búsqueda (aparte de la medida del directorio de partida, una vez por conexión)");
        }

        [Fact]
        public async Task MotorGuardadoQueYaNoEsta_127_VuelveADetectarUnaVezYOlvidaLaSeccion()
        {
            // Arrange
            (FabricaFalsa fabrica, GestorSesiones gestor, HerramientasSsh herramientas) = Crear();
            await using GestorSesiones liberar = gestor;
            _ = await herramientas.InformarHerramientaAsync(Destino, herramienta: "ssh_search");
            _isRgBorrado = true;

            // Act
            string resultado = await herramientas.BuscarAsync(Destino, "x");
            string siguiente = await herramientas.BuscarAsync(Destino, "x");

            // Assert
            _ = resultado.Should().Contain("con grep").And.EndWith("[motor: grep -P]");
            _ = siguiente.Should().EndWith("[motor: grep -P]");
            _ = Busquedas(fabrica).Should().Be(3, "la primera con el motor guardado, su repetición detectando y la siguiente detectando");
            _ = gestor.ObtenerSesion(Destino).Info!.Secciones.ContainsKey("ssh_search").Should().BeFalse();
            string[] marcas = [.. fabrica.Ultima!.Comandos.Where(c => c.Contains("__NS_MOTOR_", StringComparison.Ordinal)).Take(2).Select(c => c[c.IndexOf("__NS_MOTOR_", StringComparison.Ordinal)..(c.IndexOf("__NS_MOTOR_", StringComparison.Ordinal) + 43)])];
            _ = marcas[1].Should().NotBe(marcas[0], "la repetición lleva su propia marca: la del primer canal ya viajó en su línea de órdenes");
        }

        [Fact]
        public async Task LoGuardadoDeOtraClaveDeHost_NoSeUsa()
        {
            // Arrange
            (FabricaFalsa fabrica, GestorSesiones gestor, HerramientasSsh herramientas) = Crear();
            await using GestorSesiones liberar = gestor;
            _ = await herramientas.InformarHerramientaAsync(Destino, herramienta: "ssh_search");
            InfoGuardada otra = new("ssh-ed25519 SHA256:otra");
            foreach (KeyValuePair<string, SeccionInfo> seccion in gestor.ObtenerSesion(Destino).Info!.Secciones)
                otra.Secciones[seccion.Key] = seccion.Value;
            gestor.ObtenerSesion(Destino).Info = otra;

            // Act
            string resultado = await herramientas.BuscarAsync(Destino, "x");

            // Assert
            _ = UltimaBusqueda(fabrica).Should().Contain(DeteccionesServidor.CondicionRg);
            _ = resultado.Should().EndWith("[motor: grep -P]");
        }

        // Lo guardado va ligado al PATH con que se sondeó: al abrirse el shell, native_ssh pasa a los canales exec el PATH del
        // login (otro motor puede estar en él, p. ej. un rg en ~/.local/bin). Con otro PATH, la búsqueda no usa lo guardado y
        // ssh_info lo vuelve a comprobar.
        [Fact]
        public async Task ConOtroPathTrasAbrirseElShell_NoSeUsaLoGuardadoYSeVuelveAComprobar()
        {
            // Arrange
            (FabricaFalsa fabrica, GestorSesiones gestor, HerramientasSsh herramientas) = Crear();
            await using GestorSesiones liberar = gestor;
            fabrica.PathLogin = "/home/ana/.local/bin:/usr/bin:/bin";
            _ = await herramientas.InformarHerramientaAsync(Destino, herramienta: "ssh_search");
            _ = await herramientas.EjecutarAsync(Destino, "true", esperarSegundos: 10);

            // Act
            string resultado = await herramientas.BuscarAsync(Destino, "x");
            string info = await herramientas.InformarHerramientaAsync(Destino);

            // Assert
            _ = gestor.ObtenerSesion(Destino).PathLogin.Should().Be("/home/ana/.local/bin:/usr/bin:/bin");
            _ = UltimaBusqueda(fabrica).Should().Contain(DeteccionesServidor.CondicionRg, "con otro PATH, lo guardado no vale");
            _ = resultado.Should().EndWith("[motor: grep -P]");
            _ = info.Should().Contain("ssh_search (recién comprobado, ");
        }
    }
}
