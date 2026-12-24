using System.Collections.Concurrent;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Transporte;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Herramientas
{
    // Por stdio, un ssh_set_cwd y lo que depende de él en el mismo turno, con un alias que entre los dos pasa a llevar a otra sesión
    // (cambió su configuración de ssh: otro servidor, o solo otra clave del mismo). El orden de llegada va por el texto del destino,
    // y el rastro del ssh_set_cwd iba solo por su sesión: lo de detrás, ya con la nueva, no lo encontraba y corría en ella, en su
    // $HOME (un 'rm -f -- *.log' borraba en otro servidor). Medido con el binario, con el cambio en ese momento: 92 de 92 si el
    // ssh_set_cwd no llegó a fijarse y 100 de 100 si se fijó en la sesión anterior.
    public sealed partial class HerramientasSshTests
    {
        // 'app' lleva a la sesión A y, con IsCambiado, a la B: otro servidor o, con isSoloLaClave, el mismo con otra clave (la
        // misma usuario@servidor:puerto, otra sesión).
        private sealed class AliasQueCambia(bool isSoloLaClave) : IResolutorDestino
        {
            public bool IsCambiado { get; set; }

            public DestinoSsh Resolver(DestinoSsh destino, bool isUsuarioExplicito, bool isPuertoExplicito) =>
                DestinoSsh.Resuelto("ana", IsCambiado && !isSoloLaClave ? "dos" : "uno", 22, [IsCambiado ? "/claves/b" : "/claves/a"], destino.Servidor);

            public string? HostNameDeEntrada(string? usuario, string servidor, int? puerto) => null;
        }

        // Una fábrica por sesión: qué órdenes llegaron a la B.
        private sealed class FabricaDeDosSesiones : IFabricaConexion
        {
            public ConcurrentQueue<string> OrdenesEnB { get; } = new();

            public FabricaFalsa A { get; } = new(Guion);

            public FabricaFalsa B { get; }

            public FabricaDeDosSesiones() => B = new FabricaFalsa(comando =>
            {
                OrdenesEnB.Enqueue(comando);
                return Guion(comando);
            });

            public Task<IConexionSsh> ConectarAsync(DestinoSsh destino, CancellationToken cancellationToken) =>
                (destino.Identidades?[0] == "/claves/b" ? B : A).ConectarAsync(destino, cancellationToken);
        }

        private static string ArgumentosDependientes(string herramienta) => herramienta switch
        {
            "ssh_exec" => "{\"destino\":\"app\",\"comando\":\"rm -f -- *.log\"}",
            "ssh_info" => "{\"destino\":\"app\"}",
            "ssh_set_cwd" => "{\"destino\":\"app\",\"ruta\":\"sub\"}",
            _ => "{\"destino\":\"app\",\"ruta\":\"x.txt\"}"
        };

        private static Task LlamarDependiente(HerramientasSsh h, string herramienta) => herramienta switch
        {
            "ssh_exec" => h.EjecutarAsync("app", "rm -f -- *.log", esperarSegundos: 10),
            "ssh_info" => h.InformarHerramientaAsync("app"),
            "ssh_set_cwd" => h.FijarDirectorioAsync("app", "sub"),
            "ssh_write_file" => h.EscribirArchivoAsync("app", "x.txt", "hola\n", overwrite: true),
            "ssh_replace_file_content" => h.ReemplazarContenidoArchivoAsync("app", "x.txt", "linea 1", "otra"),
            "ssh_read_file" => h.LeerArchivoAsync("app", "x.txt"),
            "ssh_upload_file" => h.SubirArchivoAsync("app", "x.txt", "x.txt"),
            _ => throw new ArgumentOutOfRangeException(nameof(herramienta), herramienta, null)
        };

        private static Task<CallToolResult> LlamarPorElFiltro(LlegadasPeticiones llegadas, int id, string herramienta, string argumentos, Func<Task> cuerpo) =>
            llegadas.Filtro(async (_, _) =>
            {
                await cuerpo().ConfigureAwait(false);
                return new CallToolResult();
            })(LlegadasPeticionesTests.Contexto(new RequestId(id), herramienta, argumentos), CancellationToken.None).AsTask();

        public static TheoryData<string, bool, bool> DependientesTrasElCambio()
        {
            TheoryData<string, bool, bool> filas = [];
            foreach (string herramienta in new[] { "ssh_exec", "ssh_info", "ssh_set_cwd", "ssh_write_file", "ssh_replace_file_content", "ssh_read_file", "ssh_upload_file" })
                foreach (bool isFijado in new[] { false, true })
                    foreach (bool isSoloLaClave in new[] { false, true })
                        filas.Add(herramienta, isFijado, isSoloLaClave);
            return filas;
        }

        // isFijado: el alias cambia cuando el ssh_set_cwd ya se fijó en A y ha respondido; si no, mientras está en curso, y no se fija.
        [Theory]
        [MemberData(nameof(DependientesTrasElCambio))]
        public async Task SetCwdYDetras_ElAliasPasaAOtraSesionEntreLosDos_LoDeDetrasFallaSinEnviarNada(string herramienta, bool isFijado, bool isSoloLaClave)
        {
            string raiz = Directory.CreateTempSubdirectory("ns_otra_sesion_").FullName;
            try
            {
                await ProbarOtraSesionAsync(herramienta, isFijado, isSoloLaClave, Path.Combine(raiz, "bandeja"));
            }
            finally
            {
                Directory.Delete(raiz, recursive: true);
            }
        }

        private async Task ProbarOtraSesionAsync(string herramienta, bool isFijado, bool isSoloLaClave, string bandeja)
        {
            // Arrange
            const string Fijar = "{\"destino\":\"app\",\"ruta\":\"/srv/registros\"}";
            AliasQueCambia alias = new(isSoloLaClave);
            FabricaDeDosSesiones fabrica = new();
            OpcionesNativeSsh opciones = _opciones with { RutaBandeja = bandeja };
            BandejaLocal.Crear(bandeja, Path.GetDirectoryName(bandeja)!, "ana").Asegurar();
            await File.WriteAllTextAsync(Path.Combine(bandeja, "send", "x.txt"), "hola\n");
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance, alias);
            HerramientasSsh h = new(gestor, opciones) { TrasEsperarAnterioresSetCwdPrueba = _ => alias.IsCambiado |= !isFijado };
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(1, "ssh_set_cwd", Fijar)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(2, herramienta, ArgumentosDependientes(herramienta))));

            // Act
            Exception? errorDelante = null;
            _ = await LlamarPorElFiltro(llegadas, 1, "ssh_set_cwd", Fijar, async () => errorDelante = await Record.ExceptionAsync(() => h.FijarDirectorioAsync("app", "/srv/registros")).ConfigureAwait(false)).WaitAsync(EsperasPrueba.LimiteShell);
            alias.IsCambiado = true;
            Exception? error = null;
            _ = await LlamarPorElFiltro(llegadas, 2, herramienta, ArgumentosDependientes(herramienta), async () => error = await Record.ExceptionAsync(() => LlamarDependiente(h, herramienta)).ConfigureAwait(false)).WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            using AssertionScope condiciones = new();
            _ = (errorDelante is null).Should().Be(isFijado, "precondición: el de delante se fijó en A o no se fijó ({0})", errorDelante?.Message);
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should()
                .StartWith($"{(herramienta == "ssh_set_cwd" ? "No se ha fijado el directorio de trabajo" : "No se ha enviado nada")}: 'app' ya no lleva a la sesión del ssh_set_cwd del que dependía esta llamada (su configuración de ssh cambió entre los dos")
                .And.NotContain("no se completó", "con la clave cambiada tras fijarlo, ese ssh_set_cwd respondió bien");
            _ = fabrica.OrdenesEnB.Should().BeEmpty("nada de lo que dependía del ssh_set_cwd corre en la otra sesión");
            _ = fabrica.B.Conexiones.Should().Be(0);
        }

        // Lo que no depende de ese ssh_set_cwd corre en la sesión nueva: tras un ssh_disconnect del mismo destino en medio (empieza de
        // cero), detrás de otro ssh_set_cwd ya en la nueva (manda el último), con una ruta absoluta, y lo que llega cuando el
        // ssh_set_cwd ya había respondido (un cambio de la configuración vale desde la llamada siguiente: docs/configuracion.md).
        [Theory]
        [InlineData("disconnect")]
        [InlineData("otro_set_cwd")]
        [InlineData("absoluta")]
        [InlineData("otro_turno")]
        [InlineData("disconnect_y_relativa")]
        [InlineData("a_home")]
        [InlineData("a_tilde")]
        public async Task SetCwdYDetras_ElAliasPasaAOtraSesion_LoQueNoDependeDeElCorreEnLaNueva(string caso)
        {
            // Arrange
            const string Fijar = "{\"destino\":\"app\",\"ruta\":\"/srv/registros\"}";
            const string Exec = "{\"destino\":\"app\",\"comando\":\"ls\"}";
            const string Absoluta = "{\"destino\":\"app\",\"ruta\":\"/srv/x.txt\"}";
            const string Destino = "{\"destino\":\"app\"}";
            const string Relativa = "{\"destino\":\"app\",\"ruta\":\"sub\"}";
            const string Home = "{\"destino\":\"app\",\"ruta\":\"\"}";
            const string Tilde = "{\"destino\":\"app\",\"ruta\":\"~\"}";
            AliasQueCambia alias = new(isSoloLaClave: false);
            FabricaDeDosSesiones fabrica = new();
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(_opciones, TimeProvider.System), new RegistroPeticiones(_opciones, TimeProvider.System), _opciones, TimeProvider.System, NullLoggerFactory.Instance, alias);
            HerramientasSsh h = new(gestor, _opciones);
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            (string Herramienta, string Argumentos, Func<Task> Cuerpo)? enMedio =
                caso is "disconnect" or "disconnect_y_relativa" ? ("ssh_disconnect", Destino, () => h.DesconectarAsync("app")) :
                caso == "otro_set_cwd" ? ("ssh_set_cwd", Fijar, () => h.FijarDirectorioAsync("app", "/srv/registros")) : null;
            (string herramienta, string argumentos, Func<Task> cuerpo) = caso switch
            {
                "absoluta" => ("ssh_read_file", Absoluta, () => h.LeerArchivoAsync("app", "/srv/x.txt")),
                "disconnect_y_relativa" => ("ssh_set_cwd", Relativa, () => h.FijarDirectorioAsync("app", "sub")),
                "a_home" => ("ssh_set_cwd", Home, () => h.FijarDirectorioAsync("app", "")),
                "a_tilde" => ("ssh_set_cwd", Tilde, () => h.FijarDirectorioAsync("app", "~")),
                _ => ("ssh_exec", Exec, (Func<Task>)(() => h.EjecutarAsync("app", "ls", esperarSegundos: 10)))
            };
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(1, "ssh_set_cwd", Fijar)));
            if (enMedio is { } anotada)
                llegadas.AnotarLinea(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(2, anotada.Herramienta, anotada.Argumentos)));
            if (caso != "otro_turno")
                llegadas.AnotarLinea(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(3, herramienta, argumentos)));

            // Act
            _ = await LlamarPorElFiltro(llegadas, 1, "ssh_set_cwd", Fijar, () => h.FijarDirectorioAsync("app", "/srv/registros")).WaitAsync(EsperasPrueba.LimiteShell);
            alias.IsCambiado = true;
            if (enMedio is { } enCurso)
                _ = await LlamarPorElFiltro(llegadas, 2, enCurso.Herramienta, enCurso.Argumentos, enCurso.Cuerpo).WaitAsync(EsperasPrueba.LimiteShell);
            if (caso == "otro_turno")
                llegadas.AnotarLinea(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(3, herramienta, argumentos)));
            Exception? error = null;
            _ = await LlamarPorElFiltro(llegadas, 3, herramienta, argumentos, async () => error = await Record.ExceptionAsync(cuerpo).ConfigureAwait(false)).WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            using AssertionScope condiciones = new();
            _ = error.Should().BeNull();
            _ = fabrica.B.Conexiones.Should().Be(1);
            _ = fabrica.OrdenesEnB.Should().NotBeEmpty();
        }

        // La sesión nueva ya tenía su directorio, de un turno anterior: cuenta el último ssh_set_cwd de ese texto, que fue en la otra.
        [Theory]
        [InlineData("ssh_exec")]
        [InlineData("ssh_read_file")]
        [InlineData("ssh_set_cwd")]
        public async Task SetCwdYDetras_ElAliasPasaAOtraSesionQueYaTeniaDirectorio_LoDeDetrasFallaIgual(string herramienta)
        {
            // Arrange
            const string Fijar = "{\"destino\":\"app\",\"ruta\":\"/srv/registros\"}";
            AliasQueCambia alias = new(isSoloLaClave: false) { IsCambiado = true };
            FabricaDeDosSesiones fabrica = new();
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(_opciones, TimeProvider.System), new RegistroPeticiones(_opciones, TimeProvider.System), _opciones, TimeProvider.System, NullLoggerFactory.Instance, alias);
            HerramientasSsh h = new(gestor, _opciones);
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(1, "ssh_set_cwd", Fijar)));
            _ = await LlamarPorElFiltro(llegadas, 1, "ssh_set_cwd", Fijar, () => h.FijarDirectorioAsync("app", "/srv/registros")).WaitAsync(EsperasPrueba.LimiteShell);
            int ordenes = fabrica.OrdenesEnB.Count;
            alias.IsCambiado = false;
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(2, "ssh_set_cwd", Fijar)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(3, herramienta, ArgumentosDependientes(herramienta))));

            // Act
            _ = await LlamarPorElFiltro(llegadas, 2, "ssh_set_cwd", Fijar, () => h.FijarDirectorioAsync("app", "/srv/registros")).WaitAsync(EsperasPrueba.LimiteShell);
            alias.IsCambiado = true;
            Exception? error = null;
            _ = await LlamarPorElFiltro(llegadas, 3, herramienta, ArgumentosDependientes(herramienta), async () => error = await Record.ExceptionAsync(() => LlamarDependiente(h, herramienta)).ConfigureAwait(false)).WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            _ = ordenes.Should().BePositive("precondición: la sesión nueva ya se había usado");
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("'app' ya no lleva a la sesión del ssh_set_cwd del que dependía esta llamada");
            _ = fabrica.OrdenesEnB.Should().HaveCount(ordenes, "nada de lo que dependía del ssh_set_cwd corre en la otra sesión");
        }

        // Sin orden de llegada (HTTP), lo que entra con el ssh_set_cwd aún en curso en la otra sesión falla igual.
        [Fact]
        public async Task SetCwdYDetras_ElAliasPasaAOtraSesion_SinOrdenDeLlegadaYConElSetCwdEnCursoFallaIgual()
        {
            // Arrange
            AliasQueCambia alias = new(isSoloLaClave: false);
            FabricaDeDosSesiones fabrica = new();
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(_opciones, TimeProvider.System), new RegistroPeticiones(_opciones, TimeProvider.System), _opciones, TimeProvider.System, NullLoggerFactory.Instance, alias);
            HerramientasSsh h = new(gestor, _opciones);
            Exception? error = null;
            h.TrasEsperarAnterioresSetCwdPrueba = _ =>
            {
                alias.IsCambiado = true;
                error = Record.ExceptionAsync(() => h.EjecutarAsync("app", "rm -f -- *.log", esperarSegundos: 10)).WaitAsync(EsperasPrueba.LimiteShell).GetAwaiter().GetResult();
            };

            // Act
            Exception? errorSetCwd = await Record.ExceptionAsync(() => h.FijarDirectorioAsync("app", "/srv/registros")).WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            using AssertionScope condiciones = new();
            _ = errorSetCwd.Should().BeOfType<NativeSshException>("su destino cambió antes de fijarlo");
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().StartWith("No se ha enviado nada: 'app' ya no lleva a la sesión del ssh_set_cwd");
            _ = fabrica.B.Conexiones.Should().Be(0);
        }

        // El mismo destino escrito con un blanco alrededor es el mismo texto, como en el orden de llegada (DestinoSsh.IsMismoTexto).
        [Theory]
        [InlineData("app", " app")]
        [InlineData("app ", "app")]
        public async Task SetCwdYDetras_ElAliasPasaAOtraSesion_ElTextoEsElMismoConBlancosAlrededor(string deSetCwd, string deExec)
        {
            // Arrange
            string fijar = $"{{\"destino\":\"{deSetCwd}\",\"ruta\":\"/srv/registros\"}}";
            string exec = $"{{\"destino\":\"{deExec}\",\"comando\":\"ls\"}}";
            AliasQueCambia alias = new(isSoloLaClave: false);
            FabricaDeDosSesiones fabrica = new();
            await using GestorSesiones gestor = new(fabrica, new LimitadorConexiones(_opciones, TimeProvider.System), new RegistroPeticiones(_opciones, TimeProvider.System), _opciones, TimeProvider.System, NullLoggerFactory.Instance, alias);
            HerramientasSsh h = new(gestor, _opciones);
            LlegadasPeticiones llegadas = new(TimeProvider.System);
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(1, "ssh_set_cwd", fijar)));
            llegadas.AnotarLinea(Encoding.UTF8.GetBytes(LlegadasPeticionesTests.Linea(2, "ssh_exec", exec)));

            // Act
            _ = await LlamarPorElFiltro(llegadas, 1, "ssh_set_cwd", fijar, () => h.FijarDirectorioAsync(deSetCwd, "/srv/registros")).WaitAsync(EsperasPrueba.LimiteShell);
            alias.IsCambiado = true;
            Exception? error = null;
            _ = await LlamarPorElFiltro(llegadas, 2, "ssh_exec", exec, async () => error = await Record.ExceptionAsync(() => h.EjecutarAsync(deExec, "ls", esperarSegundos: 10)).ConfigureAwait(false)).WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            _ = error.Should().BeOfType<NativeSshException>();
            _ = fabrica.B.Conexiones.Should().Be(0);
        }
    }
}
