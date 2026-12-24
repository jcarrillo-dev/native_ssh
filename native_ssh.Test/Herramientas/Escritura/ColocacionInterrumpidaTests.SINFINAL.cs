using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas.Escritura
{
    // La colocación de una subida se corta y su anuncio final no llega (se lo llevó el Ctrl+C, cayó la conexión o se cerró el
    // shell): no se sabe si el archivo se colocó, y al colocarlo el script borra lo subido. El error pone esa condición delante de
    // lo que dice de lo subido, detrás de pedir que se compruebe el archivo. Antes lo daba por conservado para reanudar, con la ruta
    // de un temporal que ya no estaba si el archivo se había colocado.
    public sealed partial class ColocacionInterrumpidaTests
    {
        private const string RutaSinFinal = "/srv/sin_final.conf";
        private const string RuidoDeOtroProceso = "app: petición atendida\n";
        private const string LimpiezaDelTemporal = "solo lo borra la limpieza de la primera subida de una sesión posterior, si lleva más de 24 h sin tocarse (en un destino de solo lectura no hay subidas: sigue ahí)";
        private const string ConEsaRutaAbsoluta = "(con esa ruta absoluta: una relativa, tras ssh_disconnect o ssh_set_cwd, podría ser otro archivo)";

        [GeneratedRegex(@"/tmp/ns-ana/subidas/[0-9a-f]{32}\.parcial", RegexOptions.CultureInvariant)]
        private static partial Regex RutaDeLoSubido();

        // Lo que acaba diciendo una subida a RutaSinFinal cuya colocación responde 'colocacion' (con el id de sus anuncios) y corta
        // 'cortar' con esa salida ya leída; null, su plazo de 1 s. isShellOcupado: el shell está con otra orden y la colocación
        // espera en la cola. borrado: lo que responde el rm de lo subido (null: lo borra).
        private async Task<string> CortarColocacionAsync(HerramientasSsh herramientas, string destino, Func<string, RespuestaFalsa> colocacion, Func<Task>? cortar, bool isShellOcupado = false, RespuestaFalsa? borrado = null)
        {
            byte[] datos = EnBandeja("origen_sin_final.txt", "contenido-nuevo\n");
            TaskCompletionSource<int> colocacionEnCurso = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _guionExtra = comando =>
            {
                if (PrepararYComprobar(comando, datos) is { } preparada)
                    return preparada;
                if (comando == "lento")
                    return new RespuestaFalsa(string.Empty, 0, ComportamientoFalsoEnum.Colgado);
                if (IsBorradoDelTemporal(comando))
                    return borrado;
                if (!ConexionFalsa.IsPrimerArgumento(comando, RutaSinFinal))
                    return null;

                RespuestaFalsa respuesta = colocacion(ExtraerIdMarcasEscritura(comando));
                _ = colocacionEnCurso.TrySetResult(Encoding.UTF8.GetByteCount(respuesta.Salida));
                return respuesta;
            };
            // El shell, abierto antes: el plazo de 1 s es para la colocación, no para abrir en frío la sesión y el shell.
            _ = await herramientas.EjecutarAsync(destino, "true", esperarSegundos: 10).ComoComando();
            if (isShellOcupado)
                _ = await herramientas.EjecutarAsync(destino, "lento", esperarSegundos: 0).ComoComando();

            ResultadoComando subida = await herramientas.SubirArchivoAsync(destino, "origen_sin_final.txt", RutaSinFinal, overwrite: true, timeoutSegundos: cortar is null ? 1 : 60, esperarSegundos: 0).ComoComando();
            if (cortar is not null)
            {
                await EsperarAnunciosAsync(RutaSinFinal, await colocacionEnCurso.Task.WaitAsync(Limite));
                await cortar();
            }

            await _gestor!.BuscarPeticion(subida.Id).Finalizacion.WaitAsync(Limite);
            return (await herramientas.LeerSalidaAsync(subida.Id, desdeByte: 0).ComoComando()).Salida.TrimEnd();
        }

        [Theory]
        [InlineData("plazo", "")]
        [InlineData("plazo", "fase colocando")]
        [InlineData("plazo", "fase escribiendo")]
        [InlineData("caida", "")]
        [InlineData("caida", "fase colocando")]
        [InlineData("disconnect", "")]
        [InlineData("disconnect", "fase colocando")]
        [InlineData("reset", "")]
        public async Task Subida_CortadaSinElAnuncioFinal_LoSubidoSigueSoloSiElArchivoNoLlegoAColocarse(string corte, string anunciado)
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _isFlujoSoportado = true;
            HerramientasSsh herramientas = Crear();
            Func<Task>? cortar = corte switch
            {
                "caida" => () => Task.Run(_fabrica.Ultima!.Caer),
                "disconnect" => () => herramientas.DesconectarAsync("ventana.ejemplo"),
                "reset" => () => Task.Run(() => herramientas.ReiniciarShell("ventana.ejemplo")),
                _ => null
            };

            // Act
            string texto = await CortarColocacionAsync(herramientas, "ventana.ejemplo", id => new RespuestaFalsa(RuidoDeOtroProceso + (anunciado.Length == 0 ? string.Empty : $"__NS_W_{id}__ candado tomado\n__NS_W_{id}__ {anunciado}\n"), 130, ComportamientoFalsoEnum.Colgado), cortar);

            // Assert
            string lista = corte == "disconnect" ? "ssh_status no lo lista: la sesión con ana@ventana.ejemplo:22 en la que se subió ya se cerró" : "ssh_status lo lista";
            _ = texto.Should().EndWith($"Si el archivo no llegó a colocarse, lo subido se conserva en el servidor ({RutaDeLoSubido().Match(texto).Value}, solo de tu usuario; {lista}): repite la llamada con la ruta '{RutaSinFinal}' para reanudar {ConEsaRutaAbsoluta}. Si no la repites, {LimpiezaDelTemporal}.")
                .And.MatchRegex(@"(?s)compruébalo con ssh_stat o ssh_read_file\..*Si el archivo no llegó a colocarse", "primero se pide comprobar el archivo")
                .And.NotContain("Lo subido");
        }

        // Con el destino ya en otra sesión, o sin poder saber si lo está (la configuración de ssh ya no se puede leer): la misma
        // condición delante.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Subida_CortadaSinElAnuncioFinalYSinLaMismaSesion_LoSubidoSigueSoloSiElArchivoNoLlegoAColocarse(bool isOtraSesion)
        {
            // Arrange
            _isFlujoSoportado = true;
            HerramientasSsh herramientas = Crear(isConConfiguracion: true);
            string configuracion = isOtraSesion ? "Host web\n  HostName 10.0.0.8\nHost *\n  User ana\n" : "Host web\n  OpcionQueNoExiste 1\n";

            // Act: la configuración cambia con la colocación ya enviada a la sesión de la subida.
            string texto = await CortarColocacionAsync(herramientas, "web", _ =>
            {
                File.WriteAllText(Path.Combine(_directorio, "config"), configuracion);
                return new RespuestaFalsa(RuidoDeOtroProceso, 130, ComportamientoFalsoEnum.Colgado);
            }, cortar: null);

            // Assert
            string temporal = RutaDeLoSubido().Match(texto).Value;
            _ = texto.Should().EndWith(isOtraSesion
                    ? $"Si el archivo no llegó a colocarse, lo subido queda en un temporal de la sesión con {_gestor!.ListarSesiones().Single().Destino.Clave} ({temporal}, solo de tu usuario; ssh_status lo lista), y el destino lleva ahora a otra sesión (otro usuario, servidor, puerto o claves): repetir la llamada no lo reanuda, empieza de cero en la sesión nueva. S{LimpiezaDelTemporal[1..]}."
                    : $"Si el archivo no llegó a colocarse, lo subido se conserva en el servidor ({temporal}, solo de tu usuario; ssh_status lo lista): repetir la llamada con la ruta '{RutaSinFinal}' lo reanuda si el destino sigue llevando a la misma sesión (mismo usuario, servidor, puerto y claves); si no, empieza de cero. Si no la repites, {LimpiezaDelTemporal}.")
                .And.NotContain("Lo subido");
        }

        // Cuando se sabe que no se colocó, porque lo dice el anuncio final o porque la orden no llegó a enviarse o a ejecutarse, lo
        // subido sigue ahí: sin condición.
        [Theory]
        [InlineData("final")]
        [InlineData("final_colocando")]
        [InlineData("en_cola")]
        [InlineData("puerta")]
        public async Task Subida_CortadaSinHaberColocadoNada_LoSubidoSeConservaSinCondicion(string caso)
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _isFlujoSoportado = true;
            HerramientasSsh herramientas = Crear();
            string final = $"limpio {(caso == "final" ? "ninguna" : "colocando")} - - - -";

            // Act
            string texto = await CortarColocacionAsync(herramientas, "ventana.ejemplo",
                id => caso == "puerta" ? new RespuestaFalsa(string.Empty, 0, CodigoInicio: MarcadorFin.CodigoEvalNoFiable)
                    : new RespuestaFalsa(RuidoDeOtroProceso, 130, ComportamientoFalsoEnum.Colgado, TrasCtrlC: $"__NS_W_{id}__ {final} {final.Length}\n"),
                caso == "puerta" ? static () => Task.CompletedTask : null, isShellOcupado: caso == "en_cola");

            // Assert
            _ = texto.Should().EndWith($"Lo subido se conserva en el servidor ({RutaDeLoSubido().Match(texto).Value}, solo de tu usuario; ssh_status lo lista): repite la llamada con la ruta '{RutaSinFinal}' para reanudar {ConEsaRutaAbsoluta}. Si no, {LimpiezaDelTemporal}.")
                .And.Contain(caso switch
                {
                    "final" => $"No se llegó a modificar '{RutaSinFinal}'.",
                    "en_cola" => $"No se llegó a ejecutar: '{RutaSinFinal}' no se ha modificado.",
                    "puerta" => $"La colocación de '{RutaSinFinal}' no se hizo y '{RutaSinFinal}' no se ha modificado.",
                    _ => RutaSinFinal
                }, "precondición: es ese caso");
        }

        // Una colocación que falla con su código no se cortó: llegó toda su salida, y si hubiera colocado el archivo lo habría
        // anunciado. Lo subido sigue ahí, sin condición, aunque el script saliera antes de lo que anuncia el final (1: la ruta es
        // un directorio) o ni empezara (79: al lanzador no le llegó el script entero).
        [Theory]
        [InlineData(1)]
        [InlineData(ConstructorComando.CodigoEnvioHerramientaIncompleto)]
        public async Task Subida_ConLaColocacionFallidaConSuCodigo_LoSubidoSeConservaSinCondicion(int codigo)
        {
            // Arrange
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _isFlujoSoportado = true;

            // Act
            string texto = await CortarColocacionAsync(Crear(), "ventana.ejemplo", _ => new RespuestaFalsa("Error: la ruta es un directorio\n", codigo), static () => Task.CompletedTask);

            // Assert
            _ = texto.Should().EndWith($"Lo subido se conserva en el servidor ({RutaDeLoSubido().Match(texto).Value}, solo de tu usuario; ssh_status lo lista): repite la llamada con la ruta '{RutaSinFinal}' para reanudar {ConEsaRutaAbsoluta}. Si no, {LimpiezaDelTemporal}.")
                .And.NotContain("si el archivo no llegó").And.NotContain("Si el archivo no llegó")
                .And.Contain(codigo == 1 ? "La subida falló. Error: la ruta es un directorio." : HerramientasSsh.MensajeEnvioHerramientaIncompleto(RutaSinFinal, isAnexar: false), "precondición: es ese caso");
        }
    }
}
