using System.Linq;
using System.Net;
using System.Security.Cryptography;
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
    public sealed partial class ColocacionInterrumpidaTests
    {
        // La instantánea del directorio de una escritura volcada con ruta relativa sale de la sesión de la llamada, la de la
        // transferencia: aunque la configuración de ssh lleve un momento el destino a otra sesión justo antes de tomarla (y
        // vuelva a la de antes antes de colocar), la colocación va a la sesión de la subida y no se crea otra.
        [Fact]
        public async Task EscrituraVolcadaRelativa_OtraSesionAlTomarLaInstantanea_LaTomaDeLaSesionDeLaLlamada()
        {
            string config = Path.Combine(_directorio, "config");
            string original = File.ReadAllText(config);
            string llave = Path.Combine(_directorio, "id_dos");
            File.WriteAllText(llave, "llave");
            _isFlujoSoportado = true;
            HerramientasSsh herramientas = Crear(isConConfiguracion: true, antesDeInstantanea: () =>
            {
                File.WriteAllText(config, $"Host prod\n  HostName 10.0.0.5\nHost web\n  HostName 10.0.0.7\n  IdentityFile {llave}\nHost *\n  User ana\n");
                return Task.CompletedTask;
            }, antesDeColocar: () =>
            {
                File.WriteAllText(config, original);
                return Task.CompletedTask;
            });
            string sha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(new string('x', 2000))));
            _guionExtra = comando =>
            {
                const string Aguja = "printf 'D %s %s\\n' '";
                int pos = comando.IndexOf(Aguja, StringComparison.Ordinal);
                return pos < 0 ? null : new RespuestaFalsa($"D {comando.Substring(pos + Aguja.Length, 32)} /tmp/ns-ana/subidas\nH sha256sum\nS 2000\nW {sha}\n", 0, IsSinMarcaLectura: true);
            };

            using ContenidoVolcado volcado = Volcar(2000, out RequestContext<CallToolRequestParams> contexto);
            Exception? error = await Record.ExceptionAsync(() => herramientas.EscribirArchivoAsync("web", "rel.txt", volcado.Marca, overwrite: true, contexto: contexto));

            // La instantánea es de la sesión de la llamada (no se crea la del destino nuevo para tomarla); la comprobación del
            // directorio que va justo después, en esa misma sesión, ve que ya no es la del destino y la llamada no sigue.
            _ = error.Should().BeOfType<NativeSshException>().Which.InnerException.Should().BeOfType<OtraSesionException>();
            _ = _gestor!.ListarSesiones().Should().ContainSingle("no se crea otra sesión para la instantánea");
            _ = _fabrica.Conexiones.Should().Be(0, "no se conecta ninguna: la llamada no sigue");
        }

        // ssh_disconnect con una escritura volcada entre dos trozos por canales (antes de colocar): el corte llega como
        // cancelación (el token lleva el del cierre de la sesión) y el error da esa causa, no un «no terminó (estado: Error)»
        // sin ella.
        [Fact]
        public async Task EscrituraVolcadaPorCanales_DisconnectEntreTrozos_DiceQueSeCerroLaSesion()
        {
            _dns["ventana.ejemplo"] = IPAddress.Parse("10.0.0.9");
            _isFlujoSoportado = true;
            HerramientasSsh herramientas = Crear(tamanoTrozo: 1024, pausaEntreTrozos: TimeSpan.FromHours(1));
            _guionExtra = comando =>
            {
                const string Aguja = "printf 'D %s %s\\n' '";
                int pos = comando.IndexOf(Aguja, StringComparison.Ordinal);
                return pos < 0 ? null : new RespuestaFalsa($"D {comando.Substring(pos + Aguja.Length, 32)} /tmp/ns-ana/subidas\nH sha256sum\n", 0, IsSinMarcaLectura: true);
            };

            using ContenidoVolcado volcado = Volcar(4000, out RequestContext<CallToolRequestParams> contexto);
            Task<ResultadoEscritura> escritura = herramientas.EscribirArchivoAsync("ventana.ejemplo", "/tmp/trozos.txt", volcado.Marca, overwrite: true, contexto: contexto);
            await EsperasPrueba.EsperarHastaAsync(() => herramientas.Estado().Transferencias?.Any(t => t is { Fase: "subiendo", Via: not null }) == true, Limite);
            _ = await herramientas.DesconectarAsync("ventana.ejemplo");

            NativeSshException ex = (await FluentActions.Awaiting(() => escritura.WaitAsync(Limite)).Should().ThrowAsync<NativeSshException>()).Which;
            _ = ex.Message.Should().Contain("se cerró (ssh_disconnect) durante la operación").And.NotContain("no terminó (estado:");
        }
    }
}
