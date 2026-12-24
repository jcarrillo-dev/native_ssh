using System.Linq;
using System.Reflection;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Sesion
{
    // Lo que una llamada recibe del gestor y lleva una sesión (o una petición, que cita lo de su sesión) anota esa sesión en la
    // llamada (ContextoTapado): sus secretos se tapan en toda la respuesta, y el cierre de la sesión espera a la llamada o hace
    // fallar cerrada su respuesta. Los accesores se sacan por firma (lo que devuelven, también por un parámetro out o ref, o lo
    // que llevan en sus propiedades o sus campos, públicos o no: una SesionShell, una Peticion o unos SecretosSesion), no de
    // una lista a mano: uno nuevo que no anote hace fallar la prueba hasta que se añade a los
    // que anotan, con cómo se llama, o a las excepciones, con su razón. Una excepción que ya no existe, o que ya anota, también la
    // hace fallar.
    public sealed class AccesoresAnotanLaSesionTests
    {
        private const string Destino = "ana@uno";

        // Los que no anotan, con su razón.
        private static readonly Dictionary<string, string> Excepciones = new(StringComparer.Ordinal)
        {
            ["Entrar(String)"] = "Al entrar la herramienta, antes de sus esperas (un ssh_set_cwd en curso, la resolución de solo lectura): si anotara, la llamada contaría como en curso en la sesión desde ahí y ssh_disconnect la esperaría hasta su tope aunque aún no se haya atado (medido: Entrar_NoAnota_UnDisconnectNoEsperaALaLlamadaQueAunNoSeAto). La anota Atar al atarse.",
            ["OtrasSesionesDelDestino(DestinoSsh)"] = "ssh_reset_shell solo cita de ellas el comando en curso, que Recortar tapa con la sesión de su petición; anotarlas haría que el ssh_disconnect de cada una esperara al reset.",
            ["ListarPeticiones()"] = "ssh_status cita de cada petición lo que tapa con la sesión de esa petición (Recortar, Peticion.Citar) y anota la de cada transferencia que lista; anotarlas todas haría que ssh_status contara como en curso en cada sesión con peticiones recientes.",
            ["Ejecutar(SesionDeLlamada, String, TimeSpan, String, Boolean, String, String, Nullable`1, InstantaneaDirectorio, Boolean, Boolean, Boolean, ScriptHerramienta, Boolean)"] = "Recibe la sesión de su llamada, que la anotó al atarse (Atar).",
            ["EjecutarEnSesion(SesionShell, String, TimeSpan, String, String, String, Nullable`1, Boolean, ScriptHerramienta, Boolean)"] = "Recibe la sesión de su llamada, que la anotó al atarse (Atar).",
            ["RegistrarTransferencia(SesionDeLlamada, EstadoTransferencia, TimeSpan, Guid)"] = "Recibe la sesión de su llamada, que la anotó al atarse (Atar).",
        };

        // Las excepciones que se pueden llamar aquí: se comprueba que siguen sin anotar (si anotan, van con las que anotan).
        private static readonly Dictionary<string, Func<GestorSesiones, object?>> ExcepcionesQueSeLlaman = new(StringComparer.Ordinal)
        {
            ["Entrar(String)"] = g => g.Entrar(Destino),
            ["OtrasSesionesDelDestino(DestinoSsh)"] = g => g.OtrasSesionesDelDestino(g.ParsearDestino("ana@uno")),
            ["ListarPeticiones()"] = g => g.ListarPeticiones(),
        };

        // Los que anotan, con cómo se llaman: con la sesión del destino ya creada (sin conectar) y una petición suya.
        private static readonly Dictionary<string, Func<GestorSesiones, Peticion, object?>> QueAnotan = new(StringComparer.Ordinal)
        {
            ["Ejecutar(String, String, TimeSpan, String, Boolean, String, String, Nullable`1)"] = (g, _) => g.Ejecutar(Destino, "otro", TimeSpan.FromSeconds(10)),
            ["ObtenerSesion(String)"] = (g, _) => g.ObtenerSesion(Destino),
            ["Atar(String)"] = (g, _) => g.Atar(Destino),
            ["Atar(DestinoDeLlamada)"] = (g, _) => g.Atar(g.Entrar(Destino)),
            ["AtarSiExiste(DestinoDeLlamada)"] = (g, _) => g.AtarSiExiste(g.Entrar(Destino)),
            ["BuscarPeticion(String)"] = (g, p) => g.BuscarPeticion(p.IdTexto),
            ["ListarSesiones()"] = (g, _) => g.ListarSesiones(),
            ["SesionConClave(String)"] = (g, _) => g.SesionConClave(g.ParsearDestino(Destino).ClaveSesion),
            ["Seleccionar(DestinoSsh)"] = (g, _) => g.Seleccionar(g.ParsearDestino(Destino)),
            // Con una pista: la sesión de ana@uno se usó con el alias «web» y se pregunta por «bob@web» (otro usuario). Las sesiones
            // de cada pista pasan por EvaluarCandidato, que las selecciona (Seleccionar) y así las anota.
            ["BuscarPistasAlias(DestinoSsh)"] = (g, _) => g.BuscarPistasAlias(g.ParsearDestino("bob@web")),
        };

        private static readonly Type[] Portadores = [typeof(SesionShell), typeof(Peticion), typeof(SecretosSesion)];

        private static GestorSesiones Gestor(TimeProvider? reloj = null)
        {
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            TimeProvider delGestor = reloj ?? TimeProvider.System;
            return new(new FabricaFalsa(comando => new RespuestaFalsa($"eco:{comando}\n")), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, delGestor), opciones, delGestor, NullLoggerFactory.Instance, new ResolutorConAlias());
        }

        // «web» es un alias de ana@uno (la misma sesión: sin otro IdentityFile); con otro usuario, otro destino del alias.
        private sealed class ResolutorConAlias : IResolutorDestino
        {
            public DestinoSsh Resolver(DestinoSsh destino, bool isUsuarioExplicito, bool isPuertoExplicito) =>
                destino.Servidor == "web" ? DestinoSsh.Resuelto(isUsuarioExplicito ? destino.Usuario : "ana", "uno", 22, null, alias: "web") : destino;

            public string? HostNameDeEntrada(string? usuario, string servidor, int? puerto) => null;
        }

        // ¿El tipo es, o lleva en una propiedad o un campo de instancia, públicos o no (de los tipos de native_ssh, recorridos una
        // vez), una sesión, una petición o sus secretos? Con Task<T>, T?, T[], T& (out y ref) y las colecciones genéricas, lo de
        // dentro.
        private static bool IsPortador(Type tipo, HashSet<Type> vistos) =>
            tipo.IsArray || tipo.IsByRef ? IsPortador(tipo.GetElementType()!, vistos)
            : tipo.IsGenericType ? tipo.GetGenericArguments().Any(t => IsPortador(t, vistos))
            : Portadores.Contains(tipo)
                || (tipo.Assembly == typeof(GestorSesiones).Assembly && !tipo.IsEnum && vistos.Add(tipo)
                    && (tipo.GetProperties(Miembros).Any(p => IsPortador(p.PropertyType, vistos)) || tipo.GetFields(Miembros).Any(c => IsPortador(c.FieldType, vistos))));

        private const BindingFlags Miembros = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        private static string Firma(MethodInfo metodo) => $"{metodo.Name}({string.Join(", ", metodo.GetParameters().Select(p => p.ParameterType.Name))})";

        // Los accesores del gestor: sus métodos de instancia que ven las herramientas (públicos o internos) y devuelven una sesión,
        // una petición o sus secretos, o algo que los lleva, también por un parámetro out o ref.
        private static string[] Accesores() =>
            [.. typeof(GestorSesiones).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => (m.IsPublic || m.IsAssembly) && (IsPortador(m.ReturnType, []) || m.GetParameters().Any(p => p.ParameterType.IsByRef && IsPortador(p.ParameterType, []))))
                .Select(Firma)
                .Order(StringComparer.Ordinal)];

        public static TheoryData<string> NombresQueAnotan() => [.. QueAnotan.Keys];

        public static TheoryData<string> NombresDeExcepcionesQueSeLlaman() => [.. ExcepcionesQueSeLlaman.Keys];

        [Fact]
        public void CadaAccesor_AnotaOEsUnaExcepcionConSuRazon_YNingunaEntradaSobra()
        {
            // Arrange
            string[] accesores = Accesores();

            // Assert
            using AssertionScope condiciones = new();
            _ = accesores.Should().NotBeEmpty();
            foreach (string accesor in accesores)
                _ = (QueAnotan.ContainsKey(accesor) ^ Excepciones.ContainsKey(accesor)).Should().BeTrue($"{accesor} devuelve una sesión o una petición: o anota la sesión (y va en QueAnotan, con cómo se llama) o es una excepción con su razón, una de las dos");
            foreach (string nombre in QueAnotan.Keys.Concat(Excepciones.Keys))
                _ = accesores.Should().Contain(nombre, "una entrada de la prueba que ya no es un accesor del gestor sobra");
            foreach (string nombre in ExcepcionesQueSeLlaman.Keys)
                _ = Excepciones.Should().ContainKey(nombre);
        }

        [Theory]
        [MemberData(nameof(NombresQueAnotan))]
        public async Task Accesor_AnotaLaSesionEnLaLlamada(string nombre)
        {
            // Arrange
            await using GestorSesiones gestor = Gestor();
            (SesionShell sesion, Peticion peticion) = await SesionConPeticionAsync(gestor);
            ContextoTapado contexto = new();

            // Act
            SecretosSesion[] anotadas = EnContexto(contexto, () => QueAnotan[nombre](gestor, peticion));

            // Assert
            _ = anotadas.Should().Contain(sesion.Secretos, $"{nombre} da la sesión (o lo que cita de ella) a la llamada");
        }

        [Theory]
        [MemberData(nameof(NombresDeExcepcionesQueSeLlaman))]
        public async Task Excepcion_SigueSinAnotar(string nombre)
        {
            // Arrange
            await using GestorSesiones gestor = Gestor();
            _ = await SesionConPeticionAsync(gestor);
            ContextoTapado contexto = new();

            // Act
            SecretosSesion[] anotadas = EnContexto(contexto, () => ExcepcionesQueSeLlaman[nombre](gestor));

            // Assert
            _ = anotadas.Should().BeEmpty($"{nombre} es una excepción ({Excepciones[nombre]}); si ya anota, va con las que anotan");
        }

        // La razón de la excepción de Entrar: una llamada que ha entrado (con la sesión del destino ya abierta y con un secreto) y
        // aún no se ha atado no cuenta como en curso en la sesión, y ssh_disconnect la cierra sin esperarla. El tope de la espera
        // corre en el reloj del gestor, que no avanza: si la esperara, no terminaría hasta que la llamada respondiera.
        [Fact]
        public async Task Entrar_NoAnota_UnDisconnectNoEsperaALaLlamadaQueAunNoSeAto()
        {
            // Arrange
            await using GestorSesiones gestor = Gestor(new RelojManual());
            (SesionShell sesion, _) = await SesionConPeticionAsync(gestor);
            _ = sesion.Secretos.Registrar(Encoding.UTF8.GetBytes("EntrarSinAnotar-3Rw9")).Should().NotBeNull();
            TaskCompletionSource entro = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<CallToolResult> llamada = FiltroPrueba.PorElFiltro(async () =>
            {
                _ = gestor.Entrar(Destino);
                _ = entro.TrySetResult();
                await soltar.Task.ConfigureAwait(false);
                return new CallToolResult();
            });
            await entro.Task.WaitAsync(EsperasPrueba.LimiteShell);
            bool isEnCurso = !sesion.Secretos.SinLlamadas().IsCompleted;

            // Act: la llamada se suelta también si el cierre no termina (si la esperara, sin soltarla no terminaría nunca, ni el
            // cierre del gestor al acabar la prueba).
            SesionCerrada[] cerradas;
            try
            {
                cerradas = await gestor.DesconectarConLimpiezaAsync(gestor.ParsearDestino(Destino)).WaitAsync(EsperasPrueba.LimiteShell);
            }
            finally
            {
                _ = soltar.TrySetResult();
            }

            _ = await llamada.WaitAsync(EsperasPrueba.LimiteShell);

            // Assert
            _ = isEnCurso.Should().BeFalse("la llamada aún no se ha atado: no cuenta como en curso en la sesión");
            _ = cerradas.Should().ContainSingle();
        }

        // La sesión del destino (con la conexión falsa) y una petición suya ya terminada, fuera de todo contexto de llamada. Por el
        // alias «web», que la sesión recuerda (para la pista de BuscarPistasAlias).
        private static async Task<(SesionShell Sesion, Peticion Peticion)> SesionConPeticionAsync(GestorSesiones gestor)
        {
            Peticion peticion = gestor.Ejecutar("web", "x", TimeSpan.FromSeconds(10));
            await peticion.Finalizacion.WaitAsync(EsperasPrueba.LimiteShell);
            return (gestor.ListarSesiones().Single(), peticion);
        }

        // Lo que anota 'accion' en un contexto de tapado propio (en un flujo aparte: el contexto no sale de él).
        private static SecretosSesion[] EnContexto(ContextoTapado contexto, Func<object?> accion) => Task.Run(() =>
        {
            ContextoTapado.Actual = contexto;
            _ = accion();
            return contexto.Sesiones();
        }).GetAwaiter().GetResult();
    }
}
