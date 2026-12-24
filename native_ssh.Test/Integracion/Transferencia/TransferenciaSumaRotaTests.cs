using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Transferencia
{
    // El servidor tiene un sha256sum que no da el sha256 (no escribe nada, escribe '-' o un valor falso de 64 hexadecimales),
    // por sftp y por exec: ni la subida ni la bajada se colocan, nunca
    // se dan por buenas con solo el tamaño, y el error dice que el sha256 del servidor no es válido, no que el archivo cambia.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class TransferenciaSumaRotaTests
    {
        [Theory]
        [InlineData("vacio", false)]
        [InlineData("guion", false)]
        [InlineData("falsa", false)]
        [InlineData("vacio", true)]
        [InlineData("guion", true)]
        [InlineData("falsa", true)]
        public async Task ConUnSha256sumQueNoDaElSha256_NoSeColocaYElErrorLoDice(string variante, bool isSftp)
        {
            // Arrange
            string directorio = Path.Combine(Path.GetTempPath(), $"ns_sumarota_{Guid.NewGuid():N}");
            string granja = GranjaBinarios.Crear(Path.Combine(directorio, "granja"), "sha256sum", "busybox");
            string roto = Path.Combine(granja, "sha256sum");
            string cuerpo = variante switch
            {
                "vacio" => "cat >/dev/null\n",
                "guion" => "cat >/dev/null\necho '-'\n",
                _ => "cat >/dev/null\necho 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa  -'\n"
            };
            File.WriteAllText(roto, "#!/bin/sh\n" + cuerpo + "exit 0\n");
            ArchivoEjecutable.Reinstalar(roto, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            _ = Directory.CreateDirectory(Path.Combine(directorio, "remoto"));
            _ = Directory.CreateDirectory(Path.Combine(directorio, "parciales"));
            string extra = isSftp ? $"SetEnv PATH={granja}\nSubsystem sftp {SshdLocalSftp.RutaSftpServer()}" : $"SetEnv PATH={granja}";
            string estado = $".estado-sumarota-{Guid.NewGuid():N}";
            using SshdLocal sshd = SshdLocal.EnPuertoLibre(puerto => new SshdLocal(puerto, estado, $"/usr/bin/env PATH={granja} /usr/bin/bash --norc --noprofile", extra));
            OpcionesNativeSsh opciones = sshd.Opciones() with
            {
                RutaBandeja = Path.Combine(directorio, "bandeja"),
                PrefijoParciales = Path.Combine(directorio, "parciales", "ns"),
                TamanoTrozoTransferencia = 256 * 1024
            };
            string bajada;
            string subida;
            bool isBajadaColocada;
            bool isSubidaColocada;
            try
            {
                await using GestorSesiones gestor = new(sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
                HerramientasSsh h = new(gestor, opciones);
                BandejaLocal bandeja = BandejaLocal.Crear(opciones.RutaBandeja, Path.GetTempPath(), Environment.UserName);
                bandeja.Asegurar();
                byte[] datos = new byte[(3 * 256 * 1024) + 9];
                Random.Shared.NextBytes(datos);
                string remoto = Path.Combine(directorio, "remoto", "a.bin");
                await File.WriteAllBytesAsync(remoto, datos);
                File.WriteAllBytes(Path.Combine(bandeja.Envio, "s.bin"), datos);

                // Act
                bajada = await MensajeAsync(() => h.BajarArchivoAsync(sshd.Destino.Clave, remoto, "a.bin", esperarSegundos: 120));
                subida = await MensajeAsync(() => h.SubirArchivoAsync(sshd.Destino.Clave, "s.bin", Path.Combine(directorio, "remoto", "s.bin"), esperarSegundos: 120));
                isBajadaColocada = File.Exists(Path.Combine(bandeja.Recepcion, "a.bin"));
                isSubidaColocada = File.Exists(Path.Combine(directorio, "remoto", "s.bin"));
            }
            finally
            {
                sshd.Dispose();
                Directory.Delete(directorio, recursive: true);
                Directory.Delete(sshd.DirectorioEstado, recursive: true);
            }

            // Assert
            _ = isBajadaColocada.Should().BeFalse(bajada);
            _ = isSubidaColocada.Should().BeFalse(subida);
            foreach (string mensaje in (string[])[bajada, subida])
                _ = mensaje.Should().Contain("el sha256sum del servidor no es válido").And.NotContain("cambiando").And.NotContain("otro proceso");
            _ = bajada.Split("se conserva").Length.Should().BeLessThanOrEqualTo(2, $"no repite que lo bajado se conserva: {bajada}");
        }

        // El sha256sum del servidor da bien el de la cadena abc pero no el del archivo: no da ninguno («sin_suma») o da uno que
        // no cuadra con lo bajado ni tras volver a comprobar los trozos («fija»). La bajada no se coloca y el error
        // dice una sola vez que lo bajado se conserva (lo dice el final del error, no el motivo).
        [Theory]
        [InlineData("sin_suma", false)]
        [InlineData("fija", false)]
        [InlineData("sin_suma", true)]
        [InlineData("fija", true)]
        public async Task ConUnSha256sumQueSoloFallaConElArchivo_LaBajadaNoSeColocaYDiceUnaVezQueSeConserva(string variante, bool isSftp)
        {
            // Arrange
            string directorio = Path.Combine(Path.GetTempPath(), $"ns_sumarota_{Guid.NewGuid():N}");
            string granja = GranjaBinarios.Crear(Path.Combine(directorio, "granja"), "sha256sum", "busybox");
            string roto = Path.Combine(granja, "sha256sum");
            // «fija»: el de cada trozo (hasta 256 KiB) es el correcto, así que cada trozo cuadra y solo falla el del archivo.
            string otra = variante == "fija" ? "if [ \"$n\" -gt 262144 ]; then echo 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa  -'; else echo \"$r\"; fi" : ":";
            File.WriteAllText(roto, $"#!/bin/sh\nt=$(mktemp {directorio}/suma.XXXXXX)\ncat > \"$t\"\nn=$(wc -c < \"$t\")\nr=$(/usr/bin/sha256sum < \"$t\")\nrm -f \"$t\"\ncase $r in\n  ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad*) echo \"$r\" ;;\n  *) {otra} ;;\nesac\nexit 0\n");
            ArchivoEjecutable.Reinstalar(roto, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            _ = Directory.CreateDirectory(Path.Combine(directorio, "remoto"));
            string extra = isSftp ? $"SetEnv PATH={granja}\nSubsystem sftp {SshdLocalSftp.RutaSftpServer()}" : $"SetEnv PATH={granja}";
            string estado = $".estado-sumarota-{Guid.NewGuid():N}";
            using SshdLocal sshd = SshdLocal.EnPuertoLibre(puerto => new SshdLocal(puerto, estado, $"/usr/bin/env PATH={granja} /usr/bin/bash --norc --noprofile", extra));
            OpcionesNativeSsh opciones = sshd.Opciones() with
            {
                RutaBandeja = Path.Combine(directorio, "bandeja"),
                TamanoTrozoTransferencia = 256 * 1024
            };
            string bajada;
            bool isBajadaColocada;
            try
            {
                await using GestorSesiones gestor = new(sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
                HerramientasSsh h = new(gestor, opciones);
                BandejaLocal bandeja = BandejaLocal.Crear(opciones.RutaBandeja, Path.GetTempPath(), Environment.UserName);
                bandeja.Asegurar();
                byte[] datos = new byte[(3 * 256 * 1024) + 9];
                Random.Shared.NextBytes(datos);
                string remoto = Path.Combine(directorio, "remoto", "a.bin");
                await File.WriteAllBytesAsync(remoto, datos);

                // Act
                bajada = await MensajeAsync(() => h.BajarArchivoAsync(sshd.Destino.Clave, remoto, "a.bin", esperarSegundos: 120));
                isBajadaColocada = File.Exists(Path.Combine(bandeja.Recepcion, "a.bin"));
            }
            finally
            {
                sshd.Dispose();
                Directory.Delete(directorio, recursive: true);
                Directory.Delete(sshd.DirectorioEstado, recursive: true);
            }

            // Assert
            _ = isBajadaColocada.Should().BeFalse(bajada);
            _ = bajada.Should().Contain(variante == "fija" ? "el archivo remoto está cambiando" : "no llegó o no es válido");
            _ = (bajada.Split("se conserva").Length - 1).Should().Be(1, $"dice una vez que lo bajado se conserva: {bajada}");
        }

        // Un servidor hostil cuyo bash mete bytes sin fin en la salida del script de comprobación, detrás de la marca de inicio:
        // la salida va a memoria y tiene tope (medido sin él, con 1,5 GB: pico de 4,9 GiB de RSS y «Stream was too long»).
        [Fact]
        public async Task ConUnServidorQueInundaLaSalidaDeUnScript_LaTransferenciaParaConUnErrorClaro()
        {
            // Arrange
            string directorio = Path.Combine(Path.GetTempPath(), $"ns_inunda_{Guid.NewGuid():N}");
            string granja = GranjaBinarios.Crear(Path.Combine(directorio, "granja"), "bash");
            string falso = Path.Combine(granja, "bash");
            File.WriteAllText(falso, "#!/bin/sh\n/usr/bin/bash \"$@\" | { IFS= read -r l; printf '%s\\n' \"$l\"; head -c 20000000 /dev/zero | tr '\\0' a; echo; cat; }\n");
            ArchivoEjecutable.Reinstalar(falso, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            _ = Directory.CreateDirectory(Path.Combine(directorio, "remoto"));
            string estado = $".estado-inunda-{Guid.NewGuid():N}";
            using SshdLocal sshd = SshdLocal.EnPuertoLibre(puerto => new SshdLocal(puerto, estado, "/usr/bin/bash --norc --noprofile", $"SetEnv PATH={granja}"));
            OpcionesNativeSsh opciones = sshd.Opciones() with { RutaBandeja = Path.Combine(directorio, "bandeja") };
            string bajada;
            try
            {
                await using GestorSesiones gestor = new(sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
                HerramientasSsh h = new(gestor, opciones);
                string remoto = Path.Combine(directorio, "remoto", "a.bin");
                await File.WriteAllBytesAsync(remoto, [1, 2, 3]);

                // Act
                bajada = await MensajeAsync(() => h.BajarArchivoAsync(sshd.Destino.Clave, remoto, "a.bin", esperarSegundos: 60));
            }
            finally
            {
                sshd.Dispose();
                Directory.Delete(directorio, recursive: true);
                Directory.Delete(sshd.DirectorioEstado, recursive: true);
            }

            // Assert
            _ = bajada.Should().Contain("La salida del script de la transferencia").And.Contain("16 MiB");
        }

        private static async Task<string> MensajeAsync(Func<Task<ModelContextProtocol.Protocol.CallToolResult>> transferencia)
        {
            try
            {
                ResultadoComando r = await transferencia().ComoComando();
                return $"{r.Estado}: {r.Salida}";
            }
            catch (NativeSshException ex)
            {
                return ex.Message;
            }
        }
    }
}
