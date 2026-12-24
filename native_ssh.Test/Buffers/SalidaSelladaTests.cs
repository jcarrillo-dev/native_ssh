using System.Text;
using FluentAssertions;
using NativeSsh.Buffers;
using NativeSsh.Herramientas.Core;

namespace NativeSsh.Test.Buffers
{
    // La salida de un comando con los secretos de su sesión, al cerrarse esta (BufferSalida.Sellar y lo que pasa si la sesión
    // los libera sin sellarla):
    // - sellada y liberados los secretos, la salida da lo mismo que con la sesión abierta, y en sus bytes no queda ningún
    //   secreto (ni el literal ni el que una secuencia en medio recomponía), aunque mientras la sesión vivía se quedaran como
    //   llegaron;
    // - liberados sin sellarla (solo si se liberan por otro camino que el cierre del gestor), lo que tiene ya no se puede buscar:
    //   la página sale entera como la marca, y lo que llegue la rellena entera;
    // - lo que native_ssh escribe tras sellarla, sin nada del servidor (el final de una transferencia que llegó tarde), sale tal
    //   cual;
    // - tras un descarte por el tope, la primera página sellada empieza donde empezaba con la sesión abierta: lo que esta no
    //   daba (el final de un secreto cuyo principio se soltó, que ya no se puede reconocer) tampoco sale después.
    public sealed class SalidaSelladaTests
    {
        private const string Secreto = "Sell4doKq9Zx";

        private static byte[] U(string texto) => Encoding.UTF8.GetBytes(texto);

        private static (BufferSalida Salida, SecretosSesion Sesion) ConSesion()
        {
            SecretosSesion sesion = new();
            _ = sesion.Registrar(U(Secreto));
            BufferSalida salida = new(1 << 20, TimeProvider.System);
            salida.UsarSecretosSesion(sesion);
            return (salida, sesion);
        }

        private static string Crudo(BufferSalida salida)
        {
            byte[] destino = new byte[salida.Longitud + 64];
            LecturaSalida lectura = salida.Leer(0, destino);
            return Encoding.UTF8.GetString(destino, 0, lectura.Copiados);
        }

        private static string Texto(BufferSalida salida) => PaginadorSalida.Leer(salida, 0, 65536, isFinalizada: true).Texto;

        [Fact]
        public void Sellada_DaLoMismoQueAbiertaYSusBytesNoGuardanElSecreto()
        {
            // Arrange: el secreto entero y otra vez con un color en medio.
            (BufferSalida salida, SecretosSesion sesion) = ConSesion();
            salida.Escribir(U($"a={Secreto} b={Secreto[..5]}\u001b[31m{Secreto[5..]} fin\n"));
            salida.Cerrar();
            string abierta = Texto(salida);
            string crudoAbierta = Crudo(salida);

            // Act
            PaginadorSalida.Sellar(salida);
            sesion.Liberar();
            string cerrada = Texto(salida);
            string crudoCerrada = Crudo(salida);

            // Assert
            _ = crudoAbierta.Should().Contain(Secreto, "con la sesión viva, los bytes se quedan como llegaron");
            _ = abierta.Should().Be($"a={TapadoSecretos.Marca} b={TapadoSecretos.Marca} fin\n");
            _ = cerrada.Should().Be(abierta);
            _ = crudoCerrada.Should().NotContain(Secreto[..5]).And.NotContain(Secreto[5..]);
        }

        [Fact]
        public void LiberadaSinSellar_LaPaginaSaleEnteraComoLaMarcaYLoQueLlegaSeRellena()
        {
            // Arrange: un secreto con un color en medio, que solo encuentra la búsqueda en lo limpio.
            (BufferSalida salida, SecretosSesion sesion) = ConSesion();
            salida.Escribir(U($"x={Secreto[..5]}\u001b[31m{Secreto[5..]}\n"));

            // Act
            sesion.Liberar();
            string pagina = Texto(salida);
            salida.Escribir(U("despues\n"));
            string crudo = Crudo(salida);

            // Assert
            _ = pagina.Should().Be(TapadoSecretos.Marca);
            _ = crudo.Should().NotContain(Secreto[..5]).And.NotContain(Secreto[5..]).And.NotContain("despues");
        }

        [Fact]
        public void Sellada_LoQueEscribeNativeSshSaleTalCual_YLoDemasTapado()
        {
            // Arrange
            (BufferSalida salida, SecretosSesion sesion) = ConSesion();
            salida.Escribir(U("previo\n"));
            PaginadorSalida.Sellar(salida);
            sesion.Liberar();

            // Act
            salida.Escribir(U("del servidor\n"));
            salida.EscribirPropio(U("propio de native_ssh\n"));

            // Assert
            _ = Texto(salida).Should().Be($"previo\n{TapadoSecretos.Marca}propio de native_ssh\n");
        }

        [Fact]
        public void Sellada_TrasUnDescarte_NoDaLoQueLaAbiertaNoDaba()
        {
            // Arrange: con un tope de 1 byte la salida se queda con su último segmento, y lo que suelta acaba dentro del color que
            // parte el secreto: lo que queda empieza por el resto del color y el final del secreto, que ninguna búsqueda puede
            // reconocer ya.
            SecretosSesion sesion = new();
            _ = sesion.Registrar(U(Secreto));
            BufferSalida salida = new(1, TimeProvider.System);
            salida.UsarSecretosSesion(sesion);
            salida.Escribir(U(new string('a', BufferSalida.TamanoSegmento - 7) + Secreto[..5] + "\u001b[31m" + Secreto[5..] + "\nfin\n"));
            salida.Cerrar();
            PaginaSalida abierta = PaginadorSalida.Leer(salida, 0, 65536, isFinalizada: true);

            // Act
            PaginadorSalida.Sellar(salida);
            sesion.Liberar();
            PaginaSalida cerrada = PaginadorSalida.Leer(salida, 0, 65536, isFinalizada: true);

            // Assert
            _ = abierta.Texto.Should().NotContain(Secreto[5..]);
            _ = cerrada.Should().Be(abierta);
        }
    }
}
