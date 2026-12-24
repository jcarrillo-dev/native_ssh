using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Sesion;
using NativeSsh.Ssh;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Transferencia
{
    // Medición de ssh_upload_file y ssh_download_file (no es una prueba: se omite si NATIVE_SSH_MEDIR_TRANSFERENCIA no está
    // definida; NATIVE_SSH_MEDIR, la de las medidas de memoria, no la activa).
    // NATIVE_SSH_MEDIR_TRANSFERENCIA = "<usuario@servidor:puerto>|<clave>|<known_hosts>|<directorio remoto>|<etiqueta>"; NATIVE_SSH_MEDIR_MIB
    // el tamaño del archivo (por defecto 64); NATIVE_SSH_MEDIR_SALIDA el CSV al que se anexan las filas
    // (etiqueta,dirección,vía,canales,trozo_mib,mib,segundos,mib_s). Cada transferencia con una conexión nueva.
    [Trait("Categoria", "Medicion")]
    [Trait("Categoria", "Tiempos")]
    [SupportedOSPlatform("linux")]
    public sealed class TransferenciaMedicionTests
    {
        [FactRequisito(RequisitoEnum.MedidaTransferencia)]
        public async Task Medir()
        {
            // Arrange
            string especificacion = Environment.GetEnvironmentVariable(RequisitosPrueba.TransferenciaMedicion) is { Length: > 0 } medida ? medida
                : throw new InvalidOperationException($"Sin {RequisitosPrueba.TransferenciaMedicion}: la prueba se omite (RequisitoEnum.MedidaTransferencia); llegar aquí es un error del arnés.");

            string[] partes = especificacion.Split('|');
            (string destino, string clave, string knownHosts, string remoto, string etiqueta) = (partes[0], partes[1], partes[2], partes[3], partes[4]);
            int mib = int.TryParse(Environment.GetEnvironmentVariable("NATIVE_SSH_MEDIR_MIB"), CultureInfo.InvariantCulture, out int m) ? m : 64;
            string salida = Environment.GetEnvironmentVariable("NATIVE_SSH_MEDIR_SALIDA") ?? Path.Combine(Path.GetTempPath(), "ns_medicion.csv");
            string[] canales = (Environment.GetEnvironmentVariable("NATIVE_SSH_MEDIR_CANALES") ?? "1,2,3").Split(',');
            string[] trozos = (Environment.GetEnvironmentVariable("NATIVE_SSH_MEDIR_TROZOS_MIB") ?? "1,4,16").Split(',');
            string bandeja = Path.Combine(Path.GetTempPath(), $"ns_medicion_{Guid.NewGuid():N}");
            BandejaLocal.Crear(bandeja, Path.GetTempPath(), Environment.UserName).Asegurar();
            byte[] datos = new byte[mib * 1024 * 1024];
            Random.Shared.NextBytes(datos);
            await File.WriteAllBytesAsync(Path.Combine(bandeja, "send", "m.bin"), datos);
            try
            {
                foreach (string trozo in trozos)
                    foreach (string canal in canales)
                        foreach (bool isSubida in (bool[])[true, false])
                        {
                            OpcionesNativeSsh opciones = new()
                            {
                                RutasIdentidad = [clave],
                                RutaBandeja = bandeja,
                                CanalesTransferencia = int.Parse(canal, CultureInfo.InvariantCulture),
                                TamanoTrozoTransferencia = int.Parse(trozo, CultureInfo.InvariantCulture) * 1024 * 1024,
                                MaxConexionesPorVentana = 100
                            };
                            await using GestorSesiones gestor = new(new FabricaConexionSsh(opciones, new VerificadorHostConocido([knownHosts]), NullLogger<FabricaConexionSsh>.Instance), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
                            HerramientasSsh h = new(gestor, opciones);
                            File.Delete(Path.Combine(bandeja, "recv", "m.bin"));

                            // Act
                            Stopwatch reloj = Stopwatch.StartNew();
                            ResultadoComando r = isSubida
                                ? await h.SubirArchivoAsync(destino, "m.bin", $"{remoto}/m.bin", overwrite: true, esperarSegundos: 120).ComoComando()
                                : await h.BajarArchivoAsync(destino, $"{remoto}/m.bin", "m.bin", esperarSegundos: 120).ComoComando();
                            // Cada vuelta espera hasta 120 s a que termine: con un tope de vueltas, una transferencia que no termina
                            // acaba en rojo (la aserción de abajo) y no deja la medida colgada.
                            for (int vuelta = 0; vuelta < 20 && !r.Estado.IsFinal(); vuelta++)
                                r = await h.LeerSalidaAsync(r.Id, 0, 120).ComoComando();
                            reloj.Stop();

                            // Assert
                            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Salida);
                            string via = r.Salida.Contains("Vía sftp", StringComparison.Ordinal) ? "sftp" : "exec";
                            double segundos = reloj.Elapsed.TotalSeconds;
                            await File.AppendAllTextAsync(salida, string.Create(CultureInfo.InvariantCulture, $"{etiqueta},{(isSubida ? "subida" : "bajada")},{via},{canal},{trozo},{mib},{segundos:0.000},{mib / segundos:0.00}\n"));
                        }
            }
            finally
            {
                Directory.Delete(bandeja, recursive: true);
            }
        }
    }
}
