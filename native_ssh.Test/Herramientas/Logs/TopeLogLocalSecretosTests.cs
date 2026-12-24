using System.Text;
using FluentAssertions;
using NativeSsh.Buffers;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Herramientas.Logs
{
    // El archivo local de ssh_logs con guardarLocal se escribe con los secretos de ssh_input de la sesión cambiados por la
    // marca, en bytes y por trozos: un secreto partido entre dos lecturas del canal tampoco llega al archivo, y el principio
    // de uno que no se completa se guarda tal cual al cerrar.
    public sealed class TopeLogLocalSecretosTests
    {
        private const string Secreto = "Wq4Ex7Rt1Yu5Io8Pa3Sd";

        private static (HerramientasSsh.TopeLogLocal Flujo, MemoryStream Archivo) Escribir(string contenido, int trozo)
        {
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            MemoryStream archivo = new();
            HerramientasSsh.TopeLogLocal flujo = new(archivo, long.MaxValue, [], string.Empty, secretos);
            byte[] bytes = Encoding.UTF8.GetBytes(contenido);
            for (int i = 0; i < bytes.Length; i += trozo)
                flujo.Write(bytes.AsSpan(i, Math.Min(trozo, bytes.Length - i)));
            flujo.Cerrar();
            return (flujo, archivo);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(3)]
        [InlineData(10)]
        [InlineData(4096)]
        public void SecretoPartidoEntreEscrituras_LlegaAlArchivoComoLaMarca(int trozo)
        {
            // Arrange & Act
            (HerramientasSsh.TopeLogLocal flujo, MemoryStream archivo) = Escribir($"uno {Secreto} dos\n{Secreto}|{Secreto}\ntres {Secreto}", trozo);

            // Assert
            string escrito = Encoding.UTF8.GetString(archivo.ToArray());
            _ = escrito.Should().Be($"uno {TapadoSecretos.Marca} dos\n{TapadoSecretos.Marca}|{TapadoSecretos.Marca}\ntres {TapadoSecretos.Marca}");
            _ = flujo.Lineas.Should().Be(3);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(4096)]
        public void PrincipioDeUnSecretoQueNoSeCompleta_SeGuardaTalCualAlCerrar(int trozo)
        {
            // Arrange & Act
            (_, MemoryStream archivo) = Escribir($"fin {Secreto[..9]}", trozo);

            // Assert
            _ = Encoding.UTF8.GetString(archivo.ToArray()).Should().Be($"fin {Secreto[..9]}");
        }

        // El tope del archivo (64 MiB, o lo que quede del cupo de la sesión) a mitad de una marca: el archivo acaba antes de ella,
        // sin un trozo suyo (un trozo no lleva el aviso de la respuesta y pasa el rechazo de las escrituras), y lo que llega
        // después ya no se guarda. Cada tope cae en una posición de la primera marca.
        [Fact]
        public void TopeAMitadDeUnaMarca_ElArchivoAcabaAntesDeElla()
        {
            // Arrange
            int largoMarca = TapadoSecretos.MarcaUtf8.Length;
            byte[] datos = Encoding.UTF8.GetBytes($"uno {Secreto} dos {Secreto} tres\n");
            for (int resto = 1; resto < largoMarca; resto++)
            {
                SecretosSesion secretos = new();
                _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
                MemoryStream archivo = new();
                HerramientasSsh.TopeLogLocal flujo = new(archivo, "uno ".Length + resto, [], string.Empty, secretos);

                // Act
                flujo.Write(datos);
                flujo.Cerrar();

                // Assert
                _ = Encoding.UTF8.GetString(archivo.ToArray()).Should().Be("uno ", $"con el tope a {resto} bytes de la marca");
                _ = flujo.IsCortado.Should().BeTrue();
            }
        }
    }
}
