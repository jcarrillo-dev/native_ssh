using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Sesion;

namespace NativeSsh.Test.Sesion
{
    // Lo que una petición guarda tapado con su sesión se tapa una sola vez: lo ya sellado no se vuelve a tapar, y lo que no lo está
    // se tapa una vez (con la sesión ya liberada, como la marca: no se puede buscar en ella). Tapar otra vez lo sellado con la
    // sesión liberada lo dejaba entero como la marca, y se perdía lo que decía.
    public sealed class TapadoUnaVezTests
    {
        private const string Secreto = "Uv3Tw-Hs8Rq-5Lm";

        // El aviso del final que se queda ssh_reset_shell (TryReservarFinal) y publica después, con el canal ya cerrado
        // (PublicarFinalReservado), en cada orden frente al sello y la liberación de su sesión (ssh_disconnect en medio).
        // - reservar_publicar: con la sesión abierta, tapado una vez;
        // - reservar_sellar_liberar_publicar: sellado al cerrar la sesión, sigue diciendo lo que decía (antes, entero como la marca);
        // - reservar_liberar_publicar: liberada sin sellar, nadie lo pudo tapar: entero como la marca;
        // - sellar_liberar_reservar_publicar: reservado después del sello, nadie lo tapó: entero como la marca (no en claro).
        [Theory]
        [InlineData("reservar_publicar", true)]
        [InlineData("reservar_sellar_liberar_publicar", true)]
        [InlineData("reservar_liberar_publicar", false)]
        [InlineData("sellar_liberar_reservar_publicar", false)]
        public void AvisoReservado_EnCadaOrdenFrenteAlSello_SeTapaUnaVez(string orden, bool isConservaElTexto)
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            Peticion peticion = Nueva(secretos);
            _ = peticion.TryMarcarEjecutando();
            string aviso = $"Un ssh_reset_shell cerró el shell (ruta /srv/{Secreto}/app).";
            string tapado = $"Un ssh_reset_shell cerró el shell (ruta /srv/{TapadoSecretos.Marca}/app).";

            // Act
            bool isPublicada = orden switch
            {
                "reservar_publicar" => peticion.TryReservarFinal(EstadoPeticionEnum.Cancelado, 130, aviso) && peticion.PublicarFinalReservado(),
                "reservar_sellar_liberar_publicar" => peticion.TryReservarFinal(EstadoPeticionEnum.Cancelado, 130, aviso) && SellarYLiberar(peticion, secretos) && peticion.PublicarFinalReservado(),
                "reservar_liberar_publicar" => peticion.TryReservarFinal(EstadoPeticionEnum.Cancelado, 130, aviso) && Liberar(secretos) && peticion.PublicarFinalReservado(),
                _ => SellarYLiberar(peticion, secretos) && peticion.TryReservarFinal(EstadoPeticionEnum.Cancelado, 130, aviso) && peticion.PublicarFinalReservado()
            };

            // Assert
            using (new AssertionScope())
            {
                _ = isPublicada.Should().BeTrue("precondición");
                _ = peticion.Aviso.Should().Be(isConservaElTexto ? tapado : TapadoSecretos.Marca);
            }
        }

        // El mismo, con un aviso de native_ssh que no lleva nada de la sesión (el de ssh_reset_shell): sellado y con la sesión
        // liberada, sigue diciendo lo que decía.
        [Fact]
        public void AvisoReservadoSinNadaDeLaSesion_SelladoYLiberado_SigueTalCual()
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            Peticion peticion = Nueva(secretos);
            _ = peticion.TryMarcarEjecutando();
            const string Aviso = "Un ssh_reset_shell cerró el shell en el que corría.";

            // Act
            bool isPublicada = peticion.TryReservarFinal(EstadoPeticionEnum.Cancelado, 130, Aviso) && SellarYLiberar(peticion, secretos) && peticion.PublicarFinalReservado();

            // Assert
            using (new AssertionScope())
            {
                _ = isPublicada.Should().BeTrue("precondición");
                _ = peticion.Aviso.Should().Be(Aviso);
            }
        }

        // El informe de guardarSalida, sellado al cerrar la sesión (el archivo, sin nada de ella), y lo que llega después (la marca F
        // del final y la vista previa, si el bucle de la sesión sigue tras el tope del cierre del proceso): el archivo sellado se
        // queda como estaba; lo que llega nuevo, ya sin poder buscar en la sesión, sale como la marca.
        [Fact]
        public void InformeGuardado_SelladoYLiberado_LoQueLlegaDespuesNoVuelveATaparLoSellado()
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            Guid nonce = Guid.NewGuid();
            Peticion peticion = Nueva(secretos, nonce);
            _ = peticion.TryMarcarEjecutando();
            const string Archivo = "/tmp/native_ssh-ana/g/salida.out";
            peticion.FiltroGuardado!.Escribir(Encoding.UTF8.GetBytes($"__NSG_{nonce:N}_A_{Convert.ToBase64String(Encoding.UTF8.GetBytes(Archivo))}__\n"));
            _ = SellarYLiberar(peticion, secretos);

            // Act
            peticion.FiltroGuardado.Escribir(Encoding.UTF8.GetBytes($"__NSG_{nonce:N}_F_3_30_0__\n"));
            peticion.FiltroGuardado.FijarVistaPrevia($"línea con /srv/{Secreto}", null);

            // Assert
            InformeGuardado informe = peticion.InformeGuardado!;
            using (new AssertionScope())
            {
                _ = informe.IsTerminado.Should().BeTrue("precondición: la marca F se aplicó");
                _ = informe.Archivo.Should().Be(Archivo, "lo sellado no se vuelve a tapar");
                _ = informe.VistaPrevia.Should().Be(TapadoSecretos.Marca, "lo que llega tras liberar la sesión no se puede tapar con ella");
            }
        }

        private static Peticion Nueva(SecretosSesion secretos, Guid? marcaGuardado = null)
        {
            _ = DestinoSsh.TryParse("ana@servidor", "x", out DestinoSsh destino);
            Peticion peticion = new(destino, "ls", TimeSpan.FromSeconds(10), 1024, TimeProvider.System, marcaGuardado);
            peticion.UsarSecretosSesion(secretos, isTaparEnLaSalida: true);
            return peticion;
        }

        private static bool SellarYLiberar(Peticion peticion, SecretosSesion secretos)
        {
            peticion.Sellar();
            secretos.Liberar();
            return true;
        }

        private static bool Liberar(SecretosSesion secretos)
        {
            secretos.Liberar();
            return true;
        }
    }
}
