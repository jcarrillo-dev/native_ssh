using System.Runtime.Versioning;
using System.Linq;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using JCarrillo.AOT.Core.Colecciones.Pooled.Ref;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Ssh;
using NativeSsh.Test.Utilidades.Falsos;
using NativeSsh.Test.Utilidades.Procesos;
using Renci.SshNet;

namespace NativeSsh.Test.Ssh
{
    // CI3: claves privadas con passphrase. La passphrase sale de NATIVE_SSH_PASSPHRASE o de un fichero que solo pueda leer su
    // dueño (NATIVE_SSH_PASSPHRASE_FICHERO), nunca del cliente; si falta, es incorrecta o el fichero no vale, el motivo lo dice
    // sin mostrarla, ni en los mensajes ni en el log. Claves generadas con ssh-keygen en un directorio temporal propio.
    [SupportedOSPlatform("linux")]
    public sealed class PassphraseClavesTests : IDisposable
    {
        private const string Frase = "Canario-passphrase-7Qx";
        private const string FraseIncorrecta = "Canario-incorrecta-3Kz";
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_frase_{Guid.NewGuid():N}")).FullName;
        private readonly LoggerPrueba _log = new();

        public void Dispose()
        {
            _log.Dispose();
            Directory.Delete(_directorio, recursive: true);
        }

        // Formatos: OpenSSH (el de ssh-keygen por defecto), PEM (PKCS#1, «Proc-Type: 4,ENCRYPTED») y PKCS#8 («BEGIN
        // ENCRYPTED PRIVATE KEY»): SSH.NET avisa de la falta de passphrase con una excepción propia en los tres.
        public static TheoryData<string, string> Formatos => new()
        {
            { "ed25519", "OpenSSH" },
            { "rsa", "PEM" },
            { "ecdsa", "PKCS8" }
        };

        private string Clave(string tipo, string formato, string frase)
        {
            string ruta = Path.Combine(_directorio, $"{tipo}_{formato}_{Guid.NewGuid():N}");
            string opcionFormato = formato == "OpenSSH" ? "" : $"-m {formato}";
            string bits = tipo == "rsa" ? "-b 2048" : "";
            _ = BashLocal.Ejecutar($"ssh-keygen -q -t {tipo} {bits} {opcionFormato} -N '{frase}' -f '{ruta}' -C prueba");
            _ = File.Exists(ruta).Should().BeTrue($"ssh-keygen debía crear {ruta}");
            return ruta;
        }

        private string FicheroFrase(string contenido, UnixFileMode modo)
        {
            string ruta = Path.Combine(_directorio, $"{Guid.NewGuid():N}.frase");
            File.WriteAllText(ruta, contenido);
            File.SetUnixFileMode(ruta, modo);
            return ruta;
        }

        private FabricaConexionSsh Fabrica(string? frase = null, string? fichero = null) =>
            new(new OpcionesNativeSsh { Passphrase = frase, FicheroPassphrase = fichero }, new VerificadorHostConocido([Path.Combine(_directorio, "known_hosts")]), new LoggerDe<FabricaConexionSsh>(_log));

        private (IReadOnlyList<PrivateKeyFile> Claves, List<string> Motivos) Cargar(FabricaConexionSsh fabrica, params string[] rutas)
        {
            PooledListRef<string> motivos = new();
            PooledListRef<PrivateKeyFile> claves = new();
            try
            {
                fabrica.CargarClaves(rutas, ref claves, ref motivos);
                return ([.. claves.Span], [.. motivos.Span]);
            }
            finally
            {
                claves.Dispose();
                motivos.Dispose();
            }
        }

        private void SinRastroDeLaFrase(IEnumerable<string> textos)
        {
            foreach (string texto in textos.Concat(_log.Entradas.Select(e => e.Mensaje)))
            {
                _ = texto.Should().NotContain(Frase);
                _ = texto.Should().NotContain(FraseIncorrecta);
            }
        }

        [Theory]
        [MemberData(nameof(Formatos))]
        [Trait("Categoria", "SoloLinux")]
        public void ClaveCifradaConLaPassphraseDeLaVariable_SeCarga(string tipo, string formato)
        {
            // Arrange
            string ruta = Clave(tipo, formato, Frase);
            using FabricaConexionSsh fabrica = Fabrica(frase: Frase);

            // Act
            (IReadOnlyList<PrivateKeyFile> claves, List<string> motivos) = Cargar(fabrica, ruta);

            // Assert
            _ = motivos.Should().BeEmpty();
            _ = claves.Should().ContainSingle();
        }

        [Theory]
        [InlineData("\n")]
        [InlineData("")]
        [Trait("Categoria", "SoloLinux")]
        public void ClaveCifradaConLaPassphraseDeUnFichero0600_SeCargaSinElSaltoFinal(string final)
        {
            // Arrange
            string ruta = Clave("ed25519", "OpenSSH", Frase);
            using FabricaConexionSsh fabrica = Fabrica(fichero: FicheroFrase(Frase + final, UnixFileMode.UserRead | UnixFileMode.UserWrite));

            // Act
            (IReadOnlyList<PrivateKeyFile> claves, List<string> motivos) = Cargar(fabrica, ruta);

            // Assert
            _ = motivos.Should().BeEmpty();
            _ = claves.Should().ContainSingle();
        }

        // Los espacios de los extremos son parte de la passphrase (al contrario que en el token HTTP): solo se quita el salto
        // de línea final del fichero.
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public void PassphraseConEspaciosEnLosExtremos_SeRespetan()
        {
            // Arrange
            string frase = $" {Frase} ";
            string ruta = Clave("ed25519", "OpenSSH", frase);
            using FabricaConexionSsh fabrica = Fabrica(fichero: FicheroFrase(frase + "\n", UnixFileMode.UserRead));

            // Act
            (IReadOnlyList<PrivateKeyFile> claves, List<string> motivos) = Cargar(fabrica, ruta);

            // Assert
            _ = motivos.Should().BeEmpty();
            _ = claves.Should().ContainSingle();
        }

        [Theory]
        [MemberData(nameof(Formatos))]
        [Trait("Categoria", "SoloLinux")]
        public void ClaveCifradaSinPassphrase_ElMotivoLoDiceYDiceDeDondeSale(string tipo, string formato)
        {
            // Arrange
            string ruta = Clave(tipo, formato, Frase);
            using FabricaConexionSsh fabrica = Fabrica();

            // Act
            (IReadOnlyList<PrivateKeyFile> claves, List<string> motivos) = Cargar(fabrica, ruta);

            // Assert
            _ = claves.Should().BeEmpty();
            string motivo = motivos.Should().ContainSingle().Subject;
            _ = motivo.Should().Contain(ruta).And.Contain("cifrada con passphrase").And.Contain("no hay ninguna configurada")
                .And.Contain("NATIVE_SSH_PASSPHRASE_FICHERO (solo en Linux)").And.Contain("o NATIVE_SSH_PASSPHRASE.");
            _ = _log.Entradas.Should().Contain(e => e.Nivel == LogLevel.Warning && e.Mensaje.Contains(ruta, StringComparison.Ordinal) && e.Mensaje.Contains("cifrada con passphrase", StringComparison.Ordinal));
        }

        [Theory]
        [MemberData(nameof(Formatos))]
        [Trait("Categoria", "SoloLinux")]
        public void PassphraseIncorrecta_ElMotivoLoDiceSinMostrarla(string tipo, string formato)
        {
            // Arrange
            string ruta = Clave(tipo, formato, Frase);
            using FabricaConexionSsh fabrica = Fabrica(frase: FraseIncorrecta);

            // Act
            (IReadOnlyList<PrivateKeyFile> claves, List<string> motivos) = Cargar(fabrica, ruta);

            // Assert
            _ = claves.Should().BeEmpty();
            _ = motivos.Should().ContainSingle().Which.Should().Contain(ruta).And.Contain("la passphrase de NATIVE_SSH_PASSPHRASE no la abre");
            SinRastroDeLaFrase(motivos);
        }

        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public void FicheroDeLaPassphraseLegibleParaOtros_SeRechazaConElMismoCriterioQueElToken()
        {
            // Arrange
            string ruta = Clave("ed25519", "OpenSSH", Frase);
            string fichero = FicheroFrase(Frase, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            using FabricaConexionSsh fabrica = Fabrica(fichero: fichero);

            // Act
            (IReadOnlyList<PrivateKeyFile> claves, List<string> motivos) = Cargar(fabrica, ruta);

            // Assert
            _ = claves.Should().BeEmpty();
            _ = motivos.Should().ContainSingle().Which.Should().Contain($"El fichero de la passphrase de las claves ({fichero}) tiene permisos 0644");
            SinRastroDeLaFrase(motivos);
        }

        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public void FicheroDeLaPassphraseQueNoExiste_LoDice()
        {
            // Arrange
            string ruta = Clave("ed25519", "OpenSSH", Frase);
            string fichero = Path.Combine(_directorio, "no-existe");
            using FabricaConexionSsh fabrica = Fabrica(fichero: fichero);

            // Act
            (_, List<string> motivos) = Cargar(fabrica, ruta);

            // Assert
            _ = motivos.Should().ContainSingle().Which.Should().Contain($"No existe el fichero de la passphrase de las claves ({fichero}, de NATIVE_SSH_PASSPHRASE_FICHERO)");
        }

        // Un fichero vacío (o solo con el salto final) no es una passphrase incorrecta: el motivo dice que está vacío.
        [Theory]
        [InlineData("")]
        [InlineData("\n")]
        [Trait("Categoria", "SoloLinux")]
        public void FicheroDeLaPassphraseVacio_ElMotivoDiceQueEstaVacio(string contenido)
        {
            // Arrange
            string ruta = Clave("ed25519", "OpenSSH", Frase);
            string fichero = FicheroFrase(contenido, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            using FabricaConexionSsh fabrica = Fabrica(fichero: fichero);

            // Act
            (IReadOnlyList<PrivateKeyFile> claves, List<string> motivos) = Cargar(fabrica, ruta);

            // Assert
            _ = claves.Should().BeEmpty();
            _ = motivos.Should().ContainSingle().Which.Should().Contain($"El fichero de la passphrase de las claves ({fichero}) está vacío").And.NotContain("incorrecta");
        }

        // Varias líneas: el motivo lo dice (no «incorrecta») y no muestra ninguna.
        [Theory]
        [InlineData("\n")]
        [InlineData("\r\n")]
        [Trait("Categoria", "SoloLinux")]
        public void FicheroDeLaPassphraseConVariasLineas_ElMotivoLoDice(string salto)
        {
            // Arrange
            string ruta = Clave("ed25519", "OpenSSH", Frase);
            string fichero = FicheroFrase($"{Frase}{salto}{FraseIncorrecta}{salto}", UnixFileMode.UserRead | UnixFileMode.UserWrite);
            using FabricaConexionSsh fabrica = Fabrica(fichero: fichero);

            // Act
            (IReadOnlyList<PrivateKeyFile> claves, List<string> motivos) = Cargar(fabrica, ruta);

            // Assert
            _ = claves.Should().BeEmpty();
            _ = motivos.Should().ContainSingle().Which.Should().Contain($"El fichero de la passphrase de las claves ({fichero}) tiene varias líneas").And.NotContain("incorrecta");
            SinRastroDeLaFrase(motivos);
        }

        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public void VariableYFicheroALaVez_SeRechazan()
        {
            // Arrange
            string ruta = Clave("ed25519", "OpenSSH", Frase);
            using FabricaConexionSsh fabrica = Fabrica(frase: Frase, fichero: FicheroFrase(Frase, UnixFileMode.UserRead));

            // Act
            (IReadOnlyList<PrivateKeyFile> claves, List<string> motivos) = Cargar(fabrica, ruta);

            // Assert
            _ = claves.Should().BeEmpty();
            _ = motivos.Should().ContainSingle().Which.Should().Contain("define solo una de NATIVE_SSH_PASSPHRASE o NATIVE_SSH_PASSPHRASE_FICHERO");
        }

        // Una clave sin cifrar no necesita la passphrase: el fichero (aunque no valga) ni se lee.
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public void ClaveSinCifrar_NoLeeLaPassphrase()
        {
            // Arrange
            string ruta = Clave("ed25519", "OpenSSH", "");
            using FabricaConexionSsh fabrica = Fabrica(fichero: Path.Combine(_directorio, "no-existe"));

            // Act
            (IReadOnlyList<PrivateKeyFile> claves, List<string> motivos) = Cargar(fabrica, ruta);

            // Assert
            _ = motivos.Should().BeEmpty();
            _ = claves.Should().ContainSingle();
        }

        // Una clave que no se pudo abrir no se queda fuera para siempre: al arreglar la passphrase, la siguiente conexión la
        // carga sin reiniciar native_ssh.
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public void ClaveQueNoSePudoAbrir_SeReintentaEnLaSiguienteCarga()
        {
            // Arrange
            string ruta = Clave("ed25519", "OpenSSH", Frase);
            string fichero = FicheroFrase(FraseIncorrecta, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            using FabricaConexionSsh fabrica = Fabrica(fichero: fichero);
            (IReadOnlyList<PrivateKeyFile> antes, _) = Cargar(fabrica, ruta);
            File.WriteAllText(fichero, Frase);
            // Mismo tamaño y escrito al momento: sin marcas de tiempo finas, la fecha podría no cambiar (una persona que
            // edita el fichero sí la cambia).
            File.SetLastWriteTimeUtc(fichero, DateTime.UtcNow.AddMinutes(1));

            // Act
            (IReadOnlyList<PrivateKeyFile> despues, List<string> motivos) = Cargar(fabrica, ruta);

            // Assert
            _ = antes.Should().BeEmpty();
            _ = motivos.Should().BeEmpty();
            _ = despues.Should().ContainSingle().Which.Should().NotBeNull();
        }

        private int AvisosDeClave() => _log.Entradas.Count(e => e.Nivel == LogLevel.Warning && e.Mensaje.StartsWith("No se pudo cargar la clave", StringComparison.Ordinal));

        // Una clave que no se pudo abrir no se reintenta (abrirla cuesta: bcrypt) mientras no cambien ni ella ni el fichero de
        // la passphrase: el motivo se repite en cada conexión y el aviso del log sale una sola vez.
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public void ClaveQueNoAbre_SinCambios_NoSeReintentaYAvisaUnaVez()
        {
            // Arrange
            string ruta = Clave("ed25519", "OpenSSH", Frase);
            using FabricaConexionSsh fabrica = Fabrica(fichero: FicheroFrase(FraseIncorrecta, UnixFileMode.UserRead | UnixFileMode.UserWrite));
            (_, List<string> primero) = Cargar(fabrica, ruta);

            // Act
            (IReadOnlyList<PrivateKeyFile> claves, List<string> segundo) = Cargar(fabrica, ruta);
            (_, List<string> tercero) = Cargar(fabrica, ruta);

            // Assert
            _ = claves.Should().BeEmpty();
            _ = primero.Should().ContainSingle().Which.Should().Contain("no la abre");
            _ = segundo.Should().Equal(primero);
            _ = tercero.Should().Equal(primero);
            _ = AvisosDeClave().Should().Be(1);
        }

        // Cambiar los permisos del fichero de la passphrase (chmod, sin tocar el contenido) también cuenta como un cambio.
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public void ClaveQueNoAbre_CambianLosPermisosDelFicheroDeLaPassphrase_SeReintenta()
        {
            // Arrange
            string ruta = Clave("ed25519", "OpenSSH", Frase);
            string fichero = FicheroFrase(FraseIncorrecta, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            using FabricaConexionSsh fabrica = Fabrica(fichero: fichero);
            _ = Cargar(fabrica, ruta);
            File.SetUnixFileMode(fichero, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

            // Act
            (_, List<string> motivos) = Cargar(fabrica, ruta);

            // Assert
            _ = motivos.Should().ContainSingle().Which.Should().Contain("tiene permisos 0644");
            _ = AvisosDeClave().Should().Be(2);
        }

        // Si cambia la clave (otro fichero en la misma ruta), se reintenta.
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public void ClaveQueNoAbre_CambiaLaClave_SeReintenta()
        {
            // Arrange
            string ruta = Clave("ed25519", "OpenSSH", FraseIncorrecta);
            using FabricaConexionSsh fabrica = Fabrica(frase: Frase);
            (IReadOnlyList<PrivateKeyFile> antes, _) = Cargar(fabrica, ruta);
            File.Move(Clave("ed25519", "OpenSSH", Frase), ruta, overwrite: true);

            // Act
            (IReadOnlyList<PrivateKeyFile> despues, List<string> motivos) = Cargar(fabrica, ruta);

            // Assert
            _ = antes.Should().BeEmpty();
            _ = motivos.Should().BeEmpty();
            _ = despues.Should().ContainSingle();
        }

        // Abrir una clave cifrada (lento: bcrypt) no retiene la carga de otras claves en otras conexiones.
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public async Task AbrirUnaClaveLenta_NoRetieneLaCargaDeOtras()
        {
            // Arrange
            string lenta = Path.Combine(_directorio, "lenta");
            _ = BashLocal.Ejecutar($"ssh-keygen -q -t ed25519 -a 128 -N '{Frase}' -f '{lenta}' -C lenta");
            string rapida = Clave("ed25519", "OpenSSH", "");
            // La rápida empieza cuando la lenta ya va a abrirse (su gancho), no tras una espera fija: con carga, la lenta podía no
            // haber empezado aún y la prueba no medía lo que dice.
            TaskCompletionSource abriendoLenta = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using FabricaConexionSsh fabrica = new(new OpcionesNativeSsh { Passphrase = Frase }, new VerificadorHostConocido([Path.Combine(_directorio, "known_hosts")]), new LoggerDe<FabricaConexionSsh>(_log))
            {
                AntesDeAbrirParaPruebas = ruta =>
                {
                    if (ruta == lenta)
                        _ = abriendoLenta.TrySetResult();
                }
            };
            System.Diagnostics.Stopwatch reloj = System.Diagnostics.Stopwatch.StartNew();
            Task<IReadOnlyList<PrivateKeyFile>> cargaLenta = Task.Run(() => Cargar(fabrica, lenta).Claves);
            await abriendoLenta.Task.WaitAsync(TimeSpan.FromSeconds(60));

            // Act
            System.Diagnostics.Stopwatch rapidaReloj = System.Diagnostics.Stopwatch.StartNew();
            IReadOnlyList<PrivateKeyFile> rapidas = await Task.Run(() => Cargar(fabrica, rapida).Claves);
            rapidaReloj.Stop();
            IReadOnlyList<PrivateKeyFile> lentas = await cargaLenta.WaitAsync(TimeSpan.FromSeconds(60));
            reloj.Stop();

            // Assert
            _ = rapidas.Should().ContainSingle();
            _ = lentas.Should().ContainSingle();
            _ = reloj.Elapsed.Should().BeGreaterThan(TimeSpan.FromSeconds(1), "la clave lenta debe tardar para que la prueba mida algo");
            _ = rapidaReloj.Elapsed.Should().BeLessThan(reloj.Elapsed / 2);
        }

        // Una clave abierta se guarda: la conexión siguiente no la reabre ni vuelve a leer la passphrase.
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public void ClaveAbierta_SeReutilizaSinVolverALeerLaPassphrase()
        {
            // Arrange
            string ruta = Clave("ed25519", "OpenSSH", Frase);
            string fichero = FicheroFrase(Frase, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            using FabricaConexionSsh fabrica = Fabrica(fichero: fichero);
            (IReadOnlyList<PrivateKeyFile> primera, _) = Cargar(fabrica, ruta);
            File.Delete(fichero);

            // Act
            (IReadOnlyList<PrivateKeyFile> segunda, List<string> motivos) = Cargar(fabrica, ruta);

            // Assert
            _ = motivos.Should().BeEmpty();
            _ = segunda.Should().ContainSingle().Which.Should().BeSameAs(primera.Single());
        }

        // Un fichero que no es una clave (y no dice ENCRYPTED) no se toma por cifrado: el motivo es el de SSH.NET.
        [Fact]
        public void FicheroQueNoEsUnaClave_ElMotivoNoHablaDePassphrase()
        {
            // Arrange
            string ruta = Path.Combine(_directorio, "no_es_clave");
            File.WriteAllText(ruta, "esto no es una clave privada\n");
            using FabricaConexionSsh fabrica = Fabrica();

            // Act
            (IReadOnlyList<PrivateKeyFile> claves, List<string> motivos) = Cargar(fabrica, ruta);

            // Assert
            _ = claves.Should().BeEmpty();
            _ = motivos.Should().ContainSingle().Which.Should().Contain($"La clave {ruta} no se pudo cargar").And.NotContain("passphrase");
        }

        // Un fichero que dice ENCRYPTED en la cabecera pero cuyo cuerpo no es una clave (dañado): SSH.NET lo rechaza sin decir
        // que falta la passphrase y por la cabecera no se distingue de una clave cifrada, así que el motivo no puede afirmar
        // solo que le falta la passphrase: lleva lo que dijo SSH.NET al abrirlo sin ella, que es la causa si está dañado.
        [Theory]
        [InlineData("-----BEGIN RSA PRIVATE KEY-----\nProc-Type: 4,ENCRYPTED\nDEK-Info: AES-128-CBC,00112233445566778899AABBCCDDEEFF\n\nno-es-base64@@@\n-----END RSA PRIVATE KEY-----\n")]
        [InlineData("-----BEGIN ENCRYPTED PRIVATE KEY-----\nno-es-base64@@@\n-----END ENCRYPTED PRIVATE KEY-----\n")]
        [Trait("Categoria", "SoloLinux")]
        public void ClaveConCabeceraCifradaYCuerpoDanado_SinPassphrase_ElMotivoLlevaElErrorDeSshNet(string contenido)
        {
            // Arrange
            string ruta = Path.Combine(_directorio, $"danada_{Guid.NewGuid():N}");
            File.WriteAllText(ruta, contenido);
            File.SetUnixFileMode(ruta, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            string errorSshNet = ErrorAlAbrirSinPassphrase(ruta);
            using FabricaConexionSsh fabrica = Fabrica();

            // Act
            (IReadOnlyList<PrivateKeyFile> claves, List<string> motivos) = Cargar(fabrica, ruta);

            // Assert
            _ = claves.Should().BeEmpty();
            _ = motivos.Should().ContainSingle().Which.Should().Contain("cifrada con passphrase").And.Contain("dañada").And.Contain(errorSshNet);
        }

        // Lo mismo con una passphrase configurada: el motivo no se queda en «es incorrecta»; dice también que puede estar dañada,
        // con el primer error de SSH.NET.
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public void ClaveConCabeceraCifradaYCuerpoDanado_ConPassphrase_ElMotivoDiceQuePuedeEstarDanada()
        {
            // Arrange
            string ruta = Path.Combine(_directorio, $"danada_{Guid.NewGuid():N}");
            File.WriteAllText(ruta, "-----BEGIN RSA PRIVATE KEY-----\nProc-Type: 4,ENCRYPTED\nDEK-Info: AES-128-CBC,00112233445566778899AABBCCDDEEFF\n\nno-es-base64@@@\n-----END RSA PRIVATE KEY-----\n");
            File.SetUnixFileMode(ruta, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            string errorSshNet = ErrorAlAbrirSinPassphrase(ruta);
            using FabricaConexionSsh fabrica = Fabrica(frase: Frase);

            // Act
            (IReadOnlyList<PrivateKeyFile> claves, List<string> motivos) = Cargar(fabrica, ruta);

            // Assert
            _ = claves.Should().BeEmpty();
            _ = motivos.Should().ContainSingle().Which.Should().Contain("la passphrase de NATIVE_SSH_PASSPHRASE no la abre").And.Contain("dañada").And.Contain(errorSshNet);
            SinRastroDeLaFrase(motivos);
        }

        private static string ErrorAlAbrirSinPassphrase(string ruta)
        {
            try
            {
                using PrivateKeyFile clave = new(ruta);
            }
            catch (Exception ex)
            {
                // La prueba necesita el texto exacto de SSH.NET para comprobar que llega al motivo.
                return ex.Message;
            }

            throw new InvalidOperationException($"SSH.NET abrió {ruta} sin passphrase: no está dañada.");
        }

        // La clave se comprueba (permisos) y después la abre SSH.NET por su ruta: si cambia entre medias (fecha, tamaño o
        // permisos), no se usa en esa conexión y la siguiente la vuelve a comprobar.
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public void ClaveQueCambiaEntreLaComprobacionYLaApertura_NoSeUsaEnEsaConexion()
        {
            // Arrange
            string ruta = Clave("ed25519", "OpenSSH", "");
            File.SetUnixFileMode(ruta, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            int cambios = 0;
            using FabricaConexionSsh fabrica = new(new OpcionesNativeSsh(), new VerificadorHostConocido([Path.Combine(_directorio, "known_hosts")]), new LoggerDe<FabricaConexionSsh>(_log))
            {
                AntesDeAbrirParaPruebas = r =>
                {
                    if (cambios++ == 0)
                        File.AppendAllText(r, "\n");
                }
            };

            // Act
            (IReadOnlyList<PrivateKeyFile> primera, List<string> motivosPrimera) = Cargar(fabrica, ruta);
            (IReadOnlyList<PrivateKeyFile> segunda, List<string> motivosSegunda) = Cargar(fabrica, ruta);

            // Assert
            _ = primera.Should().BeEmpty();
            _ = motivosPrimera.Should().ContainSingle().Which.Should().Contain($"La clave {ruta} no se pudo cargar").And.Contain("cambió mientras");
            _ = segunda.Should().ContainSingle();
            _ = motivosSegunda.Should().BeEmpty();
        }

        // Sin ninguna clave utilizable, el error de la conexión lleva el motivo de cada clave (no la passphrase).
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public async Task SinClavesUtilizables_ElErrorDeConexionLlevaElMotivoDeCadaClave()
        {
            // Arrange
            string cifrada = Clave("ed25519", "OpenSSH", Frase);
            string otra = Clave("rsa", "PEM", Frase);
            OpcionesNativeSsh opciones = new() { RutasIdentidad = [cifrada, otra], Passphrase = FraseIncorrecta };
            using FabricaConexionSsh fabrica = new(opciones, new VerificadorHostConocido([Path.Combine(_directorio, "known_hosts")]), new LoggerDe<FabricaConexionSsh>(_log));
            _ = DestinoSsh.TryParse("ana@127.0.0.1:1", "x", out DestinoSsh destino);

            // Act
            Func<Task> conectar = () => fabrica.ConectarAsync(destino, CancellationToken.None);

            // Assert
            NativeSshException error = (await conectar.Should().ThrowAsync<NativeSshException>()).Which;
            string mensaje = error.Message;
            _ = error.IsAntesDeLaRed.Should().BeTrue("no se ha tocado la red: no cuenta en el limitador");
            _ = mensaje.Should().Contain("No hay credenciales para ana@127.0.0.1:1").And.Contain(cifrada).And.Contain(otra)
                .And.Contain("la passphrase de NATIVE_SSH_PASSPHRASE no la abre").And.NotContain("no están soportadas");
            SinRastroDeLaFrase([mensaje]);
        }
        // Una clave con permisos abiertos (0644) es una clave que no se puede usar, y sin otra
        // credencial el error real de la conexión sale antes de tocar la red (IsAntesDeLaRed: no cuenta en el limitador) y
        // nombra el motivo. Hasta ahora solo se probaba con claves cifradas.
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public async Task ClaveConPermisosAbiertos_SinOtraCredencial_FallaAntesDeLaRed()
        {
            // Arrange
            string abierta = Clave("ed25519", "OpenSSH", "");
            File.SetUnixFileMode(abierta, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            OpcionesNativeSsh opciones = new() { RutasIdentidad = [abierta] };
            using FabricaConexionSsh fabrica = new(opciones, new VerificadorHostConocido([Path.Combine(_directorio, "known_hosts")]), new LoggerDe<FabricaConexionSsh>(_log));
            _ = DestinoSsh.TryParse("ana@127.0.0.1:1", "x", out DestinoSsh destino);

            // Act
            Func<Task> conectar = () => fabrica.ConectarAsync(destino, CancellationToken.None);

            // Assert
            NativeSshException error = (await conectar.Should().ThrowAsync<NativeSshException>()).Which;
            _ = error.IsAntesDeLaRed.Should().BeTrue("la clave se descarta por sus permisos antes de conectar: no se toca la red");
            _ = error.Message.Should().Contain("No hay credenciales para ana@127.0.0.1:1").And.Contain(abierta).And.Contain("chmod");
        }
    }

    // ILogger<T> sobre un LoggerPrueba.
    internal sealed class LoggerDe<T>(LoggerPrueba interno) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => interno.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => interno.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            interno.Log(logLevel, eventId, state, exception, formatter);
    }
}
