using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Transferencia
{
    public abstract partial class TransferenciaIntegracionTests
    {
        private static string Bash(string comando)
        {
            ProcessStartInfo inicio = new("/usr/bin/bash", ["-c", comando]) { RedirectStandardOutput = true };
            using Process proceso = Process.Start(inicio)!;
            string texto = proceso.StandardOutput.ReadToEnd();
            proceso.WaitForExit();
            _ = proceso.ExitCode.Should().Be(0, comando);
            return texto;
        }

        // Un archivo nuevo en un directorio con ACL por defecto queda como con '>' también al subirlo.
        [Fact]
        public async Task Subir_ArchivoNuevoEnDirectorioConAclPorDefecto_QuedaComoConRedireccion()
        {
            // Arrange
            string carpeta = Remoto("acl_defecto");
            _ = Directory.CreateDirectory(carpeta);
            string referencia = Path.Combine(carpeta, "referencia.bin");
            string ruta = Path.Combine(carpeta, "a.bin");
            _ = EnEnvio("a.bin", Aleatorio(13));
            _ = Bash($"setfacl -d -m u:nobody:rwx '{carpeta}' && : > '{referencia}'");

            // Act
            ResultadoComando r = await SubirAsync("a.bin", ruta);

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Salida);
            _ = Bash($"getfacl -cp -- '{ruta}'").Should().Be(Bash($"getfacl -cp -- '{referencia}'")).And.Contain("mask::rw-");
        }

        [Theory]
        [InlineData(0)]
        [InlineData(13)]
        [InlineData(Trozo)]
        [InlineData((5 * Trozo) + 12345)]
        public async Task Subir_CopiaElArchivoExactoYLoVerificaConSha256(int bytes)
        {
            // Arrange
            byte[] datos = EnEnvio("a.bin", Aleatorio(bytes));

            // Act
            ResultadoComando r = await SubirAsync("a.bin", Remoto("a.bin"));

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Salida);
            _ = File.ReadAllBytes(Remoto("a.bin")).Should().Equal(datos);
            _ = r.Salida.Should().Contain(Convert.ToHexStringLower(SHA256.HashData(datos))).And.Contain("sha256 del archivo completo");
            if (bytes > 0)
                _ = r.Salida.Should().Contain($"Vía {Via}");
            _ = Directory.GetFiles(DirectorioParciales).Should().BeEmpty("el temporal se consume al colocar");
        }

        [Fact]
        public async Task Subir_SinOverwrite_NoTocaUnArchivoQueYaExisteNiSubeNada()
        {
            // Arrange
            _ = EnEnvio("a.bin", Aleatorio(1000));
            await File.WriteAllTextAsync(Remoto("a.bin"), "original");

            // Act
            Func<Task> subir = () => SubirAsync("a.bin", Remoto("a.bin"));

            // Assert
            _ = (await subir.Should().ThrowAsync<NativeSshException>()).Which.Message.Should().Contain("ya existe");
            _ = (await File.ReadAllTextAsync(Remoto("a.bin"))).Should().Be("original");
        }

        [Fact]
        public async Task Subir_ConOverwrite_ConservaElModoDelOriginal()
        {
            // Arrange
            byte[] datos = EnEnvio("a.bin", Aleatorio(3 * Trozo));
            await File.WriteAllTextAsync(Remoto("a.bin"), "original");
            File.SetUnixFileMode(Remoto("a.bin"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);

            // Act
            ResultadoComando r = await SubirAsync("a.bin", Remoto("a.bin"), isOverwrite: true);

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Salida);
            _ = File.ReadAllBytes(Remoto("a.bin")).Should().Equal(datos);
            _ = File.GetUnixFileMode(Remoto("a.bin")).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
            _ = r.Salida.Should().Contain("isAtomica=true");
        }

        [Fact]
        public async Task Subir_Reanuda_ReenviaSoloLosTrozosQueFaltanOCambiaron()
        {
            // Arrange: un temporal anterior con los dos primeros trozos bien, el tercero mal y sin el resto.
            byte[] datos = EnEnvio("a.bin", Aleatorio((6 * Trozo) + 7));
            string ruta = Remoto("a.bin");
            ResultadoComando previa = await SubirAsync("a.bin", Remoto("otro.bin"));
            _ = previa.Estado.Should().Be(EstadoPeticionEnum.Completado, previa.Salida);
            string parcial = Path.Combine(DirectorioParciales, HerramientasSsh.NombreParcialRemoto(_sshd.Destino.ClaveSesion, ruta));
            byte[] trozado = datos[..(3 * Trozo)];
            trozado[(2 * Trozo) + 5] ^= 0xFF;
            await File.WriteAllBytesAsync(parcial, trozado);
            File.SetUnixFileMode(parcial, UnixFileMode.UserRead | UnixFileMode.UserWrite);

            // Act
            ResultadoComando r = await SubirAsync("a.bin", ruta);

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Salida);
            _ = File.ReadAllBytes(ruta).Should().Equal(datos);
            _ = r.Salida.Should().Contain("Reanudada: 2 de 7 trozos");
            _ = File.Exists(parcial).Should().BeFalse();
        }

        [Fact]
        public async Task Subir_ConPlazoAgotado_ConservaElTemporalYRepetirLaLlamadaReanuda()
        {
            // Arrange
            byte[] datos = EnEnvio("a.bin", Aleatorio(12 * Trozo));
            HerramientasSsh lenta = Herramientas(Opciones with { CanalesTransferencia = 1 }, TimeSpan.FromMilliseconds(250));

            // Act
            ResultadoComando r = await lenta.SubirArchivoAsync(Destino, "a.bin", Remoto("a.bin"), timeoutSegundos: 1, esperarSegundos: 0).ComoComando();
            ResultadoComando cortada = await EsperarFinAsync(lenta, r.Id);
            ResultadoEstado estado = lenta.Estado();
            bool isColocado = File.Exists(Remoto("a.bin"));
            ResultadoComando reanudada = await SubirAsync("a.bin", Remoto("a.bin"));

            // Assert
            _ = cortada.Estado.Should().Be(EstadoPeticionEnum.TiempoAgotado, cortada.Salida);
            _ = cortada.Salida.Should().Contain("se conserva en el servidor");
            _ = estado.Sesiones.Single().TemporalesSubida.Should().ContainSingle().Which.Should().StartWith(DirectorioParciales);
            _ = isColocado.Should().BeFalse();
            _ = reanudada.Estado.Should().Be(EstadoPeticionEnum.Completado, reanudada.Salida);
            _ = reanudada.Salida.Should().Contain("Reanudada:");
            _ = File.ReadAllBytes(Remoto("a.bin")).Should().Equal(datos);
            _ = Herramientas().Estado().Sesiones.Single().TemporalesSubida.Should().BeNull();
        }

        [Fact]
        public async Task Subir_ConLaColocacionFallida_ConservaElTemporalIntegroParaReanudar()
        {
            // Arrange: el directorio de destino no admite escritura: la preparación pasa y la colocación falla.
            byte[] datos = EnEnvio("a.bin", Aleatorio(3 * Trozo));
            string directorio = Directory.CreateDirectory(Remoto("cerrado")).FullName;
            File.SetUnixFileMode(directorio, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            string ruta = Path.Combine(directorio, "a.bin");

            // Act
            Func<Task> subir = () => SubirAsync("a.bin", ruta);
            NativeSshException error = (await subir.Should().ThrowAsync<NativeSshException>()).Which;
            File.SetUnixFileMode(directorio, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string[] parciales = Directory.GetFiles(DirectorioParciales, "*.parcial");

            // Assert
            _ = error.Message.Should().Contain("se conserva en el servidor");
            _ = parciales.Should().ContainSingle();
            _ = File.ReadAllBytes(parciales[0]).Should().Equal(datos);
            ResultadoComando reanudada = await SubirAsync("a.bin", ruta);
            _ = reanudada.Salida.Should().Contain("Reanudada: 3 de 3 trozos");
            _ = File.ReadAllBytes(ruta).Should().Equal(datos);
        }

        [Fact]
        public async Task PrimeraSubidaDeLaSesion_BarreLosTemporalesViejosYListaLosRecientes()
        {
            // Arrange
            _ = Directory.CreateDirectory(DirectorioParciales);
            File.SetUnixFileMode(Path.GetDirectoryName(DirectorioParciales)!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(DirectorioParciales, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string viejo = Path.Combine(DirectorioParciales, "viejo.parcial");
            string reciente = Path.Combine(DirectorioParciales, "reciente.parcial");
            await File.WriteAllBytesAsync(viejo, new byte[10]);
            await File.WriteAllBytesAsync(reciente, new byte[20]);
            File.SetLastWriteTimeUtc(viejo, DateTime.UtcNow.AddDays(-2));
            _ = EnEnvio("a.bin", Aleatorio(100));

            // Act
            ResultadoComando r = await SubirAsync("a.bin", Remoto("a.bin"));
            ResultadoEstado estado = Herramientas().Estado();

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Salida);
            _ = File.Exists(viejo).Should().BeFalse();
            _ = File.Exists(reciente).Should().BeTrue();
            _ = estado.Sesiones.Single().TemporalesSubida.Should().ContainSingle().Which.Should().Contain("reciente.parcial").And.Contain("20 bytes");
        }

        [Fact]
        public async Task Subir_ConLecturasCortasEIrregulares_ElArchivoYSuSha256Cuadran()
        {
            // Arrange: cada trozo llega al servidor en escrituras de 1–7 KiB con pausas (dd sin count las junta seguidas).
            byte[] datos = EnEnvio("a.bin", Aleatorio((3 * Trozo) + 4321));
            HerramientasSsh h = new(_gestor, Opciones) { EnvolverOrigenPrueba = static origen => new FlujoIrregular(origen) };

            // Act
            ResultadoComando r = await h.SubirArchivoAsync(Destino, "a.bin", Remoto("a.bin"), esperarSegundos: 120).ComoComando();

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado, r.Salida);
            _ = File.ReadAllBytes(Remoto("a.bin")).Should().Equal(datos);
        }

        // Un escritor que tenía abierto el temporal subido (un dd o un sftp-server rezagado, otro
        // proceso que sube al mismo destino) no puede cambiar el archivo ya colocado y verificado: la colocación no comparte
        // el inodo con el temporal.
        [Fact]
        public async Task Colocar_UnEscritorQueTeniaAbiertoElTemporal_NoCambiaLoColocado()
        {
            // Arrange
            byte[] datos = EnEnvio("a.bin", Aleatorio(8 * Trozo));
            HerramientasSsh h = Herramientas(Opciones with { CanalesTransferencia = 1 }, TimeSpan.FromMilliseconds(150));
            ResultadoComando r = await h.SubirArchivoAsync(Destino, "a.bin", Remoto("a.bin"), esperarSegundos: 0).ComoComando();
            FileStream? escritor = null;
            await EsperasPrueba.EsperarHastaAsync(() =>
            {
                string[] parciales = Directory.Exists(DirectorioParciales) ? Directory.GetFiles(DirectorioParciales, "*.parcial") : [];
                if (parciales.Length == 1 && escritor is null)
                    escritor = new FileStream(parciales[0], FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                return escritor is not null;
            }, TimeSpan.FromSeconds(30));
            ResultadoComando fin = await EsperarFinAsync(h, r.Id);

            // Act: el escritor escribe después de que la herramienta dijo «Verificado».
            escritor!.Position = 0;
            escritor.Write("ESCRITO-TRAS-VERIFICAR"u8);
            escritor.Flush();
            await escritor.DisposeAsync();

            // Assert
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Completado, fin.Salida);
            _ = File.ReadAllBytes(Remoto("a.bin")).Should().Equal(datos);
        }

        // Con el directorio de temporales de otro usuario, el error no pide borrarlo (con sticky
        // no se puede): pide al administrador que lo quite.
        [Fact]
        public async Task Subir_ConElDirectorioDeTemporalesDeOtroUsuario_PideAlAdministradorQueLoQuite()
        {
            SudoSimulado.ExigirOtrosUsuarios();

            // Arrange
            _ = EnEnvio("a.bin", Aleatorio(100));
            string ajeno = Path.GetDirectoryName(DirectorioParciales)!;
            _ = SudoSimulado.ComoRoot("mkdir -m 700 -- \"$1\" && chown 1:1 -- \"$1\"", ajeno);

            // Act
            Func<Task> subir = () => SubirAsync("a.bin", Remoto("a.bin"));

            // Assert
            string mensaje = (await subir.Should().ThrowAsync<NativeSshException>()).Which.Message;
            _ = mensaje.Should().Contain("Pide a quien administra el servidor que lo quite").And.NotContain("Bórralo");
            _ = SudoSimulado.ComoRoot("rm -rf -- \"$1\"", ajeno);
        }

        // Un directorio de temporales propio con ACL; el consejo incluye quitarla (chmod no lo hace).
        [FactRequisito(RequisitoEnum.Setfacl)]
        public async Task Subir_ConElDirectorioDeTemporalesPropioConAcl_AconsejaQuitarLaAcl()
        {
            // Arrange
            _ = EnEnvio("a.bin", Aleatorio(100));
            string propio = Path.GetDirectoryName(DirectorioParciales)!;
            _ = Directory.CreateDirectory(propio);
            File.SetUnixFileMode(propio, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            _ = BashLocal.Ejecutar($"setfacl -m u:{Environment.UserName}:rwx '{propio}'");

            // Act
            Func<Task> subir = () => SubirAsync("a.bin", Remoto("a.bin"));

            // Assert
            _ = (await subir.Should().ThrowAsync<NativeSshException>()).Which.Message.Should().Contain($"setfacl -b {propio}");
        }

        // Integración de S y T: la ruta relativa se fija contra el directorio de trabajo antes de responder. La transferencia
        // sigue en segundo plano y un ssh_set_cwd posterior no la espera: sin esto, la colocación (por la cola del shell) y la
        // vía exec la resolvían contra el directorio nuevo.
        [Fact]
        public async Task SubidaRelativa_UnSetCwdDuranteLaSubidaNoCambiaDondeSeColoca()
        {
            // Arrange
            string uno = Remoto("uno");
            string dos = Remoto("dos");
            _ = Directory.CreateDirectory(uno);
            _ = Directory.CreateDirectory(dos);
            byte[] datos = EnEnvio("a.bin", Aleatorio(12 * Trozo));
            HerramientasSsh lenta = Herramientas(Opciones with { CanalesTransferencia = 1 }, TimeSpan.FromMilliseconds(200));
            _ = await lenta.FijarDirectorioAsync(Destino, uno);
            ResultadoComando r = await lenta.SubirArchivoAsync(Destino, "a.bin", "a.bin", esperarSegundos: 0).ComoComando();

            // Act
            _ = await lenta.FijarDirectorioAsync(Destino, dos);
            ResultadoComando fin = await EsperarFinAsync(lenta, r.Id);

            // Assert
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Completado, fin.Salida);
            _ = File.ReadAllBytes(Path.Combine(uno, "a.bin")).Should().Equal(datos);
            _ = File.Exists(Path.Combine(dos, "a.bin")).Should().BeFalse();
        }

        // ssh_disconnect con lo subido ya comprobado y antes de colocarlo: la colocación va atada a la sesión de la subida (el
        // temporal está en ella), así que no abre otra sesión para colocarlo: el archivo no se escribe y no queda ninguna sesión.
        // El gancho espera a que la sesión salga del gestor, no a que ssh_disconnect responda: este espera a que la subida
        // publique su final (hasta su tope) antes de liberar los secretos de la sesión, y con el gancho esperando su respuesta la
        // subida no podía acabar hasta pasado el tope, como una que acaba tras el cierre (su final, el de después del cierre).
        [Fact]
        public async Task Subida_DisconnectAntesDeColocar_NoAbreOtraSesionNiColoca()
        {
            // Arrange
            HerramientasSsh? h = null;
            Task<ResultadoAccion>? desconexion = null;
            h = new HerramientasSsh(_gestor, Opciones)
            {
                AntesDeColocarSubidaPrueba = async () =>
                {
                    desconexion = h!.DesconectarAsync(Destino);
                    await EsperasPrueba.EsperarHastaAsync(() => _gestor.ListarSesiones().Length == 0, EsperasPrueba.LimiteShell);
                }
            };
            _ = EnEnvio("dc.bin", Aleatorio(100));

            // Act
            ResultadoComando enCurso = await h.SubirArchivoAsync(Destino, "dc.bin", Remoto("dc.bin"), esperarSegundos: 0).ComoComando();
            ResultadoComando final = await EsperarFinAsync(h, enCurso.Id);

            // Assert
            _ = (await desconexion!).IsHecho.Should().BeTrue();
            _ = final.Estado.Should().Be(EstadoPeticionEnum.Error, final.Salida);
            _ = _gestor.ListarSesiones().Should().BeEmpty("ssh_disconnect cerró la sesión y la colocación no abre otra");
            _ = File.Exists(Remoto("dc.bin")).Should().BeFalse("no se coloca nada");
            _ = final.Salida.Should().Contain($"La colocación de '{Remoto("dc.bin")}' no se hizo y '{Remoto("dc.bin")}' no se ha modificado: la sesión con {Destino} se cerró o cambió durante la subida (ssh_disconnect, o el destino lleva ahora a otra conexión), y lo subido está en un temporal de aquella sesión, así que no se ha enviado nada a ninguna otra sesión.");
        }
    }
}
