using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Protocolo.Comando;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // Ninguna orden de un script con una trampa para una señal lleva dos sustituciones (SustitucionesPorOrden): con bash 5.2 la señal se
    // perdía, la orden que colocaba el archivo se abandonaba y el script salía con 0 sin haber escrito.
    public sealed partial class SustitucionesPorOrdenTests
    {
        private static T Privado<T>(string nombre, params object?[] argumentos) =>
            (T)typeof(HerramientasSsh).GetMethod(nombre, BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, argumentos)!;

        private static string Colocacion(bool isSobrescribir, string? origen, bool isContar) =>
            Privado<ScriptHerramienta>("ScriptColocacion", "'/srv/f'", false, isSobrescribir, new string('a', 32), new ArgumentosScript().Texto("'' '' 2 x 'y 2'"), origen is null ? "x\n"u8.ToArray() : null, origen, isContar).Script;

        // Los scripts del producto que ponen una trampa a una señal (Trampas_SoloEnLosScriptsConocidos: si aparece otro, tiene que venir aquí).
        private static readonly Dictionary<string, string> Guiones = new(StringComparer.Ordinal)
        {
            ["archivo nuevo"] = Colocacion(isSobrescribir: false, null, isContar: false),
            ["sobrescribir"] = Colocacion(isSobrescribir: true, null, isContar: true),
            ["subida nueva"] = Colocacion(isSobrescribir: false, "'/tmp/s'", isContar: false),
            ["subida que sobrescribe"] = Colocacion(isSobrescribir: true, "'/tmp/s'", isContar: false),
            ["canal exec"] = (string)typeof(ConstructorComandoExec).GetField("Programa", BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!,
        };

        public static TheoryData<string> Nombres => [.. Guiones.Keys];

        [Theory]
        [MemberData(nameof(Nombres))]
        public void ScriptConTrampas_NingunaOrdenLlevaDosSustituciones(string nombre)
        {
            // Act
            List<string> dobles = SustitucionesPorOrden.Dobles(Guiones[nombre]);

            // Assert
            _ = TrampaDeSenal().IsMatch(Guiones[nombre]).Should().BeTrue("precondición: el script pone una trampa a una señal");
            _ = dobles.Should().BeEmpty("con bash 5.2, una señal durante la primera abandona la orden sin acabar el script: una sustitución por orden, cada una en su asignación");
        }

        // Una orden puesta de trampa a HUP, INT, TERM u otra señal que llega de fuera (no EXIT ni DEBUG). Una vacía o un '-' no cuentan: no
        // ejecutan nada.
        [GeneratedRegex(@"\btrap\s+(?:""[^""]+""|'[^']+'|\\""[^""\\]+\\""|[A-Za-z_]\w*)(?:\s+[A-Z0-9]+)*\s+(?:HUP|INT|TERM|QUIT|PIPE|USR1|USR2|ALRM)\b", RegexOptions.CultureInvariant)]
        private static partial Regex TrampaDeSenal();

        [Theory]
        [InlineData("trap 'interrumpir 129' HUP", true)]
        [InlineData("trap limpiar INT TERM", true)]
        [InlineData("trap \"vencido=1\" USR1; set -m", true)]
        [InlineData("\"exec 3>&2; trap \\\"vencido=1\\\" USR1; set -m; \"", true)]
        [InlineData("trap '' PIPE", false)]
        [InlineData("trap '' HUP INT TERM", false)]
        [InlineData("\"trap \\\"\\\" PIPE; echo __NS \"", false)]
        [InlineData("trap - TERM", false)]
        [InlineData("trap limpiar EXIT", false)]
        public void TrampaDeSenal_SoloSiEjecutaUnaOrden(string texto, bool isTrampa) =>
            _ = TrampaDeSenal().IsMatch(texto).Should().Be(isTrampa);

        [Fact]
        public void Trampas_SoloEnLosScriptsConocidos()
        {
            // Arrange
            DirectoryInfo raiz = new(AppContext.BaseDirectory);
            while (!File.Exists(Path.Combine(raiz.FullName, "native_ssh.slnx")))
                raiz = raiz.Parent ?? throw new InvalidOperationException("No se encontró native_ssh.slnx por encima de las pruebas.");

            // Act
            string producto = Path.Combine(raiz.FullName, "native_ssh");
            string[] conTrampas = [.. Directory.EnumerateFiles(producto, "*.cs", SearchOption.AllDirectories)
                .Where(f => !Path.GetRelativePath(producto, f).Split(Path.DirectorySeparatorChar)[0].Equals("obj", StringComparison.Ordinal))
                .Where(f => File.ReadLines(f).Any(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal) && TrampaDeSenal().IsMatch(l)))
                .Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal)];

            // Assert
            _ = conTrampas.Should().Equal(["ConstructorComandoExec.cs", "HerramientasSsh.COMUN.ESCRITURA.cs"], "un script nuevo con una trampa tiene que entrar en Guiones");
        }

        // Medido con bash 5.2.26 y 5.2.37, mandándose la señal desde A: con las primeras el script sigue como si nada; con las segundas,
        // la trampa corre y el script acaba.
        [Theory]
        [InlineData("[ \"$(A)\" = \"$(B)\" ]")]
        [InlineData("a=\"$(A)$(B)\"")]
        [InlineData("a=$(A) b=$(B)")]
        [InlineData("local a=$(A) b=$(B)")]
        [InlineData("echo \"$(A)\" \"$(B)\" >/dev/null")]
        [InlineData("l=( $(A) $(B) )")]
        [InlineData("[[ -n $(A) && -n $(B) ]]")]
        [InlineData("a=${x:-$(A)}$(B)")]
        [InlineData("a=$(( $(A) + $(B) ))")]
        [InlineData("echo \"$(A)\" > \"/tmp/$(B)x\"")]
        [InlineData("if true; then [ \"$(A | cut -c 11)\" = \"$(B \"$1\" 2>/dev/null)\" ] || return 1; fi")]
        [InlineData("cat <(A) <(B)")]
        [InlineData("a=`A``B`")]
        public void OrdenConDos_SeEncuentra(string orden) =>
            _ = SustitucionesPorOrden.Dobles($"f() {{\n  {orden}\n}}\nf # \"$(A)$(B)\"\n").Should().ContainSingle();

        [Theory]
        [InlineData("a=$(A); b=$(B)")]
        [InlineData("a=$(A) || b=$(B) || { c=$(C); }")]
        [InlineData("[ -n \"$(A)\" ] && b=$(B)")]
        [InlineData("[[ -n $(A) ]] && b=$(B)")]
        [InlineData("if [ \"$(A)\" = a ]; then b=$(B); else b=$(C); fi")]
        [InlineData("while [ \"$(A)\" = a ]; do b=$(B); break; done")]
        [InlineData("case $(A) in x|*'y z'*) b=$(B) ;; *) [ \"$(B)\" = b ] ;; esac")]
        [InlineData("for i in $(A); do b=$(B); done")]
        [InlineData("f() { b=$(B); }; f \"$(A)\"")]
        [InlineData("( x=$(A) ); b=$(B)")]
        [InlineData("a=$(A; case $x in y) echo \"$(B)$(C)\" ;; esac)")]
        [InlineData("echo '$(A)$(B)' \"\\$(A)$(B)\" 2>&1 &")]
        [InlineData("A | tr -d '\\n'; [ \"$(( tam ))\" = \"$(B)\" ]")]
        public void OrdenesConUna_NoSeSenalan(string ordenes) =>
            _ = SustitucionesPorOrden.Dobles($"f() {{\n  {ordenes}\n}}\n").Should().BeEmpty();
    }
}
