using System.Buffers;
using System.Text;
using FluentAssertions;
using NativeSsh.Protocolo.Comando;

namespace NativeSsh.Test.Protocolo.Comando
{
    // El lanzador de las herramientas por el shell (ConstructorComando.LANZADOR) con un bash real: si otro proceso que lee del
    // terminal se come una de sus líneas '#<nonce>=', la longitud no cuadra y sale con 79 sin ejecutar el script, que no da por
    // buena una escritura truncada (el base64 sin esa línea decodifica bien: las líneas son de 3000 caracteres, múltiplo de 4).
    [Trait("Categoria", "SoloLinux")]
    public sealed class LectorDatosBashTests : IDisposable
    {
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(30);

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_lector_{Guid.NewGuid():N}")).FullName;

        public void Dispose() => Directory.Delete(_directorio, recursive: true);

        // El envío de una escritura que vuelca lo que lee a 'destino', con 'datos'; 'quitar' (si no es null): el número de la
        // línea de datos que otro lector se come.
        private static byte[] Envio(BashProtocoloPrueba bash, Guid id, string destino, byte[] datos, int? quitar)
        {
            ScriptHerramienta herramienta = ScriptHerramienta.Crear("base64 -d > \"$1\"", isSudo: false, $"'{destino}'", datos);
            ArrayBufferWriter<byte> escritor = new();
            ConstructorComando.EscribirComando(herramienta.Script, id, bash.Centinela, escritor, bash.Identidad, bash.Rutas, null, herramienta, new EntornoHerramienta(EntornoHerramienta.PathPorDefecto, "/"), isHerramienta: true);
            if (quitar is not { } numero)
                return escritor.WrittenSpan.ToArray();

            List<string> lineas = [.. Encoding.UTF8.GetString(escritor.WrittenSpan).Split('\n')];
            int indice = lineas.FindIndex(l => l.Length > 34 && l[33] == '=');
            lineas.RemoveAt(indice + numero);
            return Encoding.UTF8.GetBytes(string.Join('\n', lineas));
        }

        [Fact]
        public async Task LineaDeDatosComida_LaEscrituraFallaYNoSeDaPorBuena()
        {
            // Arrange
            using BashProtocoloPrueba bash = await BashProtocoloPrueba.AbrirAsync(_directorio, Limite);
            byte[] datos = Encoding.ASCII.GetBytes(new string('x', 7000));
            string entero = Path.Combine(_directorio, "entero");
            string truncado = Path.Combine(_directorio, "truncado");
            Guid primero = Guid.NewGuid();
            Guid segundo = Guid.NewGuid();

            // Act
            await bash.EscribirAsync(Envio(bash, primero, entero, datos, quitar: null));
            (_, int codigoEntero) = await bash.LeerHastaMarcadorAsync(primero, Limite);
            await bash.EscribirAsync(Envio(bash, segundo, truncado, datos, quitar: 1));
            (_, int codigoTruncado) = await bash.LeerHastaMarcadorAsync(segundo, Limite);

            // Assert
            _ = codigoEntero.Should().Be(0);
            _ = (await File.ReadAllBytesAsync(entero)).Should().Equal(datos);
            _ = codigoTruncado.Should().Be(ConstructorComando.CodigoEnvioHerramientaIncompleto, "el lanzador vio que faltaban datos");
            _ = File.Exists(truncado).Should().BeFalse("el script no llegó a ejecutarse");
        }

        // Una línea que no es del envío (sin su nonce: lo tecleado antes de tiempo, como una contraseña que llega antes de que
        // sudo la pida) entre las que lee el lanzador: sale con 79 sin ejecutar el script ni la línea, y la herramienta dice
        // que no hizo nada (antes de esta prueba, descartarla en silencio y seguir no lo veía ninguna).
        [Fact]
        public async Task LineaAjenaEntreLasDelLanzador_SaleCon79SinEjecutarNada()
        {
            // Arrange
            using BashProtocoloPrueba bash = await BashProtocoloPrueba.AbrirAsync(_directorio, Limite);
            string destino = Path.Combine(_directorio, "escrito");
            string ajena = Path.Combine(_directorio, "ajena");
            Guid id = Guid.NewGuid();
            List<string> lineas = [.. Encoding.UTF8.GetString(Envio(bash, id, destino, Encoding.ASCII.GetBytes("datos\n"), quitar: null)).Split('\n')];
            int script = lineas.FindIndex(l => l.Length > 34 && l[33] == '%');
            lineas.Insert(script + 1, $"command touch '{ajena}'");

            // Act
            await bash.EscribirAsync(Encoding.UTF8.GetBytes(string.Join('\n', lineas)));
            (_, int codigo) = await bash.LeerHastaMarcadorAsync(id, Limite);

            // Assert
            _ = codigo.Should().Be(ConstructorComando.CodigoEnvioHerramientaIncompleto, "el lanzador leyó una línea que no es suya");
            _ = File.Exists(destino).Should().BeFalse("el script no llegó a ejecutarse");
            _ = File.Exists(ajena).Should().BeFalse("la línea ajena no se ejecuta como orden");
        }
    }
}
