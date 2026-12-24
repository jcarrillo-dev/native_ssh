using System.Linq;
using System.Text.RegularExpressions;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Herramientas;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // Un archivo nuevo donde no se pueden crear enlaces duros se crea copiando el contenido, y con el disco lleno solo cabe una parte. Lleno de
    // verdad: es el /dev/shm del contenedor (64 MiB), donde la prueba deja sitio para el temporal y para la mitad de la copia. El error
    // era solo el de cat, sin decir que quedaba un archivo a medias.
    public sealed partial class ContenedorSudoTests
    {
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian, false)]
        [InlineData(ContenedorSudo.Debian, true)]
        [InlineData(ContenedorSudo.Alpine, false)]
        [InlineData(CentOs7, false)]
        public async Task ArchivoNuevo_CopiadoConElDiscoLleno_DiceQuePuedeEstarAMedias(string distro, bool isSubida)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            (HerramientasSsh h, string bandeja) = HerramientasTransferencia(entorno);
            string subidas = $"/var/tmp/native_ssh-{entorno.Servidor.Usuario}/subidas";
            string temporalesAntes = Temporales(entorno, subidas);
            string directorio = $"/dev/shm/ns_lleno_{Guid.NewGuid():N}";
            string archivo = $"{directorio}/nuevo.txt";
            string contenido = string.Concat(Enumerable.Repeat("0123456789abcde\n", 4096));
            await File.WriteAllTextAsync(Path.Combine(bandeja, "send", "nuevo.txt"), contenido);
            // Ahí 'ln' falla, como donde no hay enlaces duros o una política no deja crearlos.
            _ = entorno.Root("printf '#!/bin/sh\\ncase \" $* \" in *\" %s/\"*) exit 1 ;; esac\\nexec %s \"$@\"\\n' \"$1\" \"$(command -v ln)\" > /tmp/ns_falso.$$ && chmod 755 /tmp/ns_falso.$$ && mv /tmp/ns_falso.$$ /usr/local/bin/ln", directorio);
            try
            {
                string libre = entorno.Servidor.ComoUsuario("mkdir -- \"$1\" && n=$(df -Pk /dev/shm | awk 'NR == 2 { print $4 }') && head -c \"$(( (n - 96) * 1024 ))\" /dev/zero > \"$1/relleno\" && df -Pk /dev/shm | awk 'NR == 2 { print $4 }'", directorio);

                // Act
                Exception? error = await Record.ExceptionAsync(async () => _ = isSubida
                    ? (await FinAsync(h, await h.SubirArchivoAsync(entorno.Destino, "nuevo.txt", archivo, esperarSegundos: 60).ComoComando())).Salida
                    : (await h.EscribirArchivoAsync(entorno.Destino, archivo, contenido)).Mensaje);
                string quedo = entorno.Servidor.ComoUsuario("cat -- \"$1\"", archivo);
                string restos = entorno.Servidor.ComoUsuario("ls -A -- \"$1\"", directorio);

                // Assert
                salida.WriteLine($"{error?.Message}\nlibre: {libre.Trim()} KiB; quedó: {quedo.Length} de {contenido.Length}\nen el directorio: {restos}");
                using AssertionScope condiciones = new();
                _ = libre.Trim().Should().Be("96", "precondición: caben el temporal y la mitad de la copia");
                _ = quedo.Length.Should().BeInRange(1, contenido.Length - 1, "precondición: solo cupo una parte");
                _ = contenido.Should().StartWith(quedo);
                _ = restos.Should().Be("nuevo.txt\nrelleno\n");
                _ = error!.Message.Should().MatchRegex($@"La escritura en '{Regex.Escape(archivo)}' terminó con el código 1 \(petición [0-9a-f]{{32}}\)\. '{Regex.Escape(archivo)}', que no existía, puede haber quedado creado con solo una parte del contenido nuevo\. Compruébalo con ssh_stat o ssh_read_file antes de repetirla\. Salida del script: .*No space left on device");
                _ = error.Message.Contains("Lo subido se conserva").Should().Be(isSubida);
            }
            finally
            {
                _ = entorno.Root("rm -f -- /usr/local/bin/ln \"$1\"/nuevo.txt \"$1\"/relleno; rmdir -- \"$1\"", directorio);
                BorrarTemporalesNuevos(entorno, subidas, temporalesAntes);
                Directory.Delete(bandeja, recursive: true);
            }
        }
    }
}
