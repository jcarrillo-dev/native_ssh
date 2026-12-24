using System.Text;
using FluentAssertions;
using NativeSsh.Protocolo.Comando;

namespace NativeSsh.Test.Protocolo.Comando
{
    // El recorte de stdout hasta la marca de inicio del programa de los canales exec, con la marca entera o partida entre
    // bloques en cualquier punto.
    public sealed partial class FiltroMarcaInicioTests
    {
        private const string Nonce = "0123456789abcdef0123456789abcdef";
        private const string Marca = "__NS_EXEC_" + Nonce + "\n";

        // Pasa 'bloques' por el filtro y devuelve lo que deja pasar (y si vio la marca).
        private static (string Paso, bool IsMarcaVista) Filtrar(params string[] bloques)
        {
            FiltroMarcaInicio filtro = default;
            StringBuilder paso = new();
            foreach (string bloque in bloques)
            {
                byte[] bytes = Encoding.Latin1.GetBytes(bloque);
                int desde = filtro.Filtrar(bytes);
                _ = paso.Append(Encoding.Latin1.GetString(bytes, desde, bytes.Length - desde));
            }

            _ = filtro.Nonce.Should().Be(filtro.IsMarcaVista ? UltimoNonce(bloques) : null);
            return (paso.ToString(), filtro.IsMarcaVista);
        }

        [System.Text.RegularExpressions.GeneratedRegex("__NS_EXEC_([0-9a-f]{32})\n")]
        private static partial System.Text.RegularExpressions.Regex LineaInicio();

        // El nonce de la primera línea de inicio entera del texto (el que el filtro debe aprender).
        private static string? UltimoNonce(string[] bloques) =>
            LineaInicio().Match(string.Concat(bloques)) is { Success: true } m ? m.Groups[1].Value : null;

        [Theory]
        [InlineData(new[] { Marca + "datos" }, "datos")]
        [InlineData(new[] { "Bienvenido\n" + Marca + "datos" }, "datos")]
        [InlineData(new[] { Marca }, "")]
        [InlineData(new[] { "__NS_EXEC_ERR_" + Nonce + "\n" + Marca + "__NS_EXEC_ERR_x\n" }, "__NS_EXEC_ERR_x\n")]
        [InlineData(new[] { Marca + Marca }, Marca)]
        [InlineData(new[] { "_" + Marca + "x" }, "x")]
        [InlineData(new[] { "__NS_EXEC__NS_EXEC_" + Nonce + "\nx" }, "x")]
        [InlineData(new[] { "__NS_EXEC_0123", "456789abcdef0123456789abcdef", "\nx" }, "x")]
        [InlineData(new[] { "__", "_", "NS_EXEC_" + Nonce + "\nx" }, "x")]
        [InlineData(new[] { "__NS_EXEC_FIN_" + Nonce + ":000\n", Marca, "y" }, "y")]
        public void Filtrar_ConLaMarca_DejaSoloLoDeDetras(string[] bloques, string esperado)
        {
            // Act
            (string paso, bool isMarcaVista) = Filtrar(bloques);

            // Assert
            _ = paso.Should().Be(esperado);
            _ = isMarcaVista.Should().BeTrue();
        }

        [Theory]
        [InlineData("")]
        [InlineData("Bienvenido\n")]
        [InlineData("__NS_EXEC_" + Nonce)]
        [InlineData("__NS_EXEC_" + Nonce + "\r\n")]
        [InlineData("__NS_EXEC_0123456789ABCDEF0123456789ABCDEF\n")]
        [InlineData("__NS_EXEC_0123456789abcdef0123456789abcde\n")]
        [InlineData("__NS_EXEC_ERR_" + Nonce + "\n")]
        [InlineData("__NS_EXEC__\n")]
        public void Filtrar_SinLaMarca_NoDejaPasarNada(string texto)
        {
            // Act
            (string paso, bool isMarcaVista) = Filtrar(texto, texto);

            // Assert
            _ = paso.Should().BeEmpty();
            _ = isMarcaVista.Should().BeFalse();
        }

        // Propiedad: con cualquier prefijo (hecho de trozos de la marca y otros bytes) y la marca partida en cualquier punto,
        // deja pasar exactamente lo que sigue a la primera aparición entera de la marca.
        [Fact]
        public void Filtrar_PartidoEnCualquierPunto_IgualQueBuscarEnElTextoEntero()
        {
            // Arrange
            Random azar = new(20261020);
            string[] piezas = ["_", "__", "__NS_", "__NS_EXEC_", "__NS_EXEC_ERR_", "__NS_EXEC_FIN_", Nonce, Nonce[..7], Nonce[7..], "\n", "x", "N", "S", "E", "ABC", Marca];
            for (int caso = 0; caso < 20000; caso++)
            {
                StringBuilder texto = new();
                int cantidad = azar.Next(0, 12);
                for (int i = 0; i < cantidad; i++)
                    _ = texto.Append(piezas[azar.Next(piezas.Length)]);
                string entero = texto.ToString();
                int posicion = LineaInicio().Match(entero) is { Success: true } m ? m.Index : -1;
                string esperado = posicion < 0 ? "" : entero[(posicion + Marca.Length)..];

                List<string> bloques = [];
                int inicio = 0;
                while (inicio < entero.Length)
                {
                    int largo = azar.Next(1, 6);
                    largo = Math.Min(largo, entero.Length - inicio);
                    bloques.Add(entero.Substring(inicio, largo));
                    inicio += largo;
                }

                // Act
                (string paso, bool isMarcaVista) = Filtrar([.. bloques]);

                // Assert
                _ = (paso, isMarcaVista).Should().Be((esperado, posicion >= 0), $"«{entero.Replace("\n", "\\n", StringComparison.Ordinal)}» en [{string.Join("|", bloques).Replace("\n", "\\n", StringComparison.Ordinal)}]");
            }
        }

        // La marca de stderr en lo recortado (un perfil con '2>&1' la manda a stdout delante de la de stdout), entera o
        // partida entre bloques de cualquier tamaño, también detrás de un eco del perfil; nunca la que va detrás de la marca
        // (contenido del script) ni un eco que solo se le parezca: sin el nonce de la llamada (un perfil que imprime el
        // literal en su bienvenida daba antes el error de la mezcla) o con otro.
        [Theory]
        [InlineData("__NS_EXEC_ERR_" + Nonce + "\n" + Marca + "datos", true)]
        [InlineData("Bienvenido al servidor, una línea larga del perfil\n__NS_EXEC_ERR_" + Nonce + "\n" + Marca + "datos", true)]
        [InlineData("__NS_EXEC_ERR_" + Marca + "datos", false)]
        [InlineData("Bienvenido a prod __NS_EXEC__ __NS_EXEC_ERR__\n" + Marca + "datos", false)]
        [InlineData("__NS_EXEC_ERR_ffffffffffffffffffffffffffffffff\n" + Marca + "datos", false)]
        [InlineData(Marca + "__NS_EXEC_ERR_" + Nonce + "\ndatos", false)]
        [InlineData("Bienvenido\n" + Marca + "datos __NS_EXEC_ERR_", false)]
        [InlineData("__NS_EXEC_ER\n" + Marca, false)]
        [InlineData("_NS_EXEC_ERR_\n" + Marca, false)]
        [InlineData(Marca, false)]
        public void Filtrar_MarcaDeErroresDelante_SeVeSoloEnLoRecortado(string texto, bool isEsperada)
        {
            byte[] entero = Encoding.UTF8.GetBytes(texto);
            for (int largo = 1; largo <= entero.Length; largo++)
            {
                // Arrange
                FiltroMarcaInicio filtro = default;

                // Act
                for (int inicio = 0; inicio < entero.Length; inicio += largo)
                    _ = filtro.Filtrar(entero.AsSpan(inicio, Math.Min(largo, entero.Length - inicio)));

                // Assert
                _ = filtro.IsMarcaErroresDelante.Should().Be(isEsperada, $"bloques de {largo} bytes");
            }
        }
    }
}
