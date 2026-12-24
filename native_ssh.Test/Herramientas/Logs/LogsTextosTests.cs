using System.ComponentModel;
using System.Linq;
using System.Reflection;
using FluentAssertions;
using ModelContextProtocol.Server;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Herramientas.Logs
{
    // Los textos que mandaban los logs a otra vía la mandan a ssh_logs.
    public sealed class LogsTextosTests
    {
        private static string Descripcion(string herramienta) =>
            typeof(HerramientasSsh).GetMethods().Single(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name == herramienta).GetCustomAttribute<DescriptionAttribute>()!.Description;

        [Fact]
        public void SetReadonly_LosLogsVanASshLogs() =>
            Descripcion("ssh_set_readonly").Should().NotContain("se leen con ssh_read_file o ssh_search").And.Contain("los logs de systemd, pm2 y docker se leen con ssh_logs");

        // En solo lectura se rechazan podman y el docker que sea podman o del que no se pueda comprobar que no lo es: lo dicen
        // la descripción de ssh_logs y la de ssh_set_readonly, que además pide esperar su respuesta.
        [Fact]
        public void SoloLectura_ElDockerQueNoSePuedeComprobar_EnLasDescripciones()
        {
            _ = Descripcion("ssh_logs").Should().Contain("salvo la fuente podman (escribe en su almacén al consultarlo) y un docker que sea podman o del que no se pueda comprobar que no lo es, que allí se rechazan.");
            _ = Descripcion("ssh_set_readonly").Should().Contain("ni un docker que sea podman o del que no se pueda comprobar que no lo es, porque podman escribe al consultarlo")
                .And.Contain("actívalo antes de empezar y espera su respuesta antes de lanzar nada a ese destino: por stdio, lo que llega detrás en el mismo turno y cambia con el modo espera a que responda y, si no marca nada, falla sin enviar nada, pero lo que el cliente manda cuando ssh_set_readonly ya terminó cuenta como posterior aunque sea del mismo turno y se envía aunque no marcara nada; por HTTP no se ordena con las llamadas del mismo turno.");
        }

        [Fact]
        public void Instructions_LaSalidaGrandeDeLosLogsVaASshLogs()
        {
            _ = InstruccionesServidor.Texto.Should().NotContain("Salida grande o de tamaño desconocido (logs,").And.Contain("logs de un servicio (systemd, pm2, docker, podman): ssh_logs, también en solo lectura");
            _ = HerramientasSsh.Guia("salidas-grandes").Should().Contain("`ssh_logs` con `desde` y `filtro` o, si tienes herramientas locales, `guardarLocal=true`");
        }
    }
}
