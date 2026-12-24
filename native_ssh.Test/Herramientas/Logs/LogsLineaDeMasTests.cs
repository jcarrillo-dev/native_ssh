using System.Text;
using FluentAssertions;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Herramientas.Logs
{
    // Con guardarLocal y 'lineas': el cuerpo pide una de más por sección y QuitarLineaDeMas quita la más antigua si llegó.
    // journalctl -n cuenta ENTRADAS (una entrada ocupa varias líneas; entre dos arranques va «-- Boot … --»),
    // así que en systemd se cuentan y se quitan entradas. En pm2, solo es cabecera la línea con la marca de la llamada
    // (una línea del log igual que la cabecera es un dato), y la marca se quita. Antes se contaban líneas y cualquier línea igual
    // que la cabecera abría una sección.
    public sealed class LogsLineaDeMasTests : IDisposable
    {
        private const string Marca = " ns0123456789abcdef0123456789abcdef";
        private readonly string _ruta = Path.Combine(Path.GetTempPath(), $"ns_lineademas_{Guid.NewGuid():N}.log");

        public void Dispose() => File.Delete(_ruta);

        private HerramientasSsh.LineaDeMas Quitar(string contenido, string[] archivosPm2, int? lineas, string? marca = null, bool isPorEntradas = false)
        {
            File.WriteAllText(_ruta, contenido);
            return HerramientasSsh.QuitarLineaDeMas(_ruta, archivosPm2, lineas, marca, isPorEntradas);
        }

        private string Queda => File.ReadAllText(_ruta);

        private const string E1 = "2026-11-05T03:57:14+01:00 h svc[1]: e1 l1\n   e1 l2\n";
        private const string E2 = "2026-11-05T03:57:15+01:00 h svc[1]: e2 l1\n   e2 l2\n";
        private const string E3 = "2026-11-05T03:57:16+01:00 h svc[1]: e3\n";
        private const string Boot = "-- Boot 6d3b0c3d2f0e4c1f8a9b0c1d2e3f4a5b --\n";

        // A: tres entradas (de dos líneas) con lineas=2: había más; se quita la primera ENTERA, con su continuación.
        [Fact]
        public void Systemd_EntradasMultilinea_QuitaLaPrimeraEntradaEntera()
        {
            // Act
            HerramientasSsh.LineaDeMas r = Quitar(E1 + E2 + E3, [], 2, isPorEntradas: true);

            // Assert
            _ = Queda.Should().Be(E2 + E3);
            _ = r.IsTruncado.Should().BeTrue();
            _ = r.Lineas.Should().Be(2);
            _ = r.Bytes.Should().Be(Encoding.UTF8.GetByteCount(E1));
            _ = r.Entradas.Should().Be(2);
        }

        // B: exactamente dos entradas (la primera de dos líneas) con lineas=2: no había más; no se quita nada (antes se quitaba
        // la primera línea de e1, dejando su continuación huérfana, y se decía TRUNCADO).
        [Fact]
        public void Systemd_DosEntradasConUnaMultilinea_NoQuitaNada()
        {
            // Act
            HerramientasSsh.LineaDeMas r = Quitar(E1 + E3, [], 2, isPorEntradas: true);

            // Assert
            _ = Queda.Should().Be(E1 + E3);
            _ = r.IsTruncado.Should().BeFalse();
            _ = r.Entradas.Should().Be(2);
        }

        // C: el marcador de arranque no es una entrada: con dos entradas que lo cruzan no se quita nada; con tres, la primera y
        // el marcador que la separa de la segunda.
        [Fact]
        public void Systemd_MarcadorDeArranque_NoCuentaYSeVaConLaEntradaQuitada()
        {
            // Act
            HerramientasSsh.LineaDeMas dos = Quitar(E1 + Boot + E3, [], 2, isPorEntradas: true);
            string quedaDos = Queda;
            HerramientasSsh.LineaDeMas tres = Quitar(E1 + Boot + E2 + E3, [], 2, isPorEntradas: true);

            // Assert
            _ = quedaDos.Should().Be(E1 + Boot + E3);
            _ = dos.IsTruncado.Should().BeFalse();
            _ = Queda.Should().Be(E2 + E3);
            _ = tres.Lineas.Should().Be(3);
            _ = tres.Entradas.Should().Be(2);
        }

        // Sin lineas (todas, o el archivo cortado): no se quita nada, pero se cuentan las entradas.
        [Fact]
        public void Systemd_SinLineas_SoloCuentaLasEntradas()
        {
            // Act
            HerramientasSsh.LineaDeMas r = Quitar(E1 + Boot + E2 + E3, [], null, isPorEntradas: true);

            // Assert
            _ = r.IsTruncado.Should().BeFalse();
            _ = r.Bytes.Should().Be(0);
            _ = r.Entradas.Should().Be(3);
        }

        // Sin entradas (con -n, la salida es por líneas fuera de systemd): como antes, una línea de más se quita.
        [Fact]
        public void PorLineas_LineaDeMas_SeQuitaLaPrimera()
        {
            // Act
            HerramientasSsh.LineaDeMas r = Quitar("a\nb\nc\n", [], 2);

            // Assert
            _ = Queda.Should().Be("b\nc\n");
            _ = r.Lineas.Should().Be(1);
            _ = r.Entradas.Should().BeNull();
        }

        // pm2: una línea del log igual que la cabecera de otro archivo, sin la marca, es un dato: la sección de app-error.log
        // tiene lineas + 1 líneas (con ella) y se recorta; las marcas de las cabeceras se quitan.
        [Fact]
        public void Pm2_LineaIgualQueLaCabecera_EsUnDatoYLasMarcasSeQuitan()
        {
            // Arrange
            string contenido = $"==> «app-out.log» <=={Marca}\nl1\n==> «app-error.log» <=={Marca}\nl2\n==> «app-out.log» <==\nl3\n";

            // Act
            HerramientasSsh.LineaDeMas r = Quitar(contenido, ["app-out.log", "app-error.log"], 2, Marca);

            // Assert
            _ = Queda.Should().Be("==> «app-out.log» <==\nl1\n==> «app-error.log» <==\n==> «app-out.log» <==\nl3\n");
            _ = r.Secciones.Should().Equal("app-error.log");
            _ = r.Lineas.Should().Be(1);
            _ = r.Bytes.Should().Be((2 * Encoding.UTF8.GetByteCount(Marca)) + 3);
        }

        // pm2 sin lineas: no se quita ninguna línea, pero sí las marcas.
        [Fact]
        public void Pm2_SinLineas_SoloQuitaLasMarcas()
        {
            // Act
            HerramientasSsh.LineaDeMas r = Quitar($"==> «app-out.log» <=={Marca}\nl1\nl2\nl3\n", ["app-out.log"], null, Marca);

            // Assert
            _ = Queda.Should().Be("==> «app-out.log» <==\nl1\nl2\nl3\n");
            _ = r.IsTruncado.Should().BeFalse();
            _ = r.Lineas.Should().Be(0);
        }
    }
}
