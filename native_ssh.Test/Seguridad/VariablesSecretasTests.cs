using System.Linq;
using System.Runtime.Versioning;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Seguridad;
using NativeSsh.Ssh;
using NativeSsh.Test.Ssh;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Seguridad
{
    // Las variables secretas de native_ssh se reconocen sin distinguir mayúsculas (OrdinalIgnoreCase): en Windows el entorno
    // del proceso no distingue mayúsculas y Environment.GetEnvironmentVariable("native_ssh_password") devolvería el secreto.
    [Collection(ColeccionEntornoProceso.Nombre)]
    public sealed class VariablesSecretasTests : IDisposable
    {
        private static readonly string[] VariantesEntorno = ["native_ssh_password", "Native_Ssh_Passphrase", "native_ssh_token_http"];
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_vsec_{Guid.NewGuid():N}")).FullName;
        private readonly Dictionary<string, string?> _anteriores = VariantesEntorno.ToDictionary(v => v, Environment.GetEnvironmentVariable);

        public void Dispose()
        {
            foreach ((string variable, string? valor) in _anteriores)
                Environment.SetEnvironmentVariable(variable, valor);
            Directory.Delete(_directorio, recursive: true);
        }

        [Theory]
        [InlineData("NATIVE_SSH_PASSWORD", true)]
        [InlineData("native_ssh_password", true)]
        [InlineData("Native_Ssh_Password", true)]
        [InlineData("NATIVE_SSH_PASSPHRASE", true)]
        [InlineData("native_ssh_passphrase", true)]
        [InlineData("Native_Ssh_Passphrase", true)]
        [InlineData("NATIVE_SSH_TOKEN_HTTP", true)]
        [InlineData("native_ssh_token_http", true)]
        [InlineData("nAtIvE_sSh_ToKeN_hTtP", true)]
        [InlineData("NATIVE_SSH_BANDEJA", false)]
        [InlineData("native_ssh_bandeja", false)]
        [InlineData("PATH", false)]
        [InlineData("", false)]
        public void IsSecreta_ComparaConOrdinalIgnoreCase(string nombre, bool esperado) =>
            _ = VariablesSecretas.IsSecreta(nombre).Should().Be(esperado);

        [SupportedOSPlatform("linux")]
        [Theory]
        [Trait("Categoria", "SoloLinux")]
        [InlineData("native_ssh_password", "/nada/${{{0}}}")]
        [InlineData("Native_Ssh_Passphrase", "${{{0}}}")]
        [InlineData("native_ssh_token_http", "~/${{{0}}}/id")]
        public void IdentityFileConVariableSecretaEnOtraCapitalizacion_ComoNoDefinidaYSinSuValor(string variable, string formato)
        {
            // Arrange
            const string Canario = "Canario-secreto-mayusculas-p2";
            string identityFile = string.Format(System.Globalization.CultureInfo.InvariantCulture, formato, variable);
            string configuracion = Path.Combine(_directorio, "config");
            File.WriteAllText(configuracion, $"Host web\n  HostName 127.0.0.1\n  IdentityFile {identityFile}\n");
            Environment.SetEnvironmentVariable(variable, Canario);
            using LoggerPrueba log = new();
            ResolutorConfiguracionSsh resolutor = new(new OpcionesNativeSsh { ConfiguracionSsh = configuracion }, new LoggerDe<ResolutorConfiguracionSsh>(log));
            _ = DestinoSsh.TryParse("web", "ana", out DestinoSsh destino);

            // Act
            Action resolver = () => resolutor.Resolver(destino, false, false);

            // Assert
            _ = resolver.Should().Throw<NativeSshException>().Which.Message
                .Should().Contain($"${{{variable}}}, que no está definida para la configuración de ssh (es un secreto de native_ssh")
                .And.NotContain(Canario);
            _ = log.Entradas.Should().NotContain(e => e.Mensaje.Contains(Canario, StringComparison.Ordinal));
        }
    }
}
