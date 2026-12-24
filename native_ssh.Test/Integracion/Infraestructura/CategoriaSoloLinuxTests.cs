using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using FluentAssertions;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // Fuera de Linux, dotnet test deja fuera la categoría SoloLinux: una prueba que llega a algo que no existe en Windows (lo que
    // lleva [UnsupportedOSPlatform("windows")]: File.SetUnixFileMode, ArchivoEjecutable, la invocación con sudo de
    // HerramientasSshTests) tiene que llevarla. También en un fichero .Linux.cs, que allí no se compila: así la marca no depende
    // del fichero en que esté la prueba. Se lee en el IL de las pruebas lo que llama cada una, también a través de los ayudantes
    // que usa y del constructor y la preparación de su clase. Un método que pregunta por el sistema (OperatingSystem) se da por
    // protegido. Límites: no ve lo que se ejecuta sin que esos cuerpos lo llamen por su nombre (una interfaz, un método redefinido,
    // la reflexión, el Dispose de un using, el inicializador estático de otra clase, también el de un Lazy), ni lo que xUnit
    // ejecuta fuera de ellos (los accesorios de la clase y de la colección, los datos de MemberData, de ClassData o de un atributo
    // propio, un BeforeAfterTestAttribute). Tampoco ve el atributo puesto en una propiedad entera (en su método get o set, sí), ni
    // las que no valen por otra causa (un programa que solo hay en Linux, una ruta de Windows).
    public sealed class CategoriaSoloLinuxTests
    {
        private const BindingFlags Todos = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        private static readonly Dictionary<short, OpCode> Codigos = typeof(OpCodes).GetFields(BindingFlags.Static | BindingFlags.Public)
            .Select(c => (OpCode)c.GetValue(null)!).ToDictionary(c => c.Value);

        [Fact]
        public void PruebasQueUsanLoQueNoHayEnWindows_LlevanLaCategoriaSoloLinux()
        {
            // Arrange
            Dictionary<(Module, int), string> caminos = Caminos();

            // Act
            string[] sinCategoria = [.. typeof(CategoriaSoloLinuxTests).Assembly.GetTypes()
                .Where(t => !t.IsAbstract && !IsSoloLinux(t))
                .SelectMany(t => t.GetMethods().Where(m => m.IsDefined(typeof(FactAttribute), inherit: true) && !IsSoloLinux(m)).Select(m => (Clase: t, Prueba: m)))
                .Select(p => (Nombre: $"{p.Clase.FullName}.{p.Prueba.Name}", Camino: Entradas(p.Clase, p.Prueba).Select(e => caminos.GetValueOrDefault(Clave(e))).FirstOrDefault(c => c is not null)))
                .Where(p => p.Camino is not null)
                .Select(p => $"{p.Nombre}: {p.Camino}").Order(StringComparer.Ordinal)];

            // Assert
            _ = caminos.Values.Should().Contain(c => c.EndsWith("File.SetUnixFileMode", StringComparison.Ordinal)).And.Contain(c => c.EndsWith("ArchivoEjecutable.Reinstalar", StringComparison.Ordinal))
                .And.Contain(c => c.EndsWith("HerramientasSshTests.InvocacionConSudo", StringComparison.Ordinal), "la búsqueda encuentra a quienes los usan");
            _ = sinCategoria.Should().BeEmpty($"llegan a algo que no hay en Windows, y a ellas o a su clase les falta [Trait(\"Categoria\", \"SoloLinux\")]:\n{string.Join('\n', sinCategoria)}");
        }

        // Lo que se ejecuta con una prueba: ella y lo de su clase (y de sus bases) que llama xUnit.
        private static IEnumerable<MethodBase> Entradas(Type clase, MethodInfo prueba)
        {
            yield return prueba;
            for (Type? t = clase; t is not null; t = t.BaseType)
                foreach (MethodBase m in t.GetConstructors(Todos).Concat<MethodBase>(t.GetMethods(Todos).Where(m => m.Name is "InitializeAsync" or "DisposeAsync" or "Dispose")))
                    yield return m;
        }

        // Los métodos de las pruebas que llegan a algo que no hay en Windows, cada uno con el camino por el que llega.
        private static Dictionary<(Module, int), string> Caminos()
        {
            Dictionary<(Module, int), List<MethodBase>> llamadores = [];
            Dictionary<(Module, int), string> caminos = [];
            Queue<MethodBase> pendientes = new();
            foreach (MethodBase metodo in typeof(CategoriaSoloLinuxTests).Assembly.GetTypes().SelectMany(t => t.GetConstructors(Todos).Concat<MethodBase>(t.GetMethods(Todos))))
            {
                MethodBase[] llamados = [.. Llamados(metodo)];
                if (llamados.Any(l => l.DeclaringType == typeof(OperatingSystem)))
                    continue;
                foreach (MethodBase llamado in llamados)
                    if (IsAusenteEnWindows(llamado))
                        Anotar(metodo, Nombre(llamado));
                    else if (llamadores.TryGetValue(Clave(llamado), out List<MethodBase>? otros))
                        otros.Add(metodo);
                    else
                        llamadores[Clave(llamado)] = [metodo];
            }

            while (pendientes.TryDequeue(out MethodBase? metodo))
                foreach (MethodBase llamador in llamadores.GetValueOrDefault(Clave(metodo)) ?? [])
                    Anotar(llamador, $"{Nombre(metodo)} → {caminos[Clave(metodo)]}");
            return caminos;

            void Anotar(MethodBase metodo, string camino)
            {
                if (caminos.TryAdd(Clave(metodo), camino))
                    pendientes.Enqueue(metodo);
            }
        }

        // Los métodos que nombra el IL de 'metodo': los que llama y los que guarda en un delegado. El de uno async o un iterador
        // está en su máquina de estados.
        private static IEnumerable<MethodBase> Llamados(MethodBase metodo)
        {
            MethodBase cuerpo = metodo.GetCustomAttribute<StateMachineAttribute>() is { } maquina ? maquina.StateMachineType.GetMethod("MoveNext", Todos)! : metodo;
            byte[] il = cuerpo.GetMethodBody()?.GetILAsByteArray() ?? [];
            for (int i = 0; i < il.Length;)
            {
                OpCode codigo = Codigos[il[i] == 0xFE ? unchecked((short)(0xFE00 | il[++i])) : il[i]];
                i++;
                if (codigo.OperandType == OperandType.InlineMethod)
                    yield return cuerpo.Module.ResolveMethod(BitConverter.ToInt32(il, i), cuerpo.DeclaringType!.GetGenericArguments(), cuerpo.IsGenericMethod ? cuerpo.GetGenericArguments() : null)!;
                i += codigo.OperandType is OperandType.InlineNone ? 0
                    : codigo.OperandType is OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar ? 1
                    : codigo.OperandType is OperandType.InlineVar ? 2
                    : codigo.OperandType is OperandType.InlineI8 or OperandType.InlineR ? 8
                    : codigo.OperandType is OperandType.InlineSwitch ? 4 + (4 * BitConverter.ToInt32(il, i))
                    : 4;
            }
        }

        // Lo del producto no cuenta: el token del modo HTTP lleva ese atributo porque en Windows no se ofrece, y las pruebas de su
        // variable pasan allí.
        private static bool IsAusenteEnWindows(MethodBase metodo) => metodo.Module != typeof(TokenHttp).Module &&
            metodo.GetCustomAttributes<UnsupportedOSPlatformAttribute>().Concat(metodo.DeclaringType?.GetCustomAttributes<UnsupportedOSPlatformAttribute>() ?? []).Any(a => a.PlatformName == "windows");

        private static bool IsSoloLinux(MemberInfo miembro) =>
            miembro.GetCustomAttributesData().Any(a => a.AttributeType == typeof(TraitAttribute) && a.ConstructorArguments is [{ Value: "Categoria" }, { Value: "SoloLinux" }]);

        // Sin los argumentos de tipo: el de la definición.
        private static (Module, int) Clave(MethodBase metodo) => (metodo.Module, metodo.MetadataToken);

        private static string Nombre(MethodBase metodo) => $"{metodo.DeclaringType?.Name}.{metodo.Name}";
    }
}
