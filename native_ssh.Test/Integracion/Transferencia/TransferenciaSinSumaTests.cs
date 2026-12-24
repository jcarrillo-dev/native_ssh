using System.Diagnostics.CodeAnalysis;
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
    // Servidor sin sha256sum ni busybox (un PATH de granja sin ellos, en el shell y en los canales exec): la transferencia se
    // hace, pero la respuesta dice que NO se verificó con sha256 y nunca la da por verificada; sin suma no se reanuda.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class TransferenciaSinSumaTests : IAsyncLifetime
    {
        private readonly string _directorio = Path.Combine(Path.GetTempPath(), $"ns_sinsuma_{Guid.NewGuid():N}");
        private SshdLocal? _sshd;
        private GestorSesiones? _gestor;
        private OpcionesNativeSsh? _opciones;

        public Task InitializeAsync()
        {
            string granja = GranjaBinarios.Crear(Path.Combine(_directorio, "granja"), "sha256sum", "busybox");
            _ = Directory.CreateDirectory(Path.Combine(_directorio, "remoto"));
            _ = Directory.CreateDirectory(Path.Combine(_directorio, "parciales"));
            string estado = $".estado-sinsuma-{Guid.NewGuid():N}";
            _sshd = SshdLocal.EnPuertoLibre(puerto => new SshdLocal(
                puerto,
                estado,
                $"/usr/bin/env PATH={granja} /usr/bin/bash --norc --noprofile",
                $"SetEnv PATH={granja}"));
            _opciones = _sshd.Opciones() with
            {
                RutaBandeja = Path.Combine(_directorio, "bandeja"),
                PrefijoParciales = Path.Combine(_directorio, "parciales", "ns"),
                TamanoTrozoTransferencia = 256 * 1024
            };
            _gestor = new GestorSesiones(_sshd.Fabrica(_opciones), new LimitadorConexiones(_opciones, TimeProvider.System), new RegistroPeticiones(_opciones, TimeProvider.System), _opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return Task.CompletedTask;
        }

        public async Task DisposeAsync()
        {
            try
            {
                if (_gestor is not null)
                    await _gestor.DisposeAsync();
            }
            finally
            {
                if (_sshd is not null)
                {
                    _sshd.Dispose();
                    Directory.Delete(_sshd.DirectorioEstado, recursive: true);
                }

                Directory.Delete(_directorio, recursive: true);
            }
        }

        [Fact]
        public async Task SubirYBajar_SeHacenPeroLaRespuestaDiceQueNoSeVerificoConSha256()
        {
            // Arrange
            HerramientasSsh h = new(_gestor!, _opciones!);
            BandejaLocal bandeja = BandejaLocal.Crear(_opciones!.RutaBandeja, Path.GetTempPath(), Environment.UserName);
            bandeja.Asegurar();
            byte[] datos = new byte[(3 * 256 * 1024) + 5];
            Random.Shared.NextBytes(datos);
            await File.WriteAllBytesAsync(Path.Combine(bandeja.Envio, "a.bin"), datos);
            string remoto = Path.Combine(_directorio, "remoto", "a.bin");

            // Act
            ResultadoComando subida = await h.SubirArchivoAsync(_sshd!.Destino.Clave, "a.bin", remoto, esperarSegundos: 120).ComoComando();
            ResultadoComando bajada = await h.BajarArchivoAsync(_sshd.Destino.Clave, remoto, "a.bin", esperarSegundos: 120).ComoComando();
            ResumenTransferencia[] estado = h.Estado().Transferencias!;

            // Assert
            _ = subida.Estado.Should().Be(EstadoPeticionEnum.Completado, subida.Salida);
            _ = subida.Salida.Should().Contain("NO se verificó con sha256").And.Contain("cksum");
            _ = File.ReadAllBytes(remoto).Should().Equal(datos);
            _ = bajada.Estado.Should().Be(EstadoPeticionEnum.Completado, bajada.Salida);
            _ = bajada.Salida.Should().Contain("NO se verificó con sha256");
            _ = File.ReadAllBytes(Path.Combine(bandeja.Recepcion, "a.bin")).Should().Equal(datos);
            _ = estado.Should().OnlyContain(t => t.Verificacion!.Contains("NO se verificó con sha256", StringComparison.Ordinal));
        }

        // Otro proceso de native_ssh con la misma bandeja (otro gestor, sin la exclusión del proceso) baja al mismo nombreLocal
        // mientras la primera tiene su temporal abierto, detenida justo antes de colocarlo. Sin sha256 la otra no puede reanudar
        // y borraba el temporal por su nombre, que era el de la primera (en Linux el bloqueo no impide borrarlo): la primera ya
        // no tenía nada que colocar.
        [Fact]
        public async Task OtroProcesoBajaAlMismoNombreLocal_NoLeBorraElTemporal()
        {
            // Arrange
            OpcionesNativeSsh opciones = _opciones!;
            SshdLocal sshd = _sshd!;
            BandejaLocal.Crear(opciones.RutaBandeja, Path.GetTempPath(), Environment.UserName).Asegurar();
            byte[] x = new byte[(2 * 256 * 1024) + 5];
            Random.Shared.NextBytes(x);
            string remotoX = Path.Combine(_directorio, "remoto", "x.bin");
            string remotoY = Path.Combine(_directorio, "remoto", "y.bin");
            await File.WriteAllBytesAsync(remotoX, x);
            await File.WriteAllBytesAsync(remotoY, new byte[1000]);
            await using GestorSesiones otroProceso = new(sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh otra = new(otroProceso, opciones) { ExclusionLocalPrueba = "otro proceso" };
            ResultadoComando? terminadaOtra = null;
            HerramientasSsh primera = new(_gestor!, opciones)
            {
                AntesDeColocarBajadaPrueba = async () =>
                {
                    if (terminadaOtra is not null)
                        return;

                    ResultadoComando lanzada = await otra.BajarArchivoAsync(sshd.Destino.Clave, remotoY, "dest.bin", overwrite: false, timeoutSegundos: 120, esperarSegundos: 0).ComoComando();
                    terminadaOtra = await EsperarFinAsync(otra, lanzada.Id);
                }
            };

            // Act
            ResultadoComando r = await primera.BajarArchivoAsync(sshd.Destino.Clave, remotoX, "dest.bin", overwrite: false, timeoutSegundos: 600, esperarSegundos: 0).ComoComando();
            ResultadoComando fin = await EsperarFinAsync(primera, r.Id);
            ResultadoComando otraFin = terminadaOtra ?? throw new InvalidOperationException("la otra bajada no llegó a lanzarse");

            // Assert
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Completado, fin.Salida);
            _ = File.ReadAllBytes(Path.Combine(opciones.RutaBandeja!, BandejaLocal.NombreRecepcion, "dest.bin")).Should().Equal(x);
            _ = otraFin.Estado.Should().Be(EstadoPeticionEnum.Error, otraFin.Salida);
            _ = otraFin.Salida.Should().Contain("lo tiene abierto otra bajada").And.Contain("no se ha tocado: esta bajada no llegó a abrirlo")
                .And.NotContain("Se borró", "el temporal era de la primera");
        }

        // Sin overwrite, el destino aparece en la bandeja justo antes de colocar lo bajado (el gancho lo crea). Sin sha256 no se
        // puede reanudar y lo bajado se borra: la respuesta no puede decir a la vez que sigue en el temporal.
        [Fact]
        public async Task DestinoQueApareceAlColocar_SinOverwrite_LaRespuestaDiceLoQueSeHaceConLoBajado()
        {
            // Arrange
            OpcionesNativeSsh opciones = _opciones!;
            SshdLocal sshd = _sshd!;
            BandejaLocal.Crear(opciones.RutaBandeja, Path.GetTempPath(), Environment.UserName).Asegurar();
            byte[] x = new byte[(2 * 256 * 1024) + 5];
            Random.Shared.NextBytes(x);
            string remoto = Path.Combine(_directorio, "remoto", "x.bin");
            await File.WriteAllBytesAsync(remoto, x);
            string destino = Path.Combine(opciones.RutaBandeja!, BandejaLocal.NombreRecepcion, "dest.bin");
            HerramientasSsh h = new(_gestor!, opciones)
            {
                AntesDeColocarBajadaPrueba = () => File.WriteAllBytesAsync(destino, [1, 2, 3])
            };

            // Act
            ResultadoComando r = await h.BajarArchivoAsync(sshd.Destino.Clave, remoto, "dest.bin", overwrite: false, timeoutSegundos: 600, esperarSegundos: 0).ComoComando();
            ResultadoComando fin = await EsperarFinAsync(h, r.Id);

            // Assert
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Error, fin.Salida);
            _ = fin.Salida.Should().Contain("apareció mientras se bajaba").And.Contain("Se borró lo bajado")
                .And.NotContain("sigue en", "lo bajado no sigue en el temporal: sin sha256 se borra");
            _ = File.ReadAllBytes(destino).Should().Equal([1, 2, 3], "el archivo que apareció no se sobrescribe");
            _ = Directory.GetFiles(Path.Combine(opciones.RutaBandeja!, BandejaLocal.NombreParcialesRecepcion), "*.ns_parcial", new EnumerationOptions { AttributesToSkip = 0 }).Should().BeEmpty();
        }

        private static async Task<ResultadoComando> EsperarFinAsync(HerramientasSsh herramientas, string id)
        {
            for (int i = 0; i < 20; i++)
            {
                ResultadoComando r = await herramientas.LeerSalidaAsync(id, 0, 30).ComoComando();
                if (r.Estado.IsFinal())
                    return r;
            }

            throw new TimeoutException($"La transferencia {id} no terminó.");
        }
    }
}
