using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // Al vencer el plazo de una lectura por canal exec, ningún proceso del script sigue vivo en el servidor. El 'timeout' de
    // GNU manda la señal a todo el grupo del script; el de busybox (Alpine) hace exec de la orden y su vigilante se la manda
    // solo a ese proceso: las subshells y los programas del script quedaban huérfanos (un 'grep' sobre una FIFO que nadie
    // abre, bloqueado para siempre) con la salida de errores del canal abierta, así que la herramienta no veía el fin del
    // canal y lo abandonaba («se abandona y su canal exec se cierra»). El programa del canal exec pone el script en su propio
    // grupo y, si 'timeout' sale por el plazo o por una señal, mata el grupo entero.
    public sealed partial class ContenedorSudoTests
    {
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Alpine)]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.CentOs)]
        public async Task BusquedaEnUnaFifoHastaElPlazo_NoQuedaNingunProcesoDelScript(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas(TimeSpan.FromSeconds(4));
            string fifo = $"{entorno.DirectorioUsuario}/fifo";
            _ = entorno.Servidor.ComoUsuario("mkfifo \"$1\"", fifo);
            try
            {
                // Act
                Exception? error = await Record.ExceptionAsync(() => h.BuscarAsync(entorno.Destino, "x", fifo));
                // Los procesos que leen la FIFO (su ruta está en su línea de órdenes), hasta 10 s después del error. El 'ps' de
                // busybox no admite -e (lista todos sin él); el de procps sí lo necesita. Si ninguno funciona, falla aquí.
                string vivos = entorno.Root("""
                    listar() { ps -e -o pid,args 2>/dev/null || ps -o pid,args; }
                    listar > /dev/null || exit 3
                    i=0
                    while [ $i -lt 20 ]; do
                      v=$(listar | grep -F -- "$1" | grep -v grep)
                      [ -z "$v" ] && break
                      sleep 0.5; i=$((i+1))
                    done
                    printf '%s' "$v"
                    """, fifo);

                // Assert
                salida.WriteLine(error?.Message ?? "(sin error)");
                salida.WriteLine($"vivos: {vivos}");
                _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("se detuvo en el servidor", "el canal termina: ningún huérfano retiene su salida de errores");
                _ = vivos.Should().BeEmpty();
            }
            finally
            {
                _ = entorno.Servidor.RootConCodigo("for p in $({ ps -e -o pid,args 2>/dev/null || ps -o pid,args; } | grep -F -- \"$1\" | grep -v grep | awk '{print $1}'); do kill -9 $p; done; true", fifo);
            }
        }
    }
}
