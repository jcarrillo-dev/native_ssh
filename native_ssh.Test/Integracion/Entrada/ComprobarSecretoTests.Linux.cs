using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Versioning;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Entrada
{
    // Cómo comprueba el modelo un secreto que escribió (lo que dicen el tema de secretos de la skill y docs/seguridad.md): al
    // leerlo, la marca sale en su sitio solo si es el secreto exacto, entero y tal cual se envió; con una errata (un carácter de
    // menos) no coincide y sale en claro. Y sin leerlo, comparándolo en el servidor con la variable donde lo leyó 'read'
    // (cmp): «igual» o «distinto», sin el secreto. Y al final de la salida de un comando, el principio de un secreto también sale
    // como la marca (lo que dicen esos textos como excepción). Y lo que la marca no prueba al leerlo, y la orden para la línea
    // de un .env. Contra el sshd confinado, por el filtro de las respuestas.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync (xUnit 2 no llama a IAsyncDisposable en las clases de prueba).")]
    [Trait("Categoria", "SoloLinux")]
    public sealed class ComprobarSecretoTests : IAsyncLifetime
    {
        private const string Secreto = "Cmpr0bar-QZ-7731x";
        private const string Corto = "Qz9";

        private readonly SshdPropio _sshd = new(string.Empty);
        private GestorSesiones? _gestor;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            if (_gestor is not null)
                await _gestor.DisposeAsync();
            _sshd.Dispose();
        }

        [Fact]
        public async Task SecretoEscrito_AlLeerloSaleLaMarcaSoloSiEsExacto_YCmpLoComparaSinEnsenarlo()
        {
            // Arrange
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones();
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(_gestor, opciones);
            string destino = _sshd.Sshd.Destino.Clave;
            ResultadoComando lectura = await h.EjecutarAsync(destino, "read -rs PW; echo leida", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(_gestor, lectura.Id);
            _ = await FiltroPrueba.PorElFiltro(() => h.EnviarEntradaAsync(lectura.Id, Secreto, esperarSegundos: 10, secreto: true));
            _ = await h.EscribirArchivoAsync(destino, "exacto.txt", $"clave={Secreto}\n", overwrite: true);
            _ = await h.EscribirArchivoAsync(destino, "errata.txt", $"clave={Secreto[..^1]}\n", overwrite: true);

            // Act
            string exacto = await h.LeerArchivoAsync(destino, "exacto.txt");
            string errata = await h.LeerArchivoAsync(destino, "errata.txt");
            string cmpExacto = TextoDe(await FiltroPrueba.PorElFiltro(() => h.EjecutarAsync(destino, "printf 'clave=%s\\n' \"$PW\" | cmp -s - exacto.txt && echo igual || echo distinto", esperarSegundos: 10)));
            // Al final de la salida de un comando, el principio del secreto (aquí, todo menos su última letra) también sale como la
            // marca: ahí la marca no prueba que esté exacto.
            string alFinal = TextoDe(await FiltroPrueba.PorElFiltro(() => h.EjecutarAsync(destino, "printf 'clave=%s' \"${PW%?}\"", esperarSegundos: 10)));
            string cmpErrata = TextoDe(await FiltroPrueba.PorElFiltro(() => h.EjecutarAsync(destino, "printf 'clave=%s\\n' \"$PW\" | cmp -s - errata.txt && echo igual || echo distinto", esperarSegundos: 10)));

            // Assert
            using (new AssertionScope())
            {
                _ = exacto.Should().Contain($"clave={FiltroPrueba.Marca}\n").And.NotContain(Secreto);
                _ = errata.Should().Contain($"clave={Secreto[..^1]}\n").And.NotContain(FiltroPrueba.Marca);
                _ = cmpExacto.Should().Contain("igual").And.NotContain("distinto").And.NotContain(Secreto);
                _ = cmpErrata.Should().Contain("distinto").And.NotContain(Secreto);
                _ = alFinal.Should().Contain($"clave={FiltroPrueba.Marca}").And.NotContain(Secreto[..^1]);
            }
        }

        // Lo que la marca no prueba al leerlo (lo que dicen el tema de secretos y docs/seguridad.md): un carácter pegado delante o
        // detrás sale junto a la marca (un espacio, un '\r' que no se ve); tras ssh_cancel, el principio del secreto también
        // sale como la marca; y uno de menos de 4 bytes no se tapa al leerlo.
        [Fact]
        public async Task AlLeerlo_LaMarcaNoPruebaQueEsteTalCual()
        {
            // Arrange
            (HerramientasSsh h, string destino) = await PrepararAsync();
            _ = await h.EscribirArchivoAsync(destino, "espacio.txt", $"clave={Secreto} \n", overwrite: true);
            _ = await h.EscribirArchivoAsync(destino, "cr.txt", $"clave={Secreto}\r\n", overwrite: true);
            _ = await h.EscribirArchivoAsync(destino, "delante.txt", $"clave= {Secreto}\n", overwrite: true);
            ResultadoComando corta = await h.EjecutarAsync(destino, "read -rs CORTO; echo leida", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(_gestor!, corta.Id);
            _ = await FiltroPrueba.PorElFiltro(() => h.EnviarEntradaAsync(corta.Id, Corto, esperarSegundos: 10, secreto: true));
            _ = await h.EscribirArchivoAsync(destino, "corto.txt", $"corto={Corto}\n", overwrite: true);
            ResultadoComando cortado = await h.EjecutarAsync(destino, "printf 'clave=%s' \"${PW:0:6}\"; sleep 60", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor!, cortado.Id, "clave=");

            // Act
            string espacio = await h.LeerArchivoAsync(destino, "espacio.txt");
            string cr = await h.LeerArchivoAsync(destino, "cr.txt");
            string delante = await h.LeerArchivoAsync(destino, "delante.txt");
            string corto = await h.LeerArchivoAsync(destino, "corto.txt");
            string cancelado = TextoDe(await FiltroPrueba.PorElFiltro(() => h.CancelarAsync(cortado.Id)));

            // Assert
            using (new AssertionScope())
            {
                _ = espacio.Should().Contain($"clave={FiltroPrueba.Marca} \n").And.NotContain(Secreto);
                _ = cr.Should().Contain($"clave={FiltroPrueba.Marca}\r\n").And.NotContain(Secreto);
                _ = delante.Should().Contain($"clave= {FiltroPrueba.Marca}\n").And.NotContain(Secreto);
                _ = corto.Should().Contain($"corto={Corto}\n").And.NotContain(FiltroPrueba.Marca);
                _ = cancelado.Should().Contain($"clave={FiltroPrueba.Marca}").And.NotContain(Secreto[..6]);
            }
        }

        // La línea de un .env, sin leerla: grep -qxFf - con la línea exacta dice «está»; con un carácter de más, o con comillas o
        // un 'export' que la orden no lleva, «no». No saca nada (-q) y el detector no lo toma por un volcado del archivo.
        [Fact]
        public async Task LineaDeUnEnv_GrepQxFf_DiceSiEstaSinEnsenarla()
        {
            // Arrange
            (HerramientasSsh h, string destino) = await PrepararAsync();
            _ = await h.EscribirArchivoAsync(destino, "exacta.env", $"OTRA=1\nCLAVE={Secreto}\nFIN=2\n", overwrite: true);
            _ = await h.EscribirArchivoAsync(destino, "de_mas.env", $"OTRA=1\nCLAVE={Secreto}x\n", overwrite: true);
            _ = await h.EscribirArchivoAsync(destino, "comillas.env", $"OTRA=1\nCLAVE=\"{Secreto}\"\n", overwrite: true);
            _ = await h.EscribirArchivoAsync(destino, "export.env", $"export CLAVE={Secreto}\n", overwrite: true);
            const string Orden = "printf 'CLAVE=%s\\n' \"$PW\" | grep -qxFf - {0} && echo está || echo no";

            // Act
            CallToolResult[] respuestas = new CallToolResult[4];
            string[] archivos = ["exacta.env", "de_mas.env", "comillas.env", "export.env"];
            for (int i = 0; i < archivos.Length; i++)
            {
                string archivo = archivos[i];
                respuestas[i] = await FiltroPrueba.PorElFiltro(() => h.EjecutarAsync(destino, string.Format(System.Globalization.CultureInfo.InvariantCulture, Orden, archivo), esperarSegundos: 10));
            }

            // Assert
            using (new AssertionScope())
            {
                string[] textos = [.. respuestas.Select(TextoDe)];
                _ = textos[0].Should().Contain("está").And.NotContain("\nno");
                _ = textos[1].Should().Contain("\nno").And.NotContain("está");
                _ = textos[2].Should().Contain("\nno").And.NotContain("está");
                _ = textos[3].Should().Contain("\nno").And.NotContain("está");
                foreach (string texto in textos)
                    _ = texto.Should().NotContain(Secreto).And.NotContain("Has volcado");
            }
        }

        // Una sesión con el secreto leído en $PW (y enviado con secreto=true).
        private async Task<(HerramientasSsh H, string Destino)> PrepararAsync()
        {
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones();
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh h = new(_gestor, opciones);
            string destino = _sshd.Sshd.Destino.Clave;
            ResultadoComando lectura = await h.EjecutarAsync(destino, "read -rs PW; echo leida", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarComandoEnviadoAsync(_gestor, lectura.Id);
            _ = await FiltroPrueba.PorElFiltro(() => h.EnviarEntradaAsync(lectura.Id, Secreto, esperarSegundos: 10, secreto: true));
            return (h, destino);
        }

        private static string TextoDe(CallToolResult resultado) =>
            string.Join("\n", resultado.Content.OfType<TextContentBlock>().Select(b => b.Text));
    }
}
