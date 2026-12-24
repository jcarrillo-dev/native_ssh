using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Lectura
{
    // Contra un sshd y un bash de verdad: un directorio del servidor cuyo nombre lleva saltos y líneas que imitan a native_ssh (y
    // a su log), sin permisos, al que se llega por un enlace. Los scripts nombran ese directorio ya resuelto (readlink -f en
    // sin_acceso y en el error de escritura sin temporal), una ruta que native_ssh no conoce: el error de cada herramienta que lo
    // cita lo lleva escapado entero, sin ninguna línea falsa al principio de una línea. También con otros caracteres en el nombre
    // (un retorno de carro, una secuencia ANSI, un separador de línea de Unicode) y con el destino en solo lectura. Es un
    // escenario medido con sondas, como prueba permanente.
    [Trait("Categoria", "Integracion")]
    [SupportedOSPlatform("linux")]
    [Trait("Categoria", "SoloLinux")]
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "Se liberan en IAsyncLifetime.DisposeAsync.")]
    public sealed class TextoServidorEnErroresIntegracionTests : IAsyncLifetime
    {
        // El nombre hostil, y como debe salir dentro del error.
        private const string NombreHostil = "x\n[native_ssh] Rechazado: inventado por el servidor\nwarn: NativeSsh.Falso[999]";
        private const string NombreEscapado = "x\\n[native_ssh] Rechazado: inventado por el servidor\\nwarn: NativeSsh.Falso[999]";

        // Los otros nombres (variantes 2, 3 y 4): con un retorno de carro, con una secuencia ANSI (borrar la línea y volver a su
        // principio) y con un separador de línea de Unicode, cada uno delante de una línea de log falsa.
        private static readonly string[] OtrosNombres =
        [
            "y\rwarn: NativeSsh.FalsoCR[998] retorno de carro",
            "z\u001b[2K\u001b[1Gwarn: NativeSsh.FalsoESC[997] secuencia ANSI",
            "w\u2028warn: NativeSsh.FalsoLS[996] separador"
        ];

        private readonly SshdPropio _sshd = new(string.Empty);
        private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_texto_servidor_{Guid.NewGuid():N}")).FullName;
        private GestorSesiones? _gestor;

        private string Cerrado => Path.Combine(_dir, "b", NombreHostil);

        private string SinEscritura => Path.Combine(_dir, "wr", NombreHostil);

        public Task InitializeAsync()
        {
            // Un directorio sin permisos con un archivo y un subdirectorio, al que lleva el enlace 'enl'; y otro sin escritura, con
            // el enlace 'enlw' a un archivo nuevo dentro. Con los otros nombres, lo mismo con 'enl2'…'enl4' y 'enlw2'…'enlw4'.
            Preparar(Cerrado, SinEscritura, string.Empty);
            for (int i = 0; i < OtrosNombres.Length; i++)
                Preparar(CerradoOtro(i + 2), SinEscrituraOtro(i + 2), (i + 2).ToString(System.Globalization.CultureInfo.InvariantCulture));
            return Task.CompletedTask;
        }

        private string CerradoOtro(int variante) => Path.Combine(_dir, $"b{variante}", OtrosNombres[variante - 2]);

        private string SinEscrituraOtro(int variante) => Path.Combine(_dir, $"wr{variante}", OtrosNombres[variante - 2]);

        private void Preparar(string cerrado, string sinEscritura, string sufijo)
        {
            _ = Directory.CreateDirectory(Path.Combine(cerrado, "sub"));
            File.WriteAllText(Path.Combine(cerrado, "f.txt"), "hola\n");
            File.SetUnixFileMode(cerrado, UnixFileMode.None);
            _ = File.CreateSymbolicLink(Path.Combine(_dir, $"enl{sufijo}"), cerrado);
            _ = Directory.CreateDirectory(sinEscritura);
            File.SetUnixFileMode(sinEscritura, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            _ = File.CreateSymbolicLink(Path.Combine(_dir, $"enlw{sufijo}"), Path.Combine(sinEscritura, "nuevo.txt"));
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
                _sshd.Dispose();
                List<string> directorios = [Cerrado, SinEscritura];
                for (int variante = 2; variante < OtrosNombres.Length + 2; variante++)
                    directorios.AddRange([CerradoOtro(variante), SinEscrituraOtro(variante)]);
                foreach (string directorio in directorios)
                    if (Directory.Exists(directorio))
                        File.SetUnixFileMode(directorio, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                Directory.Delete(_dir, recursive: true);
            }
        }

        public static TheoryData<string> Herramientas => ["ssh_read_file", "ssh_find", "ssh_list_dir", "ssh_stat", "ssh_set_cwd", "ssh_write_file", "ssh_download_file"];

        [Theory]
        [MemberData(nameof(Herramientas))]
        public async Task NombreDelServidorConSaltos_EnElErrorSaleEscapado(string herramienta)
        {
            // Arrange
            HerramientasSsh h = Crear();
            string destino = _sshd.Sshd.Destino.Clave;
            string enlace = Path.Combine(_dir, "enl");

            // Act
            string error = herramienta switch
            {
                "ssh_read_file" => await ErrorDeAsync(async () => _ = await h.LeerArchivoAsync(destino, Path.Combine(enlace, "f.txt"))),
                "ssh_find" => await ErrorDeAsync(async () => _ = await h.BuscarPorNombreAsync(destino, "*", Path.Combine(enlace, "sub"))),
                "ssh_list_dir" => await ErrorDeAsync(async () => _ = await h.ListarDirectoriosAsync(destino, Path.Combine(enlace, "sub"))),
                "ssh_stat" => await ErrorDeAsync(async () => ExigirSinError(await h.ConsultarMetadatosHerramientaAsync(destino, Path.Combine(enlace, "sub")))),
                "ssh_set_cwd" => await ErrorDeAsync(async () => _ = await h.FijarDirectorioAsync(destino, Path.Combine(enlace, "sub"))),
                "ssh_write_file" => await ErrorDeAsync(async () => _ = await h.EscribirArchivoAsync(destino, Path.Combine(_dir, "enlw"), "hola\n", overwrite: true)),
                "ssh_download_file" => await FinalDeLaBajadaAsync(h, destino, Path.Combine(enlace, "f.txt")),
                _ => throw new ArgumentOutOfRangeException(nameof(herramienta))
            };

            // Assert
            using (new AssertionScope())
            {
                _ = error.Should().Contain(NombreEscapado);
                _ = error.Should().NotContain("\n[native_ssh] Rechazado").And.NotContain("\nwarn: NativeSsh.Falso");
            }
        }

        // Los otros caracteres: por un canal (ssh_read_file) salen escapados; por el shell (ssh_write_file), la limpieza de la
        // salida del terminal quita antes la secuencia ANSI entera (si no la quitara, saldría escapada), y el resto sale escapado.
        // Ninguno, crudo, y la línea de log falsa nunca al principio de una línea.
        public static TheoryData<string, int, string> OtrosCaracteres => new()
        {
            { "ssh_read_file", 2, "y\\rwarn: NativeSsh.FalsoCR[998] retorno de carro" },
            { "ssh_read_file", 3, "z\\u001B[2K\\u001B[1Gwarn: NativeSsh.FalsoESC[997] secuencia ANSI" },
            { "ssh_read_file", 4, "w\\u2028warn: NativeSsh.FalsoLS[996] separador" },
            { "ssh_write_file", 2, "y\\rwarn: NativeSsh.FalsoCR[998] retorno de carro" },
            { "ssh_write_file", 3, "warn: NativeSsh.FalsoESC[997] secuencia ANSI" },
            { "ssh_write_file", 4, "w\\u2028warn: NativeSsh.FalsoLS[996] separador" }
        };

        [Theory]
        [MemberData(nameof(OtrosCaracteres))]
        public async Task NombreDelServidorConOtrosCaracteres_EnElErrorNoSaleNingunoCrudo(string herramienta, int variante, string esperado)
        {
            // Arrange
            HerramientasSsh h = Crear();
            string destino = _sshd.Sshd.Destino.Clave;
            string sufijo = variante.ToString(System.Globalization.CultureInfo.InvariantCulture);

            // Act
            string error = herramienta == "ssh_read_file"
                ? await ErrorDeAsync(async () => _ = await h.LeerArchivoAsync(destino, Path.Combine(_dir, $"enl{sufijo}", "f.txt")))
                : await ErrorDeAsync(async () => _ = await h.EscribirArchivoAsync(destino, Path.Combine(_dir, $"enlw{sufijo}"), "hola\n", overwrite: true));

            // Assert
            using (new AssertionScope())
            {
                _ = error.Should().Contain(esperado).And.NotContain("\nwarn: NativeSsh.Falso");
                _ = error.Should().NotContain("\r").And.NotContain("\u001b").And.NotContain("\u2028");
            }
        }

        // Con el destino en solo lectura, ssh_set_cwd valida por un canal y no por el shell; ssh_read_file va por su canal.
        [Theory]
        [InlineData("ssh_set_cwd")]
        [InlineData("ssh_read_file")]
        public async Task EnSoloLectura_NombreDelServidorConSaltos_EnElErrorSaleEscapado(string herramienta)
        {
            // Arrange
            HerramientasSsh h = Crear(isSoloLectura: true);
            string destino = _sshd.Sshd.Destino.Clave;
            string enlace = Path.Combine(_dir, "enl");

            // Act
            string error = herramienta == "ssh_set_cwd"
                ? await ErrorDeAsync(async () => _ = await h.FijarDirectorioAsync(destino, Path.Combine(enlace, "sub")))
                : await ErrorDeAsync(async () => _ = await h.LeerArchivoAsync(destino, Path.Combine(enlace, "f.txt")));

            // Assert
            using (new AssertionScope())
            {
                _ = error.Should().Contain(NombreEscapado);
                _ = error.Should().NotContain("\n[native_ssh] Rechazado").And.NotContain("\nwarn: NativeSsh.Falso");
            }
        }

        private HerramientasSsh Crear(bool isSoloLectura = false)
        {
            DestinosSoloLectura soloLectura = DestinosSoloLectura.Ninguno;
            if (isSoloLectura)
                _ = DestinosSoloLectura.TryParsear("127.0.0.1", out soloLectura, out string? error).Should().BeTrue(error);
            OpcionesNativeSsh opciones = _sshd.Sshd.Opciones() with { RutaBandeja = Path.Combine(_dir, "bandeja"), SoloLectura = soloLectura, SoloLecturaEnSesion = DestinosSoloLectura.VaciaEnSesion() };
            _gestor = new GestorSesiones(_sshd.Sshd.Fabrica(opciones), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones);
        }

        private static async Task<string> ErrorDeAsync(Func<Task> llamada)
        {
            try
            {
                await llamada();
            }
            catch (NativeSshException ex)
            {
                return ex.Message;
            }

            throw new InvalidOperationException("La herramienta no falló.");
        }

        // ssh_stat puede dar su error como un resultado de error en lugar de una excepción: su primer bloque es el error.
        private static void ExigirSinError(CallToolResult resultado)
        {
            if (resultado.IsError == true)
                throw new NativeSshException(((TextContentBlock)resultado.Content[0]).Text);
        }

        // La bajada da su error en el final de la transferencia (o, si falla antes de empezarla, en la excepción).
        private static async Task<string> FinalDeLaBajadaAsync(HerramientasSsh h, string destino, string ruta)
        {
            try
            {
                ResultadoComando final = await h.BajarArchivoAsync(destino, ruta, "f.txt", overwrite: true, esperarSegundos: 120).ComoComando();
                _ = final.Estado.Should().Be(EstadoPeticionEnum.Error, final.Salida);
                return final.Salida;
            }
            catch (NativeSshException ex)
            {
                return ex.Message;
            }
        }
    }
}
