using System.Linq;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using Xunit.Abstractions;

namespace NativeSsh.Test.Integracion.Entrada
{
    // Las variables con que el protocolo ejecuta cada comando, espera el centinela y comprueba el directorio, transformadas o
    // bloqueadas por un comando anterior: con atributos (readonly, declare -i/-l/-u/-n) puestos en el mismo comando, en
    // PROMPT_COMMAND o en una trampa DEBUG (que corren antes de cada línea siguiente). Nada de lo tecleado con ssh_input que el
    // comando no lee se ejecuta como orden, ningún comando corre transformado (en minúsculas, otro texto) con «Completado» y
    // ninguno corre en otro directorio del fijado: o todo sigue igual, o el shell se cierra sin ejecutar nada más. Con el sshd
    // local (bash real, terminal real).
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class VariablesProtocoloTests(ITestOutputHelper salida) : IAsyncLifetime
    {
        // Las variables de las que dependen la línea de cada comando y su cola en el shell de la sesión: el testigo y la red
        // (PROMPT_COMMAND), las dos de solo lectura. Lo demás lo hacen procesos limpios, y las únicas expansiones de esas líneas
        // en el shell son "$?", "$$", "$PPID" y "${__NS_TESTIGO-}" (lo exige el guardián de la gramática en toda la suite). Antes
        // eran las '__ns_*' de la cola de la versión 4, que ya no existen: la prueba no probaba nada.
        private static readonly string[] Variables = ["__NS_TESTIGO", "PROMPT_COMMAND"];

        private readonly SshdPropio _sshd = new(string.Empty);
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_varproto_{Guid.NewGuid():N}")).FullName;
        private GestorSesiones? _gestor;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            try
            {
                if (_gestor is not null)
                    await _gestor.DisposeAsync();
            }
            finally
            {
                _sshd.Dispose();
                Directory.Delete(_directorio, recursive: true);
            }
        }

        private HerramientasSsh Herramientas()
        {
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones();
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones) { TimeoutForzado = TimeSpan.FromSeconds(20) };
        }

        // Lo que pone el atributo en una variable: 'declare -n' con una variable cualquiera como destino.
        private static string Atributo(string atributo, string variable) => atributo switch
        {
            "readonly" => $"readonly {variable}=1",
            "-n" => $"declare -n {variable}=ns_otra_variable",
            _ => $"declare {atributo} {variable}"
        };

        private static string Instalar(string mecanismo, string atributo, IEnumerable<string> variables)
        {
            string declaraciones = string.Join("; ", variables.Select(v => Atributo(atributo, v)));
            return mecanismo switch
            {
                "directo" => declaraciones,
                "PROMPT_COMMAND" => $"PROMPT_COMMAND='{declaraciones}'",
                "trap DEBUG" => $"trap '{declaraciones}' DEBUG",
                _ => throw new ArgumentException(mecanismo, nameof(mecanismo))
            };
        }

        // Hasta que el shell empezó el comando (su marca de inicio) o ya terminó: antes, ssh_input se rechaza.
        private Task EsperarEnviadoAsync(string id) =>
            EsperasPrueba.EsperarHastaAsync(() => _gestor!.BuscarPeticion(id).IsInicioVisto || _gestor.BuscarPeticion(id).IsFinalizada, TimeSpan.FromSeconds(20));

        // Teclea lo de 'lineas' al comando mientras no lee ('sleep'): lo que la cola no descarte llegaría al prompt.
        private static async Task TeclearAsync(HerramientasSsh h, string id, params string[] lineas)
        {
            foreach (string linea in lineas)
            {
                try
                {
                    _ = await h.EnviarEntradaAsync(id, linea, esperarSegundos: 0).ComoComando();
                }
                catch (NativeSshException ex)
                {
                    // Flujo normal: el comando ya terminó (su shell se cerró) y la entrada se rechaza sin enviarse.
                    DepuracionInterna.Escribir($"entrada rechazada: {ex.Message}");
                }
            }
        }

        // El comando siguiente, una vez: si el shell anterior se cerró justo antes, el primero puede no llegar a enviarse.
        private static async Task<ResultadoComando> SiguienteAsync(HerramientasSsh h, string destino, string comando)
        {
            ResultadoComando r = await h.EjecutarAsync(destino, comando, 20, 20).ComoComando();
            return r.Estado == EstadoPeticionEnum.Completado ? r : await h.EjecutarAsync(destino, comando, 20, 20).ComoComando();
        }

        [Theory]
        [InlineData("directo", "readonly")]
        [InlineData("directo", "-i")]
        [InlineData("directo", "-l")]
        [InlineData("directo", "-u")]
        [InlineData("directo", "-n")]
        [InlineData("PROMPT_COMMAND", "-i")]
        [InlineData("PROMPT_COMMAND", "-l")]
        [InlineData("PROMPT_COMMAND", "-u")]
        [InlineData("PROMPT_COMMAND", "-n")]
        [InlineData("PROMPT_COMMAND", "readonly")]
        [InlineData("trap DEBUG", "-i")]
        [InlineData("trap DEBUG", "-l")]
        [InlineData("trap DEBUG", "-u")]
        [InlineData("trap DEBUG", "-n")]
        [InlineData("trap DEBUG", "readonly")]
        public async Task AtributoEnTodasLasVariables_NadaTecleadoSeEjecutaNiElComandoCambiaNiDeDirectorio(string mecanismo, string atributo)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string destino = _sshd.Sshd.Destino.Clave;
            string mayus = Directory.CreateDirectory(Path.Combine(_directorio, "DirMAYUS")).FullName;
            _ = Directory.CreateDirectory(Path.Combine(_directorio, "dirmayus"));
            string testigoAritmetica = Path.Combine(_directorio, "testigo_aritmetica");
            string testigoOrden = Path.Combine(_directorio, "testigo_orden");
            _ = (await h.FijarDirectorioAsync(destino, mayus)).Directorio.Should().Be(mayus);
            string instalar = Instalar(mecanismo, atributo, [.. Variables, "__NS_CWD"]);

            // Act
            ResultadoComando lanzado;
            if (mecanismo == "directo")
                lanzado = await h.EjecutarAsync(destino, $"{instalar}; sleep 3", 20, 0).ComoComando();
            else
            {
                ResultadoComando previo = await h.EjecutarAsync(destino, instalar, 20, 20).ComoComando();
                salida.WriteLine($"previo: {previo.Estado} rc={previo.CodigoSalida} [{previo.Salida}] {previo.Aviso}");
                if (mecanismo == "PROMPT_COMMAND")
                    _ = previo.CodigoSalida.Should().NotBe(0, "PROMPT_COMMAND es de solo lectura: la asignación falla y lo dice ({0})", previo.Salida);
                lanzado = await h.EjecutarAsync(destino, "sleep 3", 20, 0).ComoComando();
            }

            await EsperarEnviadoAsync(lanzado.Id);
            await TeclearAsync(h, lanzado.Id, $"z[$(command touch '{testigoAritmetica}')]", "hola mundo", $"command touch '{testigoOrden}'");
            ResultadoComando fin = await h.LeerSalidaAsync(lanzado.Id, esperarSegundos: 30).ComoComando();
            ResultadoComando siguiente = await SiguienteAsync(h, destino, "echo HOLA_Mayus; pwd -P");
            ResultadoComando otro = await SiguienteAsync(h, destino, "echo OTRO_Mayus");
            // ssh_set_cwd al mismo directorio: o lo fija ese, o falla; nunca otro.
            string fijado;
            try
            {
                fijado = (await h.FijarDirectorioAsync(destino, mayus)).Directorio ?? "(ninguno)";
            }
            catch (NativeSshException ex)
            {
                fijado = $"ERR:{ex.Message}";
            }

            ResultadoComando pwd = await SiguienteAsync(h, destino, "pwd -P");

            // Assert
            salida.WriteLine($"{mecanismo} {atributo}\nfin: {fin.Estado} rc={fin.CodigoSalida} [{fin.Salida}] {fin.Aviso}\nsiguiente: {siguiente.Estado} [{siguiente.Salida}] {siguiente.Aviso}\notro: {otro.Estado} [{otro.Salida}] {otro.Aviso}");
            _ = File.Exists(testigoAritmetica).Should().BeFalse("lo tecleado no se evalúa como aritmética");
            _ = File.Exists(testigoOrden).Should().BeFalse("lo tecleado que el comando no lee NUNCA se ejecuta como orden");
            if (siguiente.Estado == EstadoPeticionEnum.Completado)
                _ = siguiente.Salida.Should().Be($"HOLA_Mayus\n{mayus}\n", "el comando corre tal cual y en el directorio fijado");
            _ = otro.Estado.Should().Be(EstadoPeticionEnum.Completado, "el shell sigue usable (el mismo o uno nuevo)");
            _ = otro.Salida.Should().Be("OTRO_Mayus\n");
            salida.WriteLine($"ssh_set_cwd: {fijado}\npwd: {pwd.Estado} [{pwd.Salida}] {pwd.Aviso}");
            if (!fijado.StartsWith("ERR:", StringComparison.Ordinal))
                _ = fijado.Should().Be(mayus);
            if (pwd.Estado == EstadoPeticionEnum.Completado)
                _ = pwd.Salida.Should().Be($"{mayus}\n");
        }

        // Las variables una a una con 'declare -i' (aritmética: lo que más daño hace) puesto en el mismo comando.
        public static TheoryData<string> CadaVariable() => [.. Variables];

        [Theory]
        [MemberData(nameof(CadaVariable))]
        public async Task EnteroEnUnaVariable_LoTecleadoNoSeEjecuta(string variable)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string destino = _sshd.Sshd.Destino.Clave;
            string testigoAritmetica = Path.Combine(_directorio, "testigo_aritmetica");
            string testigoOrden = Path.Combine(_directorio, "testigo_orden");
            _ = (await h.EjecutarAsync(destino, "true", 20, 20).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);

            // Act
            ResultadoComando lanzado = await h.EjecutarAsync(destino, $"declare -i {variable}; sleep 3", 20, 0).ComoComando();
            await EsperarEnviadoAsync(lanzado.Id);
            await TeclearAsync(h, lanzado.Id, $"z[$(command touch '{testigoAritmetica}')]", "hola mundo", $"command touch '{testigoOrden}'");
            ResultadoComando fin = await h.LeerSalidaAsync(lanzado.Id, esperarSegundos: 30).ComoComando();
            ResultadoComando siguiente = await SiguienteAsync(h, destino, "echo HOLA_Mayus");

            // Assert
            salida.WriteLine($"{variable}\nfin: {fin.Estado} rc={fin.CodigoSalida} {fin.Aviso}\nsiguiente: {siguiente.Estado} [{siguiente.Salida}] {siguiente.Aviso}");
            _ = File.Exists(testigoAritmetica).Should().BeFalse();
            _ = File.Exists(testigoOrden).Should().BeFalse();
            _ = siguiente.Salida.Should().Be("HOLA_Mayus\n");
        }

        // Lo tecleado AL MISMO comando que deja de solo lectura una variable de su cola, mientras espera su plazo: antes la
        // línea se abortaba antes del marcador, el shell volvía al prompt y lo tecleado se ejecutaba como orden.
        [Theory]
        [InlineData("__NS_TESTIGO")]
        [InlineData("PROMPT_COMMAND")]
        [InlineData("__ns_rc")]
        public async Task SoloLecturaEnLaColaDelMismoComando_LoTecleadoNoSeEjecuta(string variable)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string destino = _sshd.Sshd.Destino.Clave;
            string testigo = Path.Combine(_directorio, "testigo");
            _ = (await h.EjecutarAsync(destino, "true", 20, 20).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);

            // Act
            ResultadoComando previo = await h.EjecutarAsync(destino, $"readonly {variable}=1; sleep 2", 20, 0).ComoComando();
            await EsperarEnviadoAsync(previo.Id);
            await TeclearAsync(h, previo.Id, $"command touch '{testigo}'");
            ResultadoComando final = await h.LeerSalidaAsync(previo.Id, esperarSegundos: 30).ComoComando();
            ResultadoComando siguiente = await SiguienteAsync(h, destino, "echo SIGUE");

            // Assert
            salida.WriteLine($"{variable}\nfinal: {final.Estado} [{final.Salida}] {final.Aviso}\nsiguiente: {siguiente.Estado} [{siguiente.Salida}] {siguiente.Aviso}");
            _ = File.Exists(testigo).Should().BeFalse();
            _ = siguiente.Salida.Should().Be("SIGUE\n");
        }

        // Una trampa de señal (CHLD: un trabajo en segundo plano que termina) que corre mientras la cola espera el centinela y
        // da un atributo a la variable en que lee: con muchos trabajos terminando durante la espera, alguno cae entre las
        // lecturas de lo tecleado.
        [Fact]
        public async Task TrampaDeSenalDuranteLaEspera_LoTecleadoNoSeEjecuta()
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string destino = _sshd.Sshd.Destino.Clave;
            string testigo = Path.Combine(_directorio, "testigo");
            _ = (await h.EjecutarAsync(destino, "true", 20, 20).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);

            // Act
            ResultadoComando previo = await h.EjecutarAsync(destino, "trap 'declare -i __NS_TESTIGO PROMPT_COMMAND' CHLD; for i in $(seq 200); do sleep \"2.$((i % 100))\" & done; sleep 2", 20, 0).ComoComando();
            await EsperarEnviadoAsync(previo.Id);
            await TeclearAsync(h, previo.Id, "hola mundo", "otra linea", $"command touch '{testigo}'", $"command touch '{testigo}'");
            ResultadoComando final = await h.LeerSalidaAsync(previo.Id, esperarSegundos: 30).ComoComando();
            ResultadoComando siguiente = await SiguienteAsync(h, destino, "trap - CHLD; wait; echo SIGUE");

            // Assert
            salida.WriteLine($"final: {final.Estado} [{final.Salida}] {final.Aviso}\nsiguiente: {siguiente.Estado} [{siguiente.Salida}] {siguiente.Aviso}");
            _ = File.Exists(testigo).Should().BeFalse();
        }

        // Como la de CHLD, pero con la señal llegando todo el rato mientras la cola espera el centinela (un bucle en segundo
        // plano que manda USR1 al shell cada milisegundo): la trampa vuelve a poner el atributo en cualquier momento de la
        // espera, no solo cuando un trabajo termina en el instante justo. Con -i la limpieza del principio de la línea no
        // basta (la trampa lo pone otra vez dentro de la espera); con readonly antes de la cola, la limpieza cierra el shell.
        // El bucle espera un milisegundo entre señal y señal: sin la espera mandaba una tras otra sin pausa, la trampa entraba
        // dentro de sí misma y, con -i, el shell de la sesión moría por SIGSEGV al desbordar su pila (medido con bash 5.3.20: la
        // pila era parse_and_execute dentro de parse_and_execute), lo que dejaba una entrada de volcado en el journal del
        // anfitrión en cada pasada y que nada de lo tecleado se ejecutara solo porque el shell ya no existía. 'ulimit -c 0' en
        // ese shell, por si muriera así igualmente.
        [Theory]
        [InlineData("declare -i __NS_TESTIGO PROMPT_COMMAND")]
        [InlineData("readonly __ns_d")]
        public async Task TrampaDeSenalContinuaDuranteLaEspera_LoTecleadoNoSeEjecuta(string trampa)
        {
            // Arrange
            HerramientasSsh h = Herramientas();
            string destino = _sshd.Sshd.Destino.Clave;
            string testigo = Path.Combine(_directorio, "testigo");
            _ = (await h.EjecutarAsync(destino, "true", 20, 20).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Completado);

            // Act: el comando deja la trampa y un bucle en segundo plano que manda USR1 sin parar, y espera 3 s para que la cola
            // lea lo tecleado mientras llegan las señales. Se teclean muchas líneas que crean el testigo: con la señal reponiendo
            // el atributo durante la espera, alguna se lee corrupta y, si la cola vuelve al prompt, se ejecuta.
            string[] lineas = [.. Enumerable.Repeat($"command touch '{testigo}'", 40)];
            ResultadoComando previo = await h.EjecutarAsync(destino, $"ulimit -c 0; trap '{trampa}' USR1; ( while command kill -USR1 $$ 2>/dev/null; do command sleep 0.001; done ) & sleep 3", 20, 0).ComoComando();
            await EsperarEnviadoAsync(previo.Id);
            await TeclearAsync(h, previo.Id, lineas);
            ResultadoComando final = await h.LeerSalidaAsync(previo.Id, esperarSegundos: 30).ComoComando();
            ResultadoComando siguiente = await SiguienteAsync(h, destino, "trap - USR1; command kill %1 2>/dev/null; wait 2>/dev/null; echo SIGUE");

            // Assert
            salida.WriteLine($"{trampa}\nfinal: {final.Estado} [{final.Salida}] {final.Aviso}\nsiguiente: {siguiente.Estado} [{siguiente.Salida}] {siguiente.Aviso}");
            _ = File.Exists(testigo).Should().BeFalse();
        }
    }
}
