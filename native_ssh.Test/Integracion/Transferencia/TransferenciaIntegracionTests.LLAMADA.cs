using FluentAssertions;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Integracion.Transferencia
{
    public abstract partial class TransferenciaIntegracionTests
    {
        // Con ruta relativa, la transferencia espera a un ssh_set_cwd en curso con la sesión de la llamada ya fijada: si
        // ssh_disconnect la cierra durante la espera, no sigue en una sesión nueva (en $HOME, otro archivo): error sin
        // registrar la transferencia ni dejar sesión. La subida no llega a preparar nada (si llegara, el gancho la corta antes
        // de tocar el servidor).
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task RutaRelativa_DisconnectMientrasEsperaUnSetCwd_NoSigueEnOtraSesion(bool isSubida)
        {
            // Arrange
            string nombre = $"llamada_{Guid.NewGuid():N}.bin";
            _ = EnEnvio(nombre, Aleatorio(13));
            await File.WriteAllBytesAsync(Remoto(nombre), Aleatorio(13));
            int preparadas = 0;
            HerramientasSsh h = new(_gestor, Opciones)
            {
                AntesDePrepararSubidaPrueba = () =>
                {
                    _ = Interlocked.Increment(ref preparadas);
                    throw new InvalidOperationException("la subida siguió en otra sesión");
                }
            };
            _ = (await h.FijarDirectorioAsync(Destino, Path.Combine(Directorio, "remoto"))).Directorio.Should().NotBeNull();

            // Act
            Task<CallToolResult> llamada;
            using (_gestor.CambiosDirectorio.Iniciar(_gestor.ParsearDestino(Destino).ClaveSesion))
            {
                llamada = isSubida
                    ? h.SubirArchivoAsync(Destino, nombre, nombre, overwrite: true, sudo: false, timeoutSegundos: 60, esperarSegundos: 30)
                    : h.BajarArchivoAsync(Destino, nombre, nombre, overwrite: true, timeoutSegundos: 60, esperarSegundos: 30);
                _ = llamada.IsCompleted.Should().BeFalse("espera al ssh_set_cwd en curso");
                _ = await h.DesconectarAsync(Destino);
            }

            // Assert
            _ = await FluentActions.Awaiting(() => llamada.WaitAsync(TimeSpan.FromSeconds(60))).Should().ThrowAsync<NativeSshException>();
            _ = _gestor.ListarSesiones().Should().BeEmpty("no se abre otra sesión tras ssh_disconnect");
            _ = Volatile.Read(ref preparadas).Should().Be(0);
            _ = _gestor.ListarPeticiones().Should().NotContain(p => p.Transferencia != null, "la transferencia no se registra");
        }
    }
}
