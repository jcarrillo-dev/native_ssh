using System.Linq;
using System.Security.Cryptography;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad.Bandeja;
using NativeSsh.Test.Integracion.Transferencia;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // ssh_upload_file y ssh_download_file en contenedores: con sudo real, por sftp (Debian con internal-sftp)
    // y por la vía de reserva (Alpine/busybox sin sftp-server: canales exec con el dd de busybox), con reanudación,
    // cancelación y lecturas cortas hacia dd.
    public sealed partial class ContenedorSudoTests
    {
        private const int TrozoContenedor = 256 * 1024;

        private static (HerramientasSsh Herramientas, string Bandeja) HerramientasTransferencia(Entorno entorno, int canales = 3, TimeSpan? pausa = null, Func<Stream, Stream>? envolver = null, Func<Stream, Stream>? envolverDestino = null)
        {
            string bandeja = Path.Combine(Path.GetTempPath(), $"ns_trans_cont_{Guid.NewGuid():N}");
            OpcionesNativeSsh opciones = entorno.Servidor.Opciones() with { RutaBandeja = bandeja, TamanoTrozoTransferencia = TrozoContenedor, CanalesTransferencia = canales };
            BandejaLocal.Crear(bandeja, Path.GetTempPath(), Environment.UserName).Asegurar();
            return (new HerramientasSsh(entorno.Gestor, opciones) { PausaEntreTrozos = pausa ?? TimeSpan.Zero, EnvolverOrigenPrueba = envolver, EnvolverDestinoPrueba = envolverDestino }, bandeja);
        }

        private static async Task<ResultadoComando> FinAsync(HerramientasSsh herramientas, ResultadoComando inicial)
        {
            ResultadoComando r = inicial;
            for (int i = 0; i < 20 && !r.Estado.IsFinal(); i++)
                r = await herramientas.LeerSalidaAsync(inicial.Id, 0, 30).ComoComando();
            return r;
        }

        private static byte[] Datos(int bytes)
        {
            byte[] datos = new byte[bytes];
            Random.Shared.NextBytes(datos);
            for (int i = 0; i < datos.Length; i += 1000)
                datos[i] = 0;
            return datos;
        }

        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian, true)]
        [InlineData(ContenedorSudo.Debian, false)]
        [InlineData(ContenedorSudo.Alpine, false)]
        [InlineData(ContenedorSudo.CentOs, true)]
        [InlineData(ContenedorSudo.CentOs, false)]
        [InlineData(ContenedorSudo.Ubi, true)]
        [InlineData(ContenedorSudo.Ubi, false)]
        public async Task SubirConSudo_SobreUnArchivoDeRoot_ConservaPropietarioGrupoYModoYVerificaSha256(string distro, bool isSftp)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro, isSftp);
            (HerramientasSsh h, string bandeja) = HerramientasTransferencia(entorno);
            try
            {
                await entorno.AutenticarSudoAsync(h);
                string archivo = $"{entorno.DirectorioRoot}/app.bin";
                _ = entorno.Root("printf 'antes\\n' > \"$1\" && chown root:adm \"$1\" 2>/dev/null || chown root:root \"$1\"; chmod 0640 \"$1\"", archivo);
                string grupo = entorno.Root("stat -c '%G' -- \"$1\"", archivo).Trim();
                byte[] datos = Datos((3 * TrozoContenedor) + 77);
                await File.WriteAllBytesAsync(Path.Combine(bandeja, "send", "app.bin"), datos);

                // Act
                ResultadoComando r = await FinAsync(h, await h.SubirArchivoAsync(entorno.Destino, "app.bin", archivo, overwrite: true, sudo: true, esperarSegundos: 120).ComoComando());
                salida.WriteLine(r.Salida);

                // Assert
                _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Salida);
                _ = r.Salida.Should().Contain(isSftp ? "Vía sftp" : "Vía exec").And.Contain("sha256 del archivo completo");
                _ = entorno.Root("stat -c '%U:%G %a' -- \"$1\"", archivo).Trim().Should().Be($"root:{grupo} 640");
                _ = entorno.Root("sha256sum \"$1\"", archivo).Should().StartWith(Convert.ToHexStringLower(SHA256.HashData(datos)));
            }
            finally
            {
                Directory.Delete(bandeja, recursive: true);
            }
        }

        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian, true)]
        [InlineData(ContenedorSudo.Alpine, false)]
        [InlineData(ContenedorSudo.CentOs, true)]
        [InlineData(ContenedorSudo.Ubi, true)]
        public async Task SubirConSudo_ArchivoNuevoEnDirectorioDeRoot_LoCreaRoot(string distro, bool isSftp)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro, isSftp);
            (HerramientasSsh h, string bandeja) = HerramientasTransferencia(entorno);
            try
            {
                await entorno.AutenticarSudoAsync(h);
                string archivo = $"{entorno.DirectorioRoot}/nuevo.bin";
                byte[] datos = Datos(TrozoContenedor + 1);
                await File.WriteAllBytesAsync(Path.Combine(bandeja, "send", "nuevo.bin"), datos);

                // Act
                ResultadoComando r = await FinAsync(h, await h.SubirArchivoAsync(entorno.Destino, "nuevo.bin", archivo, sudo: true, esperarSegundos: 120).ComoComando());

                // Assert
                _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Salida);
                _ = entorno.Root("stat -c '%U' -- \"$1\"", archivo).Trim().Should().Be("root");
                _ = entorno.Root("ls -A /var/tmp/native_ssh-prueba/subidas").Should().BeEmpty("el temporal se borra al colocar");
            }
            finally
            {
                Directory.Delete(bandeja, recursive: true);
            }
        }

        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian, true)]
        [InlineData(ContenedorSudo.Alpine, false)]
        [InlineData(ContenedorSudo.CentOs, true)]
        [InlineData(ContenedorSudo.Ubi, true)]
        public async Task Bajar_Reanuda_Cancela_YSinSudoNoLeeLoDeRoot(string distro, bool isSftp)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro, isSftp);
            (HerramientasSsh h, string bandeja) = HerramientasTransferencia(entorno, canales: 1, pausa: TimeSpan.FromMilliseconds(200));
            (HerramientasSsh rapida, string bandejaRapida) = HerramientasTransferencia(entorno);
            try
            {
                byte[] datos = Datos(12 * TrozoContenedor);
                string ruta = $"{entorno.DirectorioUsuario}/b.bin";
                string temporal = Path.Combine(Path.GetTempPath(), $"ns_cont_{Guid.NewGuid():N}");
                await File.WriteAllBytesAsync(temporal, datos);
                _ = ContenedorSudo_Copiar(entorno, temporal, ruta);
                File.Delete(temporal);
                string secreto = $"{entorno.DirectorioRoot}/secreto";
                _ = entorno.Root("echo s > \"$1\" && chmod 600 \"$1\"", secreto);

                // Act: una bajada cortada por el plazo, otra cancelada a medias y la que reanuda la primera.
                ResultadoComando cortada = await FinAsync(h, await h.BajarArchivoAsync(entorno.Destino, ruta, "b.bin", timeoutSegundos: 1, esperarSegundos: 0).ComoComando());
                ResultadoComando otra = await h.BajarArchivoAsync(entorno.Destino, ruta, "c.bin", esperarSegundos: 0).ComoComando();
                await EsperasPrueba.EsperarHastaAsync(() => h.Estado().Transferencias!.Single(t => t.Id == otra.Id).Bytes > 0, TimeSpan.FromSeconds(30));
                ResultadoComando cancelada = await FinAsync(h, await h.CancelarAsync(otra.Id).ComoComando());
                HerramientasSsh reanuda = new(entorno.Gestor, entorno.Servidor.Opciones() with { RutaBandeja = bandeja, TamanoTrozoTransferencia = TrozoContenedor });
                ResultadoComando reanudada = await FinAsync(reanuda, await reanuda.BajarArchivoAsync(entorno.Destino, ruta, "b.bin", esperarSegundos: 120).ComoComando());
                Func<Task> deRoot = async () => await FinAsync(rapida, await rapida.BajarArchivoAsync(entorno.Destino, secreto, "s", esperarSegundos: 60).ComoComando());

                // Assert
                _ = cortada.Estado.Should().Be(EstadoPeticionEnum.TiempoAgotado, cortada.Salida);
                _ = cancelada.Estado.Should().Be(EstadoPeticionEnum.Cancelado, cancelada.Salida);
                _ = File.Exists(Path.Combine(bandeja, BandejaLocal.NombreParcialesRecepcion, ".c.bin.ns_parcial")).Should().BeFalse("ssh_cancel borra lo bajado");
                _ = reanudada.Estado.Should().Be(EstadoPeticionEnum.Completado, reanudada.Salida);
                _ = reanudada.Salida.Should().Contain("Reanudada:").And.Contain(isSftp ? "Vía sftp" : "Vía exec");
                _ = File.ReadAllBytes(Path.Combine(bandeja, "recv", "b.bin")).Should().Equal(datos);
                _ = (await deRoot.Should().ThrowAsync<NativeSshException>()).Which.Message.Should().Contain("sin permiso de lectura");
            }
            finally
            {
                Directory.Delete(bandeja, recursive: true);
                // La de la bajada de lo de root también: sin borrarla quedaba una vacía por fila en el temporal.
                Directory.Delete(bandejaRapida, recursive: true);
            }
        }

        [TheoryContenedor]
        [InlineData(ContenedorSudo.Alpine)]
        public async Task SubirPorDdDeBusybox_ConLecturasCortasEIrregulares_YCancelarYReanudar(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            (HerramientasSsh irregular, string bandeja) = HerramientasTransferencia(entorno, envolver: static origen => new FlujoIrregular(origen));
            try
            {
                byte[] datos = Datos((4 * TrozoContenedor) + 999);
                await File.WriteAllBytesAsync(Path.Combine(bandeja, "send", "a.bin"), datos);
                string ruta = $"{entorno.DirectorioUsuario}/a.bin";
                string otra = $"{entorno.DirectorioUsuario}/otra.bin";
                HerramientasSsh mismaBandeja = new(entorno.Gestor, entorno.Servidor.Opciones() with { RutaBandeja = bandeja, TamanoTrozoTransferencia = TrozoContenedor, CanalesTransferencia = 1 }) { PausaEntreTrozos = TimeSpan.FromMilliseconds(200) };

                // Act
                ResultadoComando subida = await FinAsync(irregular, await irregular.SubirArchivoAsync(entorno.Destino, "a.bin", ruta, esperarSegundos: 120).ComoComando());
                ResultadoComando enCurso = await mismaBandeja.SubirArchivoAsync(entorno.Destino, "a.bin", otra, esperarSegundos: 0).ComoComando();
                await EsperasPrueba.EsperarHastaAsync(() => mismaBandeja.Estado().Transferencias!.Single(t => t.Id == enCurso.Id).Bytes > 0, TimeSpan.FromSeconds(30));
                ResultadoComando cancelada = await FinAsync(mismaBandeja, await mismaBandeja.CancelarAsync(enCurso.Id).ComoComando());
                string restos = entorno.Servidor.ComoUsuario("ls -A /var/tmp/native_ssh-prueba/subidas 2>/dev/null; true");

                // Assert
                _ = subida.Estado.Should().Be(EstadoPeticionEnum.Completado, subida.Salida);
                _ = subida.Salida.Should().Contain("Vía exec").And.Contain("sha256 del archivo completo");
                _ = entorno.Servidor.ComoUsuario("sha256sum \"$1\"", ruta).Should().StartWith(Convert.ToHexStringLower(SHA256.HashData(datos)));
                _ = cancelada.Estado.Should().Be(EstadoPeticionEnum.Cancelado, cancelada.Salida);
                _ = restos.Should().BeEmpty("ssh_cancel borra el temporal remoto");
                _ = entorno.Servidor.ComoUsuario("test -e \"$1\" && echo existe || echo no", otra).Should().Be("no\n");
            }
            finally
            {
                Directory.Delete(bandeja, recursive: true);
            }
        }

        // Copia un archivo local al contenedor, del usuario de prueba (para preparar el origen de una bajada).
        private static string ContenedorSudo_Copiar(Entorno entorno, string local, string ruta)
        {
            (int codigo, string _, string errores) = ServidorContenedor.Podman(["cp", local, $"{entorno.Servidor.Contenedor}:{ruta}"], TimeSpan.FromMinutes(1));
            return codigo != 0
                ? throw new InvalidOperationException($"podman cp falló: {errores}")
                : entorno.Root("chown \"$2\" \"$1\" && chmod 0644 \"$1\"", ruta, entorno.Servidor.Usuario);
        }
    }
}
