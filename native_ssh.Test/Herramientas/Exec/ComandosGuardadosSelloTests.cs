using System.Text;
using FluentAssertions;
using NativeSsh.Buffers;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Exec;
using NativeSsh.Test.Configuracion;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Herramientas.Exec
{
    // El sello de lo que recuerda ssh_search (ComandosGuardados.SellarCon), como el de una petición (Peticion.Sellar): lo sellado
    // se cita después en una cadena JSON, que escapa los controles, así que se tapa viendo el secreto a través de un control o de
    // una secuencia de escape; y con los secretos de las demás sesiones abiertas en ese momento, que pueden cerrarse antes de que
    // se cite. Con secretos de otras sesiones abiertas: en la colección de los secretos vivos, sin otras pruebas a la vez.
    [Collection(ColeccionSecretosVivos.Nombre)]
    public sealed class ComandosGuardadosSelloTests
    {
        [Theory]
        [InlineData("\u001b[0m")]
        [InlineData("\u001b]0;t\u0007")]
        [InlineData("\u0007")]
        [InlineData("\u001b")]
        public void SellarCon_UnSecretoPartidoPorUnControl_QuedaTapado(string partidor)
        {
            // Arrange
            SecretosSesion sesion = new();
            _ = sesion.Registrar(Encoding.UTF8.GetBytes("SelloPartido-4Wz9"));
            ComandosGuardados guardados = new(4);
            guardados.Recordar("a", "ana@servidor:22", $"echo x; : 'SelloPa{partidor}rtido-4Wz9'", sesion);

            // Act
            guardados.SellarCon(sesion);
            sesion.Liberar();
            guardados.SellarCon(sesion);

            // Assert
            _ = guardados.TryBuscarGuardadoPrueba("a", out ComandosGuardados.Recordado recordado).Should().BeTrue();
            _ = recordado.Comando.Should().Be($"echo x; : '{TapadoSecretos.Marca}'");
        }

        // ssh_search cita el comando con la sesión con que se recordó mientras no se ha sellado (ComandosGuardados.TryBuscarParaCitar):
        // en el hueco del cierre en que la sesión ya liberó sus secretos y la segunda pasada del sello aún no llegó (un comando que
        // se recordó a la vez que el cierre), sale entero como la marca, como la descripción de una petición en el mismo hueco.
        // Sin la sesión, ya no se buscaría en ella (ni está entre las abiertas) y saldría en claro.
        [Fact]
        public void Citar_ConLaSesionLiberadaYAunSinSellar_SaleComoLaMarca()
        {
            // Arrange
            const string Dir = "/tmp/native_ssh-ana/0123456789abcdef0123456789abcdef";
            const string Id = "55555555555555555555555555555555";
            SecretosSesion sesion = new();
            _ = sesion.Registrar(Encoding.UTF8.GetBytes("HuecoDelCierre-7Rt2"));
            ComandosGuardados guardados = new(4);
            guardados.Recordar(Id, "ana@srv:22", "echo HuecoDelCierre-7Rt2", sesion);
            sesion.Liberar();

            // Act
            string texto = HerramientasSsh.InterpretarBusqueda(new HerramientasSsh.SalidaLectura(0, MarcasLecturaFalsas.MotorPrueba + "rg\n" + $"{Dir}/{Id}.out\u00001:x\n", string.Empty), MarcasLecturaFalsas.IdPrueba, "x", Dir, 50, HerramientasSsh.ModoBusquedaEnum.Lineas, guardados, "ana@srv:22");

            // Assert
            _ = texto.Should().NotContain("HuecoDelCierre").And.Contain($"{Id}.out: \"{TapadoSecretos.Marca}\"");
        }

        // ssh_search cita un comando aún sin sellar como ssh_status (Recortar): con su sesión y con las demás abiertas. Un secreto de
        // otra sesión abierta que va en el comando sale como la marca, aunque la búsqueda no toque esa sesión.
        [Fact]
        public void Citar_ElSecretoDeOtraSesionAbierta_SaleComoLaMarca()
        {
            // Arrange
            const string Dir = "/tmp/native_ssh-ana/0123456789abcdef0123456789abcdef";
            const string Id = "66666666666666666666666666666666";
            SecretosSesion propia = new();
            SecretosSesion otra = new();
            _ = propia.Registrar(Encoding.UTF8.GetBytes("Propia-Wq3Zt"));
            _ = otra.Registrar(Encoding.UTF8.GetBytes("OtraAlCitar-5Hn8Kd"));
            ComandosGuardados guardados = new(4);
            guardados.Recordar(Id, "ana@srv:22", "echo OtraAlCitar-5Hn8Kd", propia);
            try
            {
                // Act
                string texto = HerramientasSsh.InterpretarBusqueda(new HerramientasSsh.SalidaLectura(0, MarcasLecturaFalsas.MotorPrueba + "rg\n" + $"{Dir}/{Id}.out\u00001:x\n", string.Empty), MarcasLecturaFalsas.IdPrueba, "x", Dir, 50, HerramientasSsh.ModoBusquedaEnum.Lineas, guardados, "ana@srv:22");

                // Assert
                _ = texto.Should().NotContain("OtraAlCitar").And.Contain($"{Id}.out: \"echo {TapadoSecretos.Marca}\"");
            }
            finally
            {
                otra.Liberar();
                propia.Liberar();
            }
        }

        [Fact]
        public void SellarCon_ElSecretoDeOtraSesionAbierta_QuedaTapadoAunqueEsaSeCierreDespues()
        {
            // Arrange
            SecretosSesion propia = new();
            SecretosSesion otra = new();
            _ = propia.Registrar(Encoding.UTF8.GetBytes("Propia-Lm4Vz"));
            _ = otra.Registrar(Encoding.UTF8.GetBytes("OtraAbierta-Kq7Wz3"));
            ComandosGuardados guardados = new(4);
            try
            {
                guardados.Recordar("a", "ana@servidor:22", "echo OtraAbierta-Kq7Wz3", propia);

                // Act
                guardados.SellarCon(propia);
                propia.Liberar();
                guardados.SellarCon(propia);
                otra.Liberar();

                // Assert
                _ = guardados.TryBuscarGuardadoPrueba("a", out ComandosGuardados.Recordado recordado).Should().BeTrue();
                _ = recordado.Comando.Should().Be($"echo {TapadoSecretos.Marca}");
            }
            finally
            {
                otra.Liberar();
                propia.Liberar();
            }
        }
    }
}
