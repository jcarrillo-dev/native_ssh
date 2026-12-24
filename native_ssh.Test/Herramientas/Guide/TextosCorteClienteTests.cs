using System.ComponentModel;
using System.Linq;
using System.Reflection;
using FluentAssertions;
using ModelContextProtocol.Server;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Herramientas.Guide
{
    // Claude Code corta las instructions y la descripción de cada herramienta hacia los 4096 caracteres (medido: el corte
    // cae entre los caracteres 4017 y 4100, con «… [truncated]»). Lo que pase de ahí no llega al modelo. Todos miden menos
    // de 4000, como dicen los documentos: por debajo del corte más temprano medido (4017), que depende del cliente y de su
    // versión, y no hay más mediciones. Se cuenta string.Length (unidades UTF-16; los textos no llevan caracteres fuera del plano
    // básico, así que es el número de caracteres), no bytes: una tilde es un carácter y dos bytes.
    public sealed class TextosCorteClienteTests
    {
        internal const int Tope = 4000;

        public static TheoryData<string> Herramientas()
        {
            TheoryData<string> datos = [];
            foreach (MethodInfo metodo in typeof(HerramientasSsh).GetMethods())
                if (metodo.GetCustomAttribute<McpServerToolAttribute>() is { Name: { } nombre })
                    datos.Add(nombre);
            return datos;
        }

        [Fact]
        public void Instrucciones_PorDebajoDelTope() =>
            _ = InstruccionesServidor.Texto.Length.Should().BeLessThan(Tope);

        [Fact]
        public void SinCaracteresFueraDelPlanoBasico()
        {
            // Arrange
            List<string> textos = [InstruccionesServidor.Texto];
            foreach (MethodInfo metodo in typeof(HerramientasSsh).GetMethods())
                if (metodo.GetCustomAttribute<McpServerToolAttribute>() is not null)
                    textos.Add(metodo.GetCustomAttribute<DescriptionAttribute>()!.Description);

            // Assert
            foreach (string texto in textos)
                _ = texto.Any(char.IsSurrogate).Should().BeFalse("string.Length cuenta caracteres solo si no hay pares sustitutos");
        }

        [Theory]
        [MemberData(nameof(Herramientas))]
        public void Descripcion_PorDebajoDelTope(string herramienta)
        {
            // Arrange
            MethodInfo metodo = typeof(HerramientasSsh).GetMethods().Single(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name == herramienta);

            // Act
            int longitud = metodo.GetCustomAttribute<DescriptionAttribute>()!.Description.Length;

            // Assert
            _ = longitud.Should().BeLessThan(Tope);
        }
        // El tope vale también para la descripción de cada parámetro (el CHANGELOG dice «cada
        // descripción»), y sin pares sustitutos.
        [Theory]
        [MemberData(nameof(Herramientas))]
        public void DescripcionesDeLosParametros_PorDebajoDelTope(string herramienta)
        {
            // Arrange
            MethodInfo metodo = typeof(HerramientasSsh).GetMethods().Single(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name == herramienta);

            // Act
            string[] descripciones = [.. metodo.GetParameters().Select(p => p.GetCustomAttribute<DescriptionAttribute>()?.Description).OfType<string>()];

            // Assert
            _ = descripciones.Should().OnlyContain(d => d.Length < Tope);
            _ = descripciones.Should().OnlyContain(d => !d.Any(char.IsSurrogate));
        }
    }
}
