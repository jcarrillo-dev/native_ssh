using System.Linq;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // Una señal con trampa que llega al bash de la colocación mientras compara los atributos del archivo con los del temporal. Con bash 5.2
    // (Debian y CentOS Stream), si la orden que compara lleva dos sustituciones, la señal se atiende mientras bash analiza la segunda: la
    // trampa no corre, la orden que coloca se abandona y el script sigue. Si después borraba lo subido (ssh_upload_file y un ssh_write_file
    // grande), salía con 0: la respuesta decía que el archivo se había escrito, con el contenido de antes. Con INT pasa siempre; con
    // TERM y HUP, según el instante.
    public sealed partial class ContenedorSudoTests
    {
        private const string ViejoSenal = "viejo uno\nviejo dos\n";
        private const string NuevoSenal = "nuevo uno\nnuevo dos\nnuevo tres\n";

        // Como root: un 'programa' falso en /usr/local/bin que, la primera vez que lo llaman con 'aguja' y un archivo de 'directorio', hace
        // 'accion' y sigue con el de verdad. $a es el bash del script: el más alto por encima de él que atrapa TERM (el lanzador y el shell de
        // la sesión no lo hacen; una subshell del script, sí, pero está por debajo).
        private static void PonerProgramaQueActuaUnaVez(Entorno entorno, string programa, string aguja, string directorio, string marca, string accion) =>
            _ = entorno.Root("printf '%s' \"$2\" | sed \"s|@REAL@|$(command -v \"$1\")|\" > /tmp/ns_falso.$$ && chmod 755 /tmp/ns_falso.$$ && mv /tmp/ns_falso.$$ \"/usr/local/bin/$1\"", programa, $$"""
                #!/bin/bash
                if [[ " $* " == *" {{aguja}} "* && " $* " == *"{{directorio}}"* ]] && mkdir -m 0777 "{{marca}}" 2>/dev/null; then
                  p=$PPID a=
                  while [ "$p" -gt 1 ]; do
                    [ "$(cat "/proc/$p/comm")" = bash ] && (( 0x$(awk '/^SigCgt/ { print $2 }' "/proc/$p/status") & 0x4000 )) && a=$p
                    p=$(awk '{ print $4 }' "/proc/$p/stat")
                  done
                  [ -n "$a" ] || exit 3
                  {{accion}}
                fi
                exec @REAL@ "$@"

                """.ReplaceLineEndings("\n"));

        private static void QuitarProgramaQueActuaUnaVez(Entorno entorno, string programa, string marca) =>
            _ = entorno.Servidor.RootConCodigo("rm -f -- \"/usr/local/bin/$1\"; [ ! -d \"$2\" ] || rmdir \"$2\"", programa, marca);

        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian, "ssh_upload_file", false, "getfattr")]
        [InlineData(ContenedorSudo.Debian, "ssh_upload_file", true, "getfattr")]
        [InlineData(ContenedorSudo.Debian, "ssh_upload_file", false, "stat")]
        [InlineData(ContenedorSudo.Debian, "ssh_write_file grande", false, "getfattr")]
        [InlineData(ContenedorSudo.Debian, "ssh_write_file grande", true, "stat")]
        [InlineData(ContenedorSudo.Debian, "ssh_write_file", false, "getfattr")]
        [InlineData(ContenedorSudo.Debian, "ssh_write_file", true, "stat")]
        [InlineData(ContenedorSudo.Debian, "ssh_replace_file_content", false, "stat")]
        [InlineData(ContenedorSudo.Debian, "ssh_replace_file_content", true, "getfattr")]
        [InlineData(ContenedorSudo.CentOs, "ssh_upload_file", false, "stat")]
        [InlineData(ContenedorSudo.CentOs, "ssh_write_file grande", false, "getfattr")]
        [InlineData(ContenedorSudo.CentOs, "ssh_replace_file_content", false, "getfattr")]
        public async Task Escritura_ConUnaSenalMientrasComparaLosAtributos_NoSeDaPorHecha(string distro, string herramienta, bool isSudo, string programa)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            (HerramientasSsh h, string bandeja) = HerramientasTransferencia(entorno);
            string subidas = $"/var/tmp/native_ssh-{entorno.Servidor.Usuario}/subidas";
            string temporalesAntes = Temporales(entorno, subidas);
            string directorio = isSudo ? entorno.DirectorioRoot : entorno.DirectorioUsuario;
            string archivo = $"{directorio}/datos.conf";
            string marca = $"/tmp/ns_senal_{Guid.NewGuid():N}";
            _ = entorno.Root("printf '%s' \"$2\" > \"$1\" && chown --reference=\"$3\" -- \"$1\"", archivo, ViejoSenal, directorio);
            await File.WriteAllTextAsync(Path.Combine(bandeja, "send", "datos.conf"), NuevoSenal);
            if (isSudo)
                await entorno.AutenticarSudoAsync(h);
            PonerProgramaQueActuaUnaVez(entorno, programa, programa == "stat" ? "%C" : "hex", directorio, marca, "kill -INT \"$a\"");
            try
            {
                // Act
                string texto = await TextoDeEscribirAsync(h, bandeja, entorno.Destino, herramienta, archivo, isSudo);
                bool isSenalEnviada = entorno.Servidor.RootConCodigo("[ -d \"$1\" ]", marca).Codigo == 0;
                string contenido = entorno.Root("cat -- \"$1\"", archivo);
                string[] nuevos = TemporalesNuevos(entorno, subidas, temporalesAntes);

                // Assert
                salida.WriteLine($"{texto}\ncontenido: {contenido}\nsubidas: {string.Join(' ', nuevos)}");
                _ = isSenalEnviada.Should().BeTrue("precondición: el programa falso mandó la señal");
                _ = contenido.Should().Be(ViejoSenal, "precondición: la señal llegó antes de colocar");
                _ = texto.Should().StartWith("ERROR").And.NotContainAny("correctamente", "con éxito", "Verificado en el servidor", "unexpected EOF");
                _ = nuevos.Should().HaveCount(texto.Contains("lo subido se conserva", StringComparison.OrdinalIgnoreCase) ? 1 : 0, "lo que dice de lo subido es lo que hay");
                _ = nuevos.Should().HaveCount(herramienta == "ssh_upload_file" ? 1 : 0, "sin colocar, lo subido sirve para reanudar");
            }
            finally
            {
                QuitarProgramaQueActuaUnaVez(entorno, programa, marca);
                BorrarTemporalesNuevos(entorno, subidas, temporalesAntes);
                Directory.Delete(bandeja, recursive: true);
            }
        }

        // El mensaje de la escritura en 'archivo' con esa herramienta; con «ERROR» delante si falló.
        private static async Task<string> TextoDeEscribirAsync(HerramientasSsh h, string bandeja, string destino, string herramienta, string archivo, bool isSudo)
        {
            if (herramienta == "ssh_write_file grande")
                return isSudo ? await VolcadoConSudoAsync(h, bandeja, destino, archivo, 400_000) : await IntentoVolcadoAsync(h, bandeja, destino, archivo, 400_000);

            // Una subida que acaba con error dentro de la espera lo lanza, como las demás.
            string mensaje = string.Empty;
            Exception? error = await Record.ExceptionAsync(async () => mensaje = herramienta switch
            {
                "ssh_upload_file" => (await FinAsync(h, await h.SubirArchivoAsync(destino, "datos.conf", archivo, overwrite: true, sudo: isSudo, esperarSegundos: 60).ComoComando())).Salida,
                "ssh_write_file" => (await h.EscribirArchivoAsync(destino, archivo, NuevoSenal, overwrite: true, sudo: isSudo)).Mensaje,
                _ => (await h.ReemplazarContenidoArchivoAsync(destino, archivo, "viejo uno", "nuevo uno", sudo: isSudo)).Mensaje
            });
            return error is null ? mensaje : $"ERROR {error.Message}";
        }

        // Lo mismo con el Ctrl+C de native_ssh: un ssh_cancel de la orden que coloca (la petición interna de la subida) mientras se comparan los
        // atributos. El error decía «Lo subido se conserva», y el script, que había seguido, ya lo había borrado.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.CentOs)]
        public async Task Subida_CanceladaMientrasComparaLosAtributos_LoSubidoSigueSiLoDice(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            (HerramientasSsh h, string bandeja) = HerramientasTransferencia(entorno);
            string subidas = $"/var/tmp/native_ssh-{entorno.Servidor.Usuario}/subidas";
            string temporalesAntes = Temporales(entorno, subidas);
            string archivo = $"{entorno.DirectorioUsuario}/datos.conf";
            string marca = $"/tmp/ns_senal_{Guid.NewGuid():N}";
            _ = entorno.Root("printf '%s' \"$2\" > \"$1\" && chown --reference=\"$3\" -- \"$1\"", archivo, ViejoSenal, entorno.DirectorioUsuario);
            await File.WriteAllTextAsync(Path.Combine(bandeja, "send", "datos.conf"), NuevoSenal);
            PonerProgramaQueActuaUnaVez(entorno, "getfattr", "hex", entorno.DirectorioUsuario, marca, "exec sleep 60");
            try
            {
                // Act
                ResultadoComando enCurso = await h.SubirArchivoAsync(entorno.Destino, "datos.conf", archivo, overwrite: true, esperarSegundos: 0).ComoComando();
                await EsperasPrueba.EsperarHastaAsync(() => entorno.Servidor.RootConCodigo("[ -d \"$1\" ]", marca).Codigo == 0, TimeSpan.FromSeconds(30));
                Peticion colocacion = entorno.Gestor.ListarPeticiones().Single(p => p.HerramientaEscritura == "ssh_upload_file" && p.Estado == EstadoPeticionEnum.Ejecutando && p.IdTexto != enCurso.Id);
                _ = await h.CancelarAsync(colocacion.IdTexto);
                ResultadoComando fin = await FinAsync(h, enCurso);
                string contenido = entorno.Root("cat -- \"$1\"", archivo);
                string[] nuevos = TemporalesNuevos(entorno, subidas, temporalesAntes);

                // Assert
                salida.WriteLine($"{fin.Estado}: {fin.Salida}\ncontenido: {contenido}\nsubidas: {string.Join(' ', nuevos)}");
                _ = contenido.Should().Be(ViejoSenal);
                _ = fin.Salida.Should().Contain($"No se llegó a modificar '{archivo}'.").And.ContainEquivalentOf("lo subido se conserva");
                _ = nuevos.Should().ContainSingle("lo dice la respuesta");
            }
            finally
            {
                QuitarProgramaQueActuaUnaVez(entorno, "getfattr", marca);
                BorrarTemporalesNuevos(entorno, subidas, temporalesAntes);
                Directory.Delete(bandeja, recursive: true);
            }
        }
    }
}
