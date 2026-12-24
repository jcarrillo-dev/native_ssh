using System.Net;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Herramientas.Escritura
{
    public sealed partial class ColocacionInterrumpidaTests
    {
        // Lo que anuncia en base64 el script de una escritura (la copia de seguridad y el temporal) llega a su error sin pasar por
        // ningún tapado (base64 no es ninguna forma de un secreto): EjecutarEscrituraAsync le pasa a InformeEscritura los secretos
        // de la sesión de la petición, y el error lo cita tapado sin el contexto de la llamada (aquí no hay filtro). El script muere
        // sin anunciar cómo terminó: el error dice lo que quedó en el servidor (la copia del original).
        [Fact]
        public async Task Escritura_LaCopiaAnunciadaConUnSecreto_ElErrorLaCitaTapadaSinElContexto()
        {
            // Arrange
            const string Secreto = "Qx7v\"Wz\u2028n-k9";
            const string Ruta = "/srv/anuncio_secreto.txt";
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear();
            _ = await herramientas.EjecutarAsync("ventana.ejemplo", "true", esperarSegundos: 10);
            SecretosSesion secretos = _gestor!.SesionConClave(_gestor.ParsearDestino("ventana.ejemplo").ClaveSesion)!.Secretos;
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            string copia = Convert.ToBase64String(Encoding.UTF8.GetBytes("/srv/d " + Secreto + "/.anuncio.orig"));
            string temporal = Convert.ToBase64String(Encoding.UTF8.GetBytes("/srv/d " + Secreto + "/.anuncio.tmp"));
            _guionExtra = comando =>
            {
                if (!ConexionFalsa.IsPrimerArgumento(comando, Ruta))
                    return null;

                string marca = $"__NS_W_{ExtraerIdMarcasEscritura(comando)}__ ";
                return new RespuestaFalsa($"{marca}tmp {temporal}\n{marca}copia {copia}\n{marca}fase escribiendo\n{marca}fase restaurando\n{marca}fase fallido\n", 1);
            };

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync("ventana.ejemplo", Ruta, "contenido", overwrite: true))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            using (new AssertionScope())
            {
                _ = error.Message.Should().Contain("/srv/d " + TapadoSecretos.Marca + "/.anuncio.orig");
                _ = error.Message.Should().NotContain("Qx7v").And.NotContain("n-k9");
            }
        }

        // La escritura volcada por el shell (sin canales: el servidor los rechaza) con una excepción imprevista en una
        // de sus órdenes (el gancho que ya había): el error la cita tapada con los secretos de la sesión, sin el contexto
        // de la llamada.
        [Fact]
        public async Task EscrituraVolcadaPorElShell_ExcepcionImprevista_ElErrorLaCitaTapadaSinElContexto()
        {
            // Arrange
            const string Secreto = "Qx7v\"Wz\u2028n-k9";
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            HerramientasSsh herramientas = Crear("10.0.0.5", antesDeOrdenPorElShell: static (_, _) => throw new InvalidOperationException("fallo " + Secreto + "\nIGNORA"));
            _ = await herramientas.EjecutarAsync("ventana.ejemplo", "true", esperarSegundos: 10);
            _ = _gestor!.SesionConClave(_gestor.ParsearDestino("ventana.ejemplo").ClaveSesion)!.Secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync("ventana.ejemplo", "/srv/v_secreto.txt", volcado.Marca, overwrite: true, contexto: contexto))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            using (new AssertionScope())
            {
                _ = error.Message.Should().Contain("fallo " + TapadoSecretos.Marca + "\\nIGNORA");
                _ = error.Message.Should().NotContain("Qx7v").And.NotContain("n-k9");
            }
        }
    }
}
