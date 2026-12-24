using System.Net;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Herramientas.Escritura
{
    // Un ssh_disconnect que llega cuando una orden por el shell de una subida o de una escritura volcada ya terminó y la herramienta aún
    // no ha leído su salida: el cierre la descarta. El error dice esa causa, no que la preparación no dio el directorio ni que la
    // salida pasó del máximo por petición; y de lo subido, que sigue en el servidor solo si el archivo no llegó a colocarse,
    // porque ni el código de la colocación dice si el script lo colocó. El cierre no espera a estas llamadas más que su tope.
    public sealed partial class ColocacionInterrumpidaTests
    {
        private const string RutaSinSalida = "/srv/sinsalida.conf";
        private const string DescartadaPorElCierre = "el cierre de la sesión (ssh_disconnect) descartó su salida antes de que se leyera";

        // ssh_disconnect cuando termina la orden número 'cual' de las que la llamada manda por el shell, antes de que lea su salida.
        private Func<Peticion, Task> CerrarAlTerminar(int cual)
        {
            int veces = 0;
            return _ => Interlocked.Increment(ref veces) == cual
                ? _gestor!.DesconectarConLimpiezaAsync(_gestor.ParsearDestino("ventana.ejemplo"))
                : Task.CompletedTask;
        }

        // El error de una escritura volcada por el shell (el servidor no admite otro canal) que el cierre pilla al terminar su orden 'cual'.
        private async Task<string> VolcarPorElShellAsync(int cual, Func<string, RespuestaFalsa?> guion)
        {
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _fabrica.ErrorFlujo = new CanalRechazadoException("MaxSessions");
            HerramientasSsh h = Crear(trasFinalizar: CerrarAlTerminar(cual));
            _guionExtra = guion;
            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);
            Exception? error = await Record.ExceptionAsync(() => h.EscribirArchivoAsync("ventana.ejemplo", RutaSinSalida, volcado.Marca, overwrite: true, contexto: contexto).WaitAsync(Limite));
            return error.Should().BeOfType<NativeSshException>().Which.Message;
        }

        // La preparación da el directorio de los temporales y cualquier orden, el porqué de su fallo: sin la salida, se dice.
        [Theory]
        [InlineData(1, 0, "La preparación")]
        [InlineData(1, 1, "La preparación")]
        [InlineData(2, 1, "La orden 1 de 1")]
        public async Task EscrituraVolcadaPorElShell_OrdenConSuSalidaYaDescartada_DiceEsaCausa(int cual, int codigo, string orden)
        {
            // Arrange y Act
            string error = await VolcarPorElShellAsync(cual, comando => codigo != 0 && comando.Contains(cual == 1 ? AgujaPrepararSubida : "base64 -d >>", StringComparison.Ordinal)
                ? new RespuestaFalsa("Error: no queda espacio\n", codigo)
                : null);

            // Assert
            _ = error.Should().StartWith($"Error al escribir en '{RutaSinSalida}': el servidor no admitió otro canal (por ejemplo, MaxSessions 1 o todos ocupados) y la subida del contenido por el shell también falló: {orden} de la subida por el shell terminó con el código {codigo}, pero {DescartadaPorElCierre}. No se ha modificado '{RutaSinSalida}'. No se pudo ");
        }

        // El 79 del lanzador (no le llegó entero el envío: no hizo nada) se basta sin la salida.
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public async Task EscrituraVolcadaPorElShell_EnvioIncompletoConSuSalidaYaDescartada_SigueDiciendoQueNoLlegoEntero(int cual)
        {
            string error = await VolcarPorElShellAsync(cual, comando => comando.Contains(cual == 1 ? AgujaPrepararSubida : "base64 -d >>", StringComparison.Ordinal)
                ? new RespuestaFalsa(string.Empty, ConstructorComando.CodigoEnvioHerramientaIncompleto)
                : null);

            _ = error.Should().Contain($"por el shell también falló: {HerramientasSsh.MensajeEnvioHerramientaIncompleto(string.Empty)}").And.NotContain(DescartadaPorElCierre);
        }

        // Una orden hecha (con 0) cuya salida no hace falta no falla por ella: la siguiente ya no se envía, y el error es ese.
        [Fact]
        public async Task EscrituraVolcadaPorElShell_OrdenHechaConSuSalidaYaDescartada_DiceQueLaSesionSeCerro()
        {
            string error = await VolcarPorElShellAsync(2, _ => null);

            _ = error.Should().StartWith($"La escritura en '{RutaSinSalida}' no se hizo y '{RutaSinSalida}' no se ha modificado: la sesión con ana@ventana.ejemplo:22 se cerró o cambió mientras se subía el contenido (ssh_disconnect");
        }

        // Tampoco el borrado del temporal: con 0 está hecho, y no se dice que siga en el servidor.
        [Fact]
        public async Task EscrituraVolcadaPorElShell_BorradoHechoConSuSalidaYaDescartada_NoDiceQueElTemporalSigue()
        {
            string error = await VolcarPorElShellAsync(4, comando => ConexionFalsa.IsPrimerArgumento(comando, RutaSinSalida) ? new RespuestaFalsa("Error: no queda espacio\n", 1) : null);

            _ = error.Should().Be("Error: no queda espacio");
        }

        // La colocación de una escritura volcada (también anexando) y la de una subida, terminada con 0 o con un error: sin su
        // salida no se sabe si el archivo quedó puesto. De la subida, además, no se dice que falló.
        [Theory]
        [InlineData("volcar", 0)]
        [InlineData("volcar", 1)]
        [InlineData("anexar", 0)]
        [InlineData("anexar", 1)]
        [InlineData("subir", 0)]
        [InlineData("subir", 1)]
        public async Task Colocacion_ConSuSalidaYaDescartada_NoAseguraComoQuedoElArchivoNiQueLoSubidoSiga(string herramienta, int codigo)
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _isFlujoSoportado = true;
            Peticion? colocacion = null;
            Func<Peticion, Task> cerrar = CerrarAlTerminar(1);
            HerramientasSsh h = Crear(tamanoTrozo: 1024, trasFinalizar: p =>
            {
                colocacion ??= p;
                return cerrar(p);
            });
            bool isSubida = herramienta == "subir";
            byte[] datos = isSubida ? EnBandeja("sinsalida.txt", "contenido nuevo\n") : Encoding.UTF8.GetBytes(new string('x', 2000));
            _guionExtra = comando => PrepararYComprobar(comando, datos) is { } preparada ? preparada
                : !ConexionFalsa.IsPrimerArgumento(comando, RutaSinSalida) ? null
                : new RespuestaFalsa($"__NS_W_{ExtraerIdMarcasEscritura(comando)}__ candado tomado\n", codigo);

            // Act
            string texto;
            if (isSubida)
            {
                ResultadoComando subida = await h.SubirArchivoAsync("ventana.ejemplo", "sinsalida.txt", RutaSinSalida, overwrite: true, esperarSegundos: 0).ComoComando();
                await _gestor!.BuscarPeticion(subida.Id).Finalizacion.WaitAsync(Limite);
                texto = (await h.LeerSalidaAsync(subida.Id, desdeByte: 0).ComoComando()).Salida;
            }
            else
            {
                using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);
                bool isAnexar = herramienta == "anexar";
                Exception? error = await Record.ExceptionAsync(() => h.EscribirArchivoAsync("ventana.ejemplo", RutaSinSalida, volcado.Marca, overwrite: !isAnexar, append: isAnexar, contexto: contexto).WaitAsync(Limite));
                texto = error.Should().BeOfType<NativeSshException>().Which.Message;
            }

            // Assert
            using AssertionScope condiciones = new();
            _ = texto.Should().StartWith($"{(isSubida ? "La subida se cortó durante la colocación. " : string.Empty)}La escritura en '{RutaSinSalida}' terminó con el código {codigo} (petición {colocacion?.IdTexto}). No se sabe si '{RutaSinSalida}' se modificó: no se pudo leer lo que anunció el script, porque {DescartadaPorElCierre}. Compruébalo con ssh_stat o ssh_read_file antes de repetirla. ");
            _ = texto.Should().Contain(herramienta switch
            {
                "subir" => " Si el archivo no llegó a colocarse, lo subido se conserva en el servidor (",
                "anexar" => " Si el contenido no llegó a anexarse entero, sigue en ese servidor (",
                _ => " Si el archivo no llegó a colocarse, sigue en ese servidor ("
            });
        }
    }
}
