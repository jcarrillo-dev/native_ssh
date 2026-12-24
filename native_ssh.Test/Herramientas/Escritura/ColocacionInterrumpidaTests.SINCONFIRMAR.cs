using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Herramientas.Escritura
{
    // Un script de escritura que acaba con 0 sin haber anunciado que el contenido quedó puesto: bash abandonó la orden que lo colocaba y
    // siguió con las demás, o el script no llegó a correr. No es un éxito: el error dice lo que se sabe del archivo y pide comprobarlo
    // antes de repetir. Antes la respuesta era la de una escritura hecha, con el archivo sin tocar.
    public sealed partial class ColocacionInterrumpidaTests
    {
        private const string RutaSinConfirmar = "/srv/sinconfirmar.conf";

        private static string FinalLimpio(string fase)
        {
            string final = $"limpio {fase} - - - -";
            return string.Create(CultureInfo.InvariantCulture, $"{final} {final.Length}");
        }

        // Los anuncios que llegan (separados por '|') y lo que se sabe con ellos.
        private static readonly Dictionary<string, (string Anuncios, string Sabido)> SinConfirmar = new(StringComparer.Ordinal)
        {
            ["nada"] = (string.Empty, $"No consta ninguna modificación de '{RutaSinConfirmar}'."),
            ["final"] = (FinalLimpio("ninguna"), $"No se llegó a modificar '{RutaSinConfirmar}'."),
            ["restaurado"] = (FinalLimpio("restaurado"), $"Se restauró el contenido original de '{RutaSinConfirmar}'."),
            ["anexando"] = ("fase anexando", $"Al final de '{RutaSinConfirmar}' puede haberse anexado solo una parte del contenido."),
        };

        // Lo que acaba respondiendo cada herramienta si el script de su escritura sale con 0 y escribe 'anuncios'; IsError: con un error.
        private Task<(bool IsError, string Texto)> EscribirConCeroAsync(string herramienta, string anuncios) => EscribirConAsync(herramienta, anuncios, codigo: 0);

        private async Task<(bool IsError, string Texto)> EscribirConAsync(string herramienta, string anuncios, int codigo)
        {
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _isFlujoSoportado = true;
            HerramientasSsh h = Crear(tamanoTrozo: 1024);
            byte[] datos = herramienta == "subir" ? EnBandeja("sinconfirmar.txt", "contenido nuevo\n") : Encoding.UTF8.GetBytes(new string('x', 2000));
            _guionExtra = comando => PrepararYComprobar(comando, datos) is { } preparada ? preparada
                : comando.Contains("cat -- \"$ruta\" | base64", StringComparison.Ordinal) || !ConexionFalsa.IsPrimerArgumento(comando, RutaSinConfirmar) ? null
                : new RespuestaFalsa(string.Concat(anuncios.Split('|', StringSplitOptions.RemoveEmptyEntries).Select(a => $"__NS_W_{ExtraerIdMarcasEscritura(comando)}__ {a}\n")), codigo);
            if (herramienta == "subir")
            {
                ResultadoComando subida = await h.SubirArchivoAsync("ventana.ejemplo", "sinconfirmar.txt", RutaSinConfirmar, overwrite: true, esperarSegundos: 0).ComoComando();
                Peticion peticion = _gestor!.BuscarPeticion(subida.Id);
                await peticion.Finalizacion.WaitAsync(Limite);
                return (peticion.Estado != EstadoPeticionEnum.Completado, (await h.LeerSalidaAsync(subida.Id, desdeByte: 0).ComoComando()).Salida);
            }

            bool isAnexar = herramienta.StartsWith("anexar", StringComparison.Ordinal);
            RequestContext<CallToolRequestParams>? contexto = null;
            using ContenidoVolcado? volcado = herramienta.EndsWith("grande", StringComparison.Ordinal) ? Volcar(datos.Length, out contexto) : null;
            Task<ResultadoEscritura> escritura = herramienta == "reemplazar"
                ? h.ReemplazarContenidoArchivoAsync("ventana.ejemplo", RutaSinConfirmar, "hola", "adios")
                : h.EscribirArchivoAsync("ventana.ejemplo", RutaSinConfirmar, volcado?.Marca ?? "nuevo\n", overwrite: !isAnexar, append: isAnexar, contexto: contexto);
            string? hecho = null;
            Exception? error = await Record.ExceptionAsync(async () => hecho = (await escritura.WaitAsync(Limite)).Mensaje);
            return (error is NativeSshException, error?.Message ?? hecho!);
        }

        [Theory]
        [InlineData("escribir", "nada")]
        [InlineData("escribir", "final")]
        [InlineData("escribir", "restaurado")]
        [InlineData("escribir grande", "nada")]
        [InlineData("escribir grande", "final")]
        [InlineData("anexar", "nada")]
        [InlineData("anexar", "anexando")]
        [InlineData("anexar grande", "nada")]
        [InlineData("reemplazar", "nada")]
        [InlineData("reemplazar", "final")]
        [InlineData("reemplazar", "restaurado")]
        [InlineData("subir", "nada")]
        [InlineData("subir", "final")]
        [InlineData("subir", "restaurado")]
        public async Task EscrituraQueAcabaConCeroSinConfirmar_EsUnErrorQuePideComprobarla(string herramienta, string caso)
        {
            // Act
            (bool isError, string texto) = await EscribirConCeroAsync(herramienta, SinConfirmar[caso].Anuncios);

            // Assert
            _ = isError.Should().BeTrue("nada confirma que el contenido quedara puesto: {0}", texto);
            _ = texto.Should().MatchRegex($@"La escritura en '{RutaSinConfirmar}' terminó con el código 0 sin que el script confirmara que el contenido quedó puesto \(petición [0-9a-f]{{32}}\)\. ")
                .And.Contain($"{SinConfirmar[caso].Sabido} Compruébalo con ssh_stat o ssh_read_file antes de repetirla.");
        }

        // Lo subido: el script solo lo borra con el archivo puesto. Con su anuncio final se sabe que no lo está, y sigue ahí; sin él,
        // no se sabe, y va con su condición.
        [Theory]
        [InlineData("final", " Lo subido se conserva en el servidor (")]
        [InlineData("nada", " Si el archivo no llegó a colocarse, lo subido se conserva en el servidor (")]
        public async Task SubidaQueAcabaConCeroSinConfirmar_DiceQueLoSubidoSigueSoloSiSeSabe(string caso, string esperado)
        {
            // Act
            (_, string texto) = await EscribirConCeroAsync("subir", SinConfirmar[caso].Anuncios);

            // Assert
            _ = texto.Should().Contain($"antes de repetirla.{esperado}");
        }

        // Una señal ajena con el archivo ya puesto: el error lo dice, y no ofrece reanudar con lo subido (el script lo borraba en ese momento).
        [Fact]
        public async Task SubidaQueAcabaPorUnaSenalConElArchivoPuesto_LoDiceYNoOfreceReanudar()
        {
            // Act
            (bool isError, string texto) = await EscribirConAsync("subir", FinalLimpio("colocado"), codigo: 143);

            // Assert
            _ = isError.Should().BeTrue();
            _ = texto.Should().Contain("La subida se cortó durante la colocación.").And.Contain($"'{RutaSinConfirmar}' ya tiene el contenido nuevo completo (renombrado atómico).")
                .And.NotContainEquivalentOf("lo subido se conserva").And.NotContain("para reanudar").And.NotEndWith(" ");
        }

        // Lo mismo en las demás escrituras. Con «Error al escribir el archivo modificado (código 143)» y nada más, lo natural era repetir la
        // llamada, y un reemplazo que inserta una línea (el texto nuevo contiene el buscado) la insertaba dos veces.
        [Theory]
        [InlineData("escribir", "colocado", "'/srv/sinconfirmar.conf' ya tiene el contenido nuevo completo (renombrado atómico).")]
        [InlineData("escribir", "creado", "'/srv/sinconfirmar.conf' ya se creó con el contenido nuevo completo.")]
        [InlineData("escribir grande", "colocado", "'/srv/sinconfirmar.conf' ya tiene el contenido nuevo completo (renombrado atómico).")]
        [InlineData("reemplazar", "colocado", "'/srv/sinconfirmar.conf' ya tiene el contenido nuevo completo (renombrado atómico).")]
        [InlineData("reemplazar", "escrito", "'/srv/sinconfirmar.conf' ya tiene el contenido nuevo completo (escrito en el sitio).")]
        [InlineData("reemplazar", "colocando", "'/srv/sinconfirmar.conf' tiene su contenido anterior (o no existe, si era nuevo) o el nuevo completo, nunca una mezcla.")]
        [InlineData("anexar", "anexado", "El contenido ya se anexó completo al final de '/srv/sinconfirmar.conf'.")]
        [InlineData("anexar grande", "anexado", "El contenido ya se anexó completo al final de '/srv/sinconfirmar.conf'.")]
        public async Task EscrituraQueAcabaPorUnaSenalConElArchivoPuesto_LoDice(string herramienta, string fase, string esperado)
        {
            // Act: el script de anexar no tiene anuncio final.
            (bool isError, string texto) = await EscribirConAsync(herramienta, fase == "anexado" ? "fase anexado" : FinalLimpio(fase), codigo: 143);

            // Assert
            _ = isError.Should().BeTrue();
            _ = texto.Should().Contain($"La escritura en '{RutaSinConfirmar}' terminó con el código 143 (la señal 15)").And.Contain(esperado);
        }

        // Si acabó sin que se sepa si el contenido quedó puesto, entero o en parte, pide comprobarlo antes de repetirla: un anexado repetido
        // queda dos veces. El script de anexar no tiene anuncio final.
        [Theory]
        [InlineData("reemplazar", "colocando", "'/srv/sinconfirmar.conf' tiene su contenido anterior (o no existe, si era nuevo) o el nuevo completo, nunca una mezcla.")]
        [InlineData("subir", "colocando", "'/srv/sinconfirmar.conf' tiene su contenido anterior (o no existe, si era nuevo) o el nuevo completo, nunca una mezcla.")]
        [InlineData("escribir", "creando", "'/srv/sinconfirmar.conf', que no existía, puede haber quedado creado con solo una parte del contenido nuevo.")]
        [InlineData("anexar", "anexando", "Al final de '/srv/sinconfirmar.conf' puede haberse anexado solo una parte del contenido.")]
        [InlineData("anexar grande", "anexando", "Al final de '/srv/sinconfirmar.conf' puede haberse anexado solo una parte del contenido.")]
        public async Task EscrituraQueAcabaPorUnaSenalSinSaberComoQuedo_PideComprobarloAntesDeRepetirla(string herramienta, string fase, string esperado)
        {
            // Act
            (bool isError, string texto) = await EscribirConAsync(herramienta, fase == "anexando" ? "fase anexando" : FinalLimpio(fase), codigo: 143);

            // Assert
            _ = isError.Should().BeTrue();
            _ = texto.Should().Contain($"{esperado} Compruébalo con ssh_stat o ssh_read_file antes de repetirla.");
        }

        // Con la fase que lo confirma, el 0 sigue siendo un éxito, también si no llegó el final (el script de anexar no lo tiene).
        [Theory]
        [InlineData("escribir", "fase colocado", "Archivo escrito correctamente")]
        [InlineData("escribir", "fase escrito", "Archivo escrito correctamente")]
        [InlineData("escribir", "fase creado", "Archivo escrito correctamente")]
        [InlineData("escribir grande", "fase colocado", "Archivo escrito correctamente")]
        [InlineData("anexar", "fase anexado", "Contenido anexado correctamente")]
        [InlineData("anexar grande", "fase anexado", "Contenido anexado correctamente")]
        [InlineData("reemplazar", "fase colocado", "Archivo modificado quirúrgicamente con éxito")]
        [InlineData("subir", "fase colocado", "Subido ")]
        public async Task EscrituraQueAcabaConCeroYConfirmada_EsUnExito(string herramienta, string anuncio, string esperado)
        {
            // Act
            (bool isError, string texto) = await EscribirConCeroAsync(herramienta, anuncio);

            // Assert
            _ = isError.Should().BeFalse(texto);
            _ = texto.Should().Contain(esperado);
        }
    }
}
