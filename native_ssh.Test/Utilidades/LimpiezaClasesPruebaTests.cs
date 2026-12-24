using System.Linq;
using System.Reflection;
using FluentAssertions;

namespace NativeSsh.Test.Utilidades
{
    // xUnit 2 limpia una clase de prueba, y los fixtures de clase y de colección, con IAsyncLifetime.DisposeAsync y con
    // IDisposable.Dispose; IAsyncDisposable no lo conoce (xunit.execution.dotnet 2.9.3 no lo nombra). Una clase que solo
    // implementa IAsyncDisposable no se limpia nunca: su gestor de sesiones sigue vivo y su directorio temporal queda en TMPDIR
    // tras cada prueba (se contaban cientos de ns_sl_con_* y ns_colocacion_* por pasada, uno por prueba).
    public sealed class LimpiezaClasesPruebaTests
    {
        [Fact]
        public void ClasesYFixtures_ConIAsyncDisposable_LlevanIAsyncLifetime()
        {
            // Arrange: las clases con pruebas y los tipos que se piden como fixture.
            Type[] tipos = typeof(LimpiezaClasesPruebaTests).Assembly.GetTypes();
            IEnumerable<Type> conPruebas = tipos.Where(t => t.GetMethods(BindingFlags.Instance | BindingFlags.Public).Any(m => m.IsDefined(typeof(FactAttribute), inherit: true)));
            IEnumerable<Type> fixtures = tipos.SelectMany(t => t.GetInterfaces())
                .Where(i => i.IsGenericType && (i.GetGenericTypeDefinition() == typeof(IClassFixture<>) || i.GetGenericTypeDefinition() == typeof(ICollectionFixture<>)))
                .Select(i => i.GetGenericArguments()[0]);

            // Act
            string[] sinLimpieza = [.. conPruebas.Concat(fixtures).Distinct()
                .Where(t => typeof(IAsyncDisposable).IsAssignableFrom(t) && !typeof(IAsyncLifetime).IsAssignableFrom(t))
                .Select(t => t.FullName!).Order(StringComparer.Ordinal)];

            // Assert
            _ = conPruebas.Should().HaveCountGreaterThan(100, "la búsqueda encuentra las clases con pruebas");
            _ = sinLimpieza.Should().BeEmpty($"xUnit 2 no llama a IAsyncDisposable.DisposeAsync: la limpieza va en IAsyncLifetime.DisposeAsync ({string.Join(", ", sinLimpieza)})");
        }
    }
}
