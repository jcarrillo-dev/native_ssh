using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // Una subida cortada (ssh_cancel o su plazo) cuando su preparación ya creó el temporal pero aún no dio su resultado: un
    // 'chmod' falso en /usr/local/bin se queda parado solo con el temporal. Antes respondía «No se llegó a crear nada en el
    // servidor» con el temporal allí; ahora dice que no pudo comprobarlo y dónde estaría.
    public sealed partial class ContenedorSudoTests
    {
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian, true)]
        [InlineData(ContenedorSudo.Debian, false)]
        public async Task SubidaCortadaEnLaPreparacion_NoDiceQueNoSeCreoNada(string distro, bool isCancelada)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            (HerramientasSsh h, string bandeja) = HerramientasTransferencia(entorno, canales: 1);
            string subidas = $"/var/tmp/native_ssh-{entorno.Servidor.Usuario}/subidas";
            await File.WriteAllBytesAsync(Path.Combine(bandeja, "send", "subir.bin"), Datos(1000));
            _ = entorno.Root("printf '#!/bin/sh\\nfor a in \"$@\"; do case $a in *.parcial) sleep 40 ;; esac; done\\nexec /bin/chmod \"$@\"\\n' > /usr/local/bin/chmod && /bin/chmod 755 /usr/local/bin/chmod");
            try
            {
                // Act
                ResultadoComando enCurso = await h.SubirArchivoAsync(entorno.Destino, "subir.bin", $"{entorno.DirectorioUsuario}/subido.bin", timeoutSegundos: isCancelada ? 1800 : 8, esperarSegundos: 0).ComoComando();
                await EsperasPrueba.EsperarHastaAsync(() => entorno.Root("ls -A \"$1\" 2>/dev/null; true", subidas).Contains(".parcial", StringComparison.Ordinal), TimeSpan.FromSeconds(30));
                ResultadoComando fin = isCancelada
                    ? await FinAsync(h, await h.CancelarAsync(enCurso.Id).ComoComando())
                    : await FinAsync(h, enCurso);
                string restos = entorno.Root("ls -A \"$1\" 2>/dev/null; true", subidas);

                // Assert
                string texto = $"{fin.Salida}\n{fin.Aviso}";
                salida.WriteLine($"{fin.Estado}: {texto}\nrestos: {restos}");
                _ = restos.Should().EndWith(".parcial\n", "la preparación creó el temporal");
                _ = texto.Should().NotContain("No se llegó a crear nada").And.Contain("No se pudo comprobar si la preparación llegó a crear el temporal").And.Contain(restos.Trim());
            }
            finally
            {
                _ = entorno.Servidor.RootConCodigo("rm -f /usr/local/bin/chmod; rm -rf -- \"$1\"", subidas);
                Directory.Delete(bandeja, recursive: true);
            }
        }
    }
}
