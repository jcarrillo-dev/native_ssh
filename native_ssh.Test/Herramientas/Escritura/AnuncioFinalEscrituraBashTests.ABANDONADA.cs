using System.Reflection;
using System.Text;
using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Comando;

namespace NativeSsh.Test.Herramientas.Escritura
{
    // La orden que coloca el archivo, abandonada por bash sin que el script acabe: sigue con la línea siguiente y sale con 0. Lo hace una señal
    // con bash 5.2 (ContenedorSudoTests.SENALCONTRAMPA) y, con cualquier versión, un número que no lo es dentro de un '$(( … ))': aquí, el
    // del grep que cuenta los saltos del archivo que se va a sobrescribir.
    public sealed partial class AnuncioFinalEscrituraBashTests
    {
        private const string Subido = "subido.parcial";
        private const string GrepQueNoCuenta = "case \" $* \" in *' -c '*) echo '1 2'; exit 0 ;; esac";

        // La colocación de una subida: el contenido es el temporal ya subido, que el script borra al acabar.
        private static ScriptHerramienta ScriptDeSubida(string ruta, string subido, Caso caso, string id)
        {
            byte[] datos = Encoding.UTF8.GetBytes(Nuevo);
            File.WriteAllBytes(subido, datos);
            return (ScriptHerramienta)typeof(HerramientasSsh).GetMethod("ScriptColocacion", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, [$"'{ruta}'", false, caso.IsSobrescribir, id, new ArgumentosScript().Texto("'' '' ").HuellaDe(datos, isConTamano: true), null, $"'{subido}'", caso.IsContar])!;
        }

        [Fact]
        public async Task SubidaConLaColocacionAbandonada_ElScriptSaleConCero_NoSeDaPorHechaYLoSubidoSigueAhi()
        {
            // Act
            Ejecucion e = await EjecutarAsync(new(ConElViejo, string.Empty, string.Empty, "grep", GrepQueNoCuenta, IsSubida: true, IsContar: true), corte: 0);
            InformeEscritura informe = InformeEscritura.Leer(e.Salida, e.Id);

            // Assert
            _ = (e.Codigo, e.Despues).Should().Be((0, Viejo), "precondición: la colocación se abandonó y el script siguió: {0}", e.Salida);
            _ = informe.IsContenidoColocado.Should().BeFalse();
            _ = informe.MensajeError("Fallo.", e.Ruta, e.Codigo, e.Id).Should().StartWith($"La escritura en '{e.Ruta}' terminó con el código 0 sin que el script confirmara que el contenido quedó puesto (petición {e.Id}). No se llegó a modificar '{e.Ruta}'. Compruébalo con ssh_stat o ssh_read_file antes de repetirla.");
            _ = File.Exists(Path.Combine(_directorio, "0", Subido)).Should().BeTrue("lo subido solo se borra con el archivo puesto: {0}", e.Salida);
        }

        // Sin nada detrás de la colocación (el contenido va por la entrada del script), el script acaba con el error de bash.
        [Fact]
        public async Task EscrituraConLaColocacionAbandonada_ElScriptSaleConError()
        {
            // Act
            Ejecucion e = await EjecutarAsync(new(ConElViejo, string.Empty, string.Empty, "grep", GrepQueNoCuenta, IsContar: true), corte: 0);

            // Assert
            _ = (e.Codigo, e.Despues).Should().Be((1, Viejo), e.Salida);
        }

        // Con el archivo puesto, por cualquiera de los tres caminos, lo subido se borra.
        [Theory]
        [InlineData("renombrado", "colocado")]
        [InlineData("enlazado", "colocado")]
        [InlineData("creado sin enlaces", "creado")]
        [InlineData("escrito en el sitio", "escrito")]
        public async Task SubidaColocada_BorraLoSubido(string nombre, string fase)
        {
            // Act
            Ejecucion e = await EjecutarAsync(PorNombre[nombre] with { IsSubida = true }, corte: 0);

            // Assert
            _ = (e.Codigo, e.Despues, e.Fase(e.SoloElFinal)).Should().Be((0, Nuevo, fase), "precondición: {0}", e.Salida);
            _ = File.Exists(Path.Combine(_directorio, "0", Subido)).Should().BeFalse();
        }
    }
}
