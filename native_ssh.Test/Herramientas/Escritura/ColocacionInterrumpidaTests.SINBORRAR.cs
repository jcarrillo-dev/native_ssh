using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Herramientas.Escritura
{
    // Lo subido que no se borró tras una colocación cortada sin su anuncio final (un ssh_write_file volcado, o un ssh_upload_file
    // cancelado): no se sabe si el archivo se colocó, y al colocarlo el script borra lo subido. «Sigue en ese servidor» lleva esa
    // condición delante; antes lo afirmaba, con la ruta de un temporal que ya no estaba si el archivo se había colocado.
    public sealed partial class ColocacionInterrumpidaTests
    {
        private const string SigueSiNoSeColoco = "Si el archivo no llegó a colocarse, sigue";
        private const string SigueSiNoSeAnexo = "Si el contenido no llegó a anexarse entero, sigue";

        // Lo que se dice de lo subido que no se borró, según por qué; 'sigue': cómo empieza lo que dice que está ahí.
        private static string LoSubidoSinBorrar(string porQue, string temporal, string sigue) => porQue switch
        {
            "cerrada" => $"No se pudo borrar lo subido ({temporal}): la sesión con ana@ventana.ejemplo:22 en la que se subió ya se cerró y native_ssh no abre otra para borrarlo. {sigue} en ese servidor (solo de tu usuario), ssh_status no lo lista y {LimpiezaDelTemporal}.",
            "caida" => $"No se pudo borrar lo subido ({temporal}): la conexión de la sesión con ana@ventana.ejemplo:22 en la que se subió cayó y native_ssh no vuelve a conectar para borrarlo. {sigue} en ese servidor (solo de tu usuario), ssh_status lo lista y {LimpiezaDelTemporal}.",
            "solo_lectura" => $"No se ha borrado lo subido ({temporal}): la conexión de la sesión con ana@ventana.ejemplo:22 va a un destino de solo lectura y native_ssh no borra nada en él. {sigue} en el servidor en que se subió (solo de tu usuario), ssh_status lo lista y {LimpiezaDelTemporal}.",
            "conectada" => $"No se pudo borrar lo subido ({temporal}): {char.ToLowerInvariant(sigue[0])}{sigue[1..]} en el servidor (solo de tu usuario), ssh_status lo lista y {LimpiezaDelTemporal}.",
            _ => throw new ArgumentOutOfRangeException(nameof(porQue), porQue, null)
        };

        // Lo que acaba diciendo una escritura volcada en RutaSinFinal cuya colocación responde 'colocacion' (con el id de sus
        // anuncios) y corta 'cortar' con esa salida ya leída (null: nada). isPorCanales: lo subido va por canales exec; si no, por el
        // shell (el servidor no admite otro canal). isShellOcupado: la colocación espera en la cola, detrás de otra orden.
        private async Task<string> CortarEscrituraVolcadaAsync(HerramientasSsh herramientas, bool isPorCanales, Func<string, RespuestaFalsa> colocacion, Func<CancellationTokenSource, Task>? cortar, bool isAppend = false, bool isShellOcupado = false, RespuestaFalsa? borrado = null)
        {
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _isFlujoSoportado = isPorCanales;
            byte[] datos = Encoding.UTF8.GetBytes(new string('x', 2000));
            TaskCompletionSource<int> colocacionEnCurso = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _guionExtra = comando =>
            {
                if (isPorCanales && PrepararYComprobar(comando, datos) is { } preparada)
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
            if (isShellOcupado)
                _ = await herramientas.EjecutarAsync("ventana.ejemplo", "lento", esperarSegundos: 0).ComoComando();

            using CancellationTokenSource cancelacion = new();
            using ContenidoVolcado volcado = Volcar(datos.Length, out RequestContext<CallToolRequestParams> contexto);
            Task<ResultadoEscritura> escritura = herramientas.EscribirArchivoAsync("ventana.ejemplo", RutaSinFinal, volcado.Marca, overwrite: !isAppend, append: isAppend, contexto: contexto, cancellationToken: cancelacion.Token);
            if (isShellOcupado)
                await EsperasPrueba.EsperarHastaAsync(() => _gestor!.ListarPeticiones().Any(p => p.HerramientaEscritura == "ssh_write_file" && p.Estado == EstadoPeticionEnum.Encolado), Limite);
            else if (cortar is not null)
                await EsperarAnunciosAsync(RutaSinFinal, await colocacionEnCurso.Task.WaitAsync(Limite));
            if (cortar is not null)
                await cortar(cancelacion);

            return (await Record.ExceptionAsync(() => escritura.WaitAsync(Limite)))?.Message ?? "terminó bien";
        }

        // Desde aquí, el servidor no admite más canales: el borrado de lo subido por un canal aparte no llega a pedirse.
        private void RechazarCanales() => _fabrica.Ultima!.IsRechazandoAperturas = true;

        private Task CancelarSinCanalesAsync(CancellationTokenSource cancelacion)
        {
            RechazarCanales();
            return cancelacion.CancelAsync();
        }

        [Theory]
        [InlineData(true, "cerrada", false)]
        [InlineData(true, "cerrada", true)]
        [InlineData(true, "caida", false)]
        [InlineData(true, "solo_lectura", false)]
        [InlineData(true, "conectada", false)]
        [InlineData(false, "cerrada", false)]
        [InlineData(false, "caida", false)]
        [InlineData(false, "caida", true)]
        [InlineData(false, "solo_lectura", false)]
        [InlineData(false, "conectada", false)]
        public async Task EscrituraVolcada_CortadaSinElAnuncioFinalYLoSubidoSinBorrar_SigueSoloSiNoLlegoAColocarse(bool isPorCanales, string porQue, bool isAppend)
        {
            // Arrange
            HerramientasSsh herramientas = Crear(tamanoTrozo: 1024);
            Func<CancellationTokenSource, Task> cortar = porQue switch
            {
                "cerrada" => _ => herramientas.DesconectarAsync("ventana.ejemplo"),
                "caida" => _ => Task.Run(_fabrica.Ultima!.Caer),
                "conectada" when !isPorCanales => _ => Task.Run(() => herramientas.ReiniciarShell("ventana.ejemplo")),
                "conectada" => CancelarSinCanalesAsync,
                _ => static cancelacion => cancelacion.CancelAsync()
            };

            // Act
            string texto = await CortarEscrituraVolcadaAsync(herramientas, isPorCanales, id =>
            {
                if (porQue == "solo_lectura")
                    _ = _opciones!.SoloLecturaEnSesion.TryAnadir("10.0.0.9", out _, "10.0.0.9");
                return new RespuestaFalsa(RuidoDeOtroProceso, 130, ComportamientoFalsoEnum.Colgado);
            }, cortar, isAppend);

            // Assert
            _ = texto.Should().EndWith(LoSubidoSinBorrar(porQue, RutaDeLoSubido().Match(texto).Value, isAppend ? SigueSiNoSeAnexo : SigueSiNoSeColoco))
                .And.MatchRegex(@"(?s)compruébalo con ssh_stat o ssh_read_file\..*No se (pudo borrar|ha borrado) lo subido", "primero se pide comprobar el archivo");
        }

        // El borrado que sale con otro código que el 1 de su rm no llegó a hacerse o no se sabe: el 79 del lanzador (no le llegó el
        // envío entero) y el 124 de 'timeout'. No dice que lo subido esté ahí.
        [Theory]
        [InlineData(true, 124)]
        [InlineData(false, 79)]
        public async Task EscrituraVolcada_CortadaSinElAnuncioFinalYElBorradoConOtroCodigo_SigueSoloSiNoLlegoAColocarse(bool isPorCanales, int codigo)
        {
            // Act
            string texto = await CortarEscrituraVolcadaAsync(Crear(tamanoTrozo: 1024), isPorCanales, _ => new RespuestaFalsa(RuidoDeOtroProceso, 130, ComportamientoFalsoEnum.Colgado), static cancelacion => cancelacion.CancelAsync(), borrado: new RespuestaFalsa(string.Empty, codigo));

            // Assert
            _ = texto.Should().EndWith(LoSubidoSinBorrar("conectada", RutaDeLoSubido().Match(texto).Value, SigueSiNoSeColoco));
        }

        // Cuando se sabe que lo subido sigue ahí, se dice sin condición: el anuncio final dice que no se colocó nada, el script salió
        // con su código (llegó todo lo que anunció), la orden no llegó a enviarse o a ejecutarse, o el rm falló (el 1 de su script).
        [Theory]
        [InlineData(true, "final")]
        [InlineData(true, "codigo")]
        [InlineData(true, "en_cola")]
        [InlineData(true, "puerta")]
        [InlineData(true, "sin_shell")]
        [InlineData(true, "rm_codigo")]
        [InlineData(false, "rm_codigo")]
        public async Task EscrituraVolcada_CortadaSinHaberColocadoNadaYLoSubidoSinBorrar_SigueSinCondicion(bool isPorCanales, string caso)
        {
            // Arrange
            HerramientasSsh herramientas = Crear(tamanoTrozo: 1024, antesDeColocar: caso != "sin_shell" ? null : () =>
            {
                _fabrica.ErrorAlConectar = new SocketException((int)SocketError.ConnectionRefused);
                return Task.Run(_fabrica.Ultima!.Caer);
            });
            const string Final = "limpio ninguna - - - -";

            // Act
            string texto = await CortarEscrituraVolcadaAsync(herramientas, isPorCanales, id =>
            {
                if (caso is "codigo" or "puerta")
                    RechazarCanales();
                return caso switch
                {
                    "codigo" => new RespuestaFalsa("Error: la ruta es un directorio: /srv/sin_final.conf\n", 1),
                    "puerta" => new RespuestaFalsa(string.Empty, 0, CodigoInicio: MarcadorFin.CodigoEvalNoFiable),
                    _ => new RespuestaFalsa(RuidoDeOtroProceso, 130, ComportamientoFalsoEnum.Colgado, TrasCtrlC: caso == "final" ? $"__NS_W_{id}__ {Final} {Final.Length}\n" : null)
                };
            }, caso switch
            {
                "final" or "en_cola" => CancelarSinCanalesAsync,
                "rm_codigo" => static cancelacion => cancelacion.CancelAsync(),
                _ => null
            }, isShellOcupado: caso == "en_cola", borrado: caso == "rm_codigo" ? new RespuestaFalsa(string.Empty, 1) : null);

            // Assert
            _ = texto.Should().EndWith(LoSubidoSinBorrar(caso == "sin_shell" ? "caida" : "conectada", RutaDeLoSubido().Match(texto).Value, "Sigue"))
                .And.Contain(caso switch
                {
                    "final" => $"No se llegó a modificar '{RutaSinFinal}'.",
                    "codigo" => "Error: la ruta es un directorio",
                    "en_cola" => $"No se llegó a ejecutar: '{RutaSinFinal}' no se ha modificado.",
                    "puerta" or "sin_shell" => $"La escritura en '{RutaSinFinal}' no se hizo",
                    _ => "compruébalo con ssh_stat o ssh_read_file."
                }, "precondición: es ese caso");
        }

        // Una subida cancelada con ssh_cancel sí borra lo subido; aquí no puede. al_borrar: la sesión se cierra entre comprobar que
        // sigue abierta y mandar el borrado.
        [Theory]
        [InlineData("cerrada")]
        [InlineData("cerrada_al_borrar")]
        [InlineData("caida")]
        [InlineData("solo_lectura")]
        [InlineData("conectada")]
        public async Task Subida_CanceladaSinElAnuncioFinalYLoSubidoSinBorrar_SigueSoloSiElArchivoNoLlegoAColocarse(string porQue)
        {
            // Act
            string texto = await CancelarColocacionAsync(porQue, _ => new RespuestaFalsa(RuidoDeOtroProceso, 130, ComportamientoFalsoEnum.Colgado));

            // Assert
            string temporal = RutaDeLoSubido().Match(texto).Value;
            _ = texto.Should().StartWith("Subida cancelada (ssh_cancel).").And.EndWith(porQue == "conectada"
                    ? $"No se pudo borrar lo subido ({temporal}): si el archivo no llegó a colocarse, sigue en el servidor y {LimpiezaDelTemporal} (ssh_status lo lista)."
                    : LoSubidoSinBorrar(porQue == "cerrada_al_borrar" ? "cerrada" : porQue, temporal, SigueSiNoSeColoco))
                .And.MatchRegex(@"(?s)compruébalo con ssh_stat o ssh_read_file\..*No se (pudo borrar|ha borrado) lo subido", "primero se pide comprobar el archivo");
        }

        // El borrado con un código que no es el de su rm, también aquí.
        [Fact]
        public async Task Subida_CanceladaSinElAnuncioFinalYElBorradoConOtroCodigo_SigueSoloSiElArchivoNoLlegoAColocarse()
        {
            // Act
            string texto = await CancelarColocacionAsync("rm", _ => new RespuestaFalsa(RuidoDeOtroProceso, 130, ComportamientoFalsoEnum.Colgado), codigoBorrado: 124);

            // Assert
            _ = texto.Should().EndWith($"No se pudo borrar lo subido ({RutaDeLoSubido().Match(texto).Value}) (el borrado salió con el código 124): si el archivo no llegó a colocarse, sigue en el servidor y {LimpiezaDelTemporal} (ssh_status lo lista).");
        }

        // La misma subida cuando se sabe que lo subido sigue ahí: el anuncio final dice que no se colocó nada, o el rm falló.
        [Theory]
        [InlineData("final")]
        [InlineData("rm_codigo")]
        public async Task Subida_CanceladaSinHaberColocadoNadaYLoSubidoSinBorrar_SigueSinCondicion(string caso)
        {
            // Arrange
            const string Final = "limpio ninguna - - - -";

            // Act
            string texto = await CancelarColocacionAsync(caso == "final" ? "conectada" : "rm", id => new RespuestaFalsa(RuidoDeOtroProceso, 130, ComportamientoFalsoEnum.Colgado, TrasCtrlC: caso == "final" ? $"__NS_W_{id}__ {Final} {Final.Length}\n" : null), codigoBorrado: 1);

            // Assert
            _ = texto.Should().StartWith("Subida cancelada (ssh_cancel).")
                .And.EndWith($"No se pudo borrar lo subido ({RutaDeLoSubido().Match(texto).Value}){(caso == "final" ? string.Empty : " (el borrado salió con el código 1)")}: sigue en el servidor y {LimpiezaDelTemporal} (ssh_status lo lista).")
                .And.Contain(caso == "final" ? $"No se llegó a modificar '{RutaSinFinal}'." : "compruébalo con ssh_stat o ssh_read_file.", "precondición: es ese caso");
        }

        // Lo que acaba diciendo una subida a RutaSinFinal cuya colocación responde 'colocacion' y corta un ssh_cancel, sin poder
        // borrar lo subido por 'porQue' ("rm": el borrado sale con 'codigoBorrado').
        private async Task<string> CancelarColocacionAsync(string porQue, Func<string, RespuestaFalsa> colocacion, int codigoBorrado = 0)
        {
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _isFlujoSoportado = true;
            HerramientasSsh herramientas = Crear();
            Task? desconexion = null;
            Task CerrarSesionAsync(string _)
            {
                SesionShell sesion = _gestor!.ListarSesiones().Single();
                desconexion = Task.Run(() => herramientas.DesconectarAsync("ventana.ejemplo"));
                return EsperasPrueba.EsperarHastaAsync(() => sesion.IsCerrada, Limite);
            }

            // Por flujo (AsyncLocal): no salen de esta llamada.
            HerramientasSsh.AlResolverParcialRemotoPrueba.Value = porQue switch
            {
                "cerrada" => CerrarSesionAsync,
                "caida" => _ => Task.Run(_fabrica.Ultima!.Caer),
                "conectada" => _ => Task.Run(RechazarCanales),
                _ => null
            };
            HerramientasSsh.AntesDeBorrarParcialPrueba.Value = porQue == "cerrada_al_borrar" ? CerrarSesionAsync : null;

            string texto = await CortarColocacionAsync(herramientas, "ventana.ejemplo", id =>
            {
                if (porQue == "solo_lectura")
                    _ = _opciones!.SoloLecturaEnSesion.TryAnadir("10.0.0.9", out _, "10.0.0.9");
                return colocacion(id);
            }, () => herramientas.CancelarAsync(herramientas.Estado().Transferencias!.Single().Id), borrado: porQue == "rm" ? new RespuestaFalsa(string.Empty, codigoBorrado) : null);
            if (desconexion is not null)
                await desconexion.WaitAsync(Limite);
            return texto;
        }
    }
}
