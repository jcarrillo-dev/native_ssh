using System.Reflection;
using System.Text;
using FluentAssertions;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;

namespace NativeSsh.Test.Herramientas.Transferencia
{
    // Una transferencia que falla, se cancela o agota su plazo (y el volcado de un contenido grande de ssh_write_file, que
    // termina por el mismo sitio) guarda en su estado el resultado que da ssh_status, con lo que dijo el servidor (su error, el
    // stderr de un script). Se conserva con la petición también tras ssh_disconnect: lo guarda la petición al publicar su final
    // (Peticion.TryFinalizarConTexto), con los secretos de la sesión tapados.
    public sealed class ResultadoTransferenciaTapadoTests
    {
        private const string Secreto = "Fz8Kq3Lm6Np9Rs2Tv5WxYb";

        [Theory]
        [InlineData("Cancelada")]
        [InlineData("Plazo")]
        [InlineData("Error")]
        public void Finalizar_ElResultadoQueCitaElSecretoDeLaSesion_SeGuardaTapado(string fin)
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            _ = DestinoSsh.TryParse("ana@servidor", "x", out DestinoSsh destino);
            EstadoTransferencia estado = new("ssh_download_file", "/srv/a", "a", TimeProvider.System);
            Peticion peticion = new(destino, "[ssh_download_file] /srv/a -> a", TimeSpan.FromMinutes(1), 1 << 20, TimeProvider.System) { Transferencia = estado };
            peticion.UsarSecretosSesion(secretos, isTaparEnLaSalida: true);
            Type tipoFin = typeof(HerramientasSsh).GetNestedType("FinTransferenciaEnum", BindingFlags.NonPublic) ?? throw new InvalidOperationException("HerramientasSsh ya no tiene FinTransferenciaEnum: esta prueba hay que llevarla a donde termine ahora una transferencia.");
            MethodInfo finalizar = typeof(HerramientasSsh).GetMethod("Finalizar", BindingFlags.NonPublic | BindingFlags.Static, [typeof(Peticion), tipoFin, typeof(string)]) ?? throw new InvalidOperationException("HerramientasSsh ya no tiene Finalizar: esta prueba hay que llevarla a donde termine ahora una transferencia.");

            // Act
            _ = finalizar.Invoke(null, [peticion, Enum.Parse(tipoFin, fin), $"La bajada falló. stderr del servidor: no se pudo abrir /srv/{Secreto}/a."]);

            // Assert
            _ = estado.Resultado.Should().NotContain(Secreto).And.Contain($"/srv/{TapadoSecretos.Marca}/a");
        }
    }
}
