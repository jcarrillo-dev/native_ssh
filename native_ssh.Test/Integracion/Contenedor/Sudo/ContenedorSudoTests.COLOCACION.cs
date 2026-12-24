using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // La colocación de ssh_upload_file con una ruta relativa pasa por la misma puerta del shell que ssh_write_file (la
    // instantánea del directorio de la llamada): con el shell fuera del directorio y 'cd' desactivado, no coloca nada (antes
    // la colocación iba sin instantánea, saltaba la puerta y colocaba). Y con el directorio de partida borrado tras abrirse la
    // sesión, sin ssh_set_cwd, las transferencias relativas y un ssh_write_file grande (volcado) relativo fallan antes de mover
    // nada, con el error del directorio perdido (antes la subida mandaba el archivo entero y dejaba el temporal, y la bajada
    // decía que el archivo no existía).
    public sealed partial class ContenedorSudoTests
    {
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.CentOs)]
        public async Task SubidaRelativa_ConElShellFueraDelDirectorioYCdDesactivado_NoColocaComoLaEscritura(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            (HerramientasSsh h, string bandeja) = HerramientasTransferencia(entorno);
            string subidas = $"/var/tmp/native_ssh-{entorno.Servidor.Usuario}/subidas";
            string temporalesAntes = Temporales(entorno, subidas);
            try
            {
                string x = entorno.DirectorioUsuario;
                string otro = $"{x}_otro";
                _ = entorno.Root("mkdir -m 0755 \"$1\" && chown \"$2:$2\" \"$1\"", otro, entorno.Servidor.Usuario);
                await File.WriteAllBytesAsync(Path.Combine(bandeja, "send", "sub.bin"), Datos(1000));
                _ = (await h.FijarDirectorioAsync(entorno.Destino, x)).Directorio.Should().Be(x);
                ResultadoComando fuera = await h.EjecutarAsync(entorno.Destino, $"cd '{otro}' && enable -n cd; true", 30, 30).ComoComando();
                _ = fuera.Estado.Should().Be(EstadoPeticionEnum.Completado, fuera.Aviso);

                // Act
                Exception? escritura = await Record.ExceptionAsync(() => h.EscribirArchivoAsync(entorno.Destino, "esc.txt", "W\n"));
                Exception? subida = await Record.ExceptionAsync(async () => await FinAsync(h, await h.SubirArchivoAsync(entorno.Destino, "sub.bin", "sub.bin", esperarSegundos: 60).ComoComando()));
                string enX = entorno.Root("ls -A -- \"$1\"", x);
                string enOtro = entorno.Root("ls -A -- \"$1\"; rm -rf -- \"$1\"", otro);

                // Assert
                salida.WriteLine($"{distro}: escritura: {escritura?.Message}\nsubida: {subida?.Message}\nx: {enX}\notro: {enOtro}\ntemporales dejados: {string.Join(' ', TemporalesNuevos(entorno, subidas, temporalesAntes))}");
                _ = escritura.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("NO se ejecutó");
                _ = subida.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("La colocación de").And.Contain("NO se ejecutó");
                _ = enX.Should().BeEmpty();
                _ = enOtro.Should().BeEmpty();
            }
            finally
            {
                BorrarTemporalesNuevos(entorno, subidas, temporalesAntes);
                Directory.Delete(bandeja, recursive: true);
            }
        }

        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.CentOs)]
        public async Task TransferenciaRelativa_ConElDirectorioDePartidaBorrado_FallaAntesDeMoverNada(string distro)
        {
            // Arrange: el directorio de la cuenta, uno propio de la prueba (passwd), que se borra con la sesión abierta.
            await using Entorno entorno = Preparar(distro);
            string casa = $"{entorno.DirectorioUsuario}_casa";
            _ = entorno.Root("mkdir -m 0755 \"$1\" && chown \"$2:$2\" \"$1\"", casa, entorno.Servidor.Usuario);
            (HerramientasSsh h, string bandeja) = HerramientasTransferencia(entorno);
            string subidas = $"/var/tmp/native_ssh-{entorno.Servidor.Usuario}/subidas";
            string temporalesAntes = Temporales(entorno, subidas);
            try
            {
                await File.WriteAllBytesAsync(Path.Combine(bandeja, "send", "sub.bin"), Datos(1000));
                Exception? bajada = null;
                Exception? subida = null;
                string volcado = string.Empty;
                string parcialesAntes = string.Empty;
                string parcialesDespues = string.Empty;
                await ConHomeEnPasswdAsync(entorno, casa, async () =>
                {
                    ResultadoComando abierto = await h.EjecutarAsync(entorno.Destino, "pwd -P", 30, 30).ComoComando();
                    _ = abierto.Salida.Should().Be(casa + "\n", abierto.Aviso);
                    _ = entorno.Root("rm -rf -- \"$1\"", casa);
                    parcialesAntes = entorno.Root("ls -A /var/tmp | grep -c native_ssh || true").Trim();

                    // Act
                    bajada = await Record.ExceptionAsync(() => h.BajarArchivoAsync(entorno.Destino, "no_esta.bin", "baja.bin", esperarSegundos: 60));
                    subida = await Record.ExceptionAsync(() => h.SubirArchivoAsync(entorno.Destino, "sub.bin", "sub.bin", esperarSegundos: 60));
                    volcado = await IntentoVolcadoAsync(h, bandeja, entorno.Destino, "grande.txt", TrozoContenedor / 2);
                    parcialesDespues = entorno.Root("ls -A /var/tmp | grep -c native_ssh || true").Trim();
                });

                // Assert
                salida.WriteLine($"{distro}: bajada: {bajada?.Message}\nsubida: {subida?.Message}\nvolcado: {volcado}\nparciales: {parcialesAntes} -> {parcialesDespues}\ntemporales dejados: {string.Join(' ', TemporalesNuevos(entorno, subidas, temporalesAntes))}");
                _ = bajada.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("ya no existe").And.NotContain("no existe el archivo");
                _ = subida.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("ya no existe");
                _ = volcado.Should().StartWith("ERROR: ").And.Contain("ya no existe");
                _ = parcialesDespues.Should().Be(parcialesAntes, "no se sube nada antes de comprobar el directorio");
            }
            finally
            {
                BorrarTemporalesNuevos(entorno, subidas, temporalesAntes);
                Directory.Delete(bandeja, recursive: true);
                _ = entorno.Root("rm -rf -- \"$1\"", casa);
            }
        }
    }
}
