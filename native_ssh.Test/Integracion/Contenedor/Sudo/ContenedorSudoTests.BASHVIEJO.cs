using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // Las herramientas que van por canales exec, en las versiones de bash más antiguas que se miden: CentOS 7 (bash 4.2.46),
    // Rocky Linux 8 (4.4.20) y Ubuntu 20.04 (5.0.17). La 2.0.0 hacía todas estas en las tres (medido). El programa del canal
    // exec arranca con 'bash --posix -c' y hasta bash 5.0 el analizador en modo POSIX no admite la sustitución de procesos:
    // cualquier '>(…)' en la línea que bash analiza antes de 'set +o posix' hace fallar el programa entero, sin ejecutar nada.
    // ssh_set_cwd en un destino de solo lectura valida la ruta también por un canal exec, sin abrir el shell.
    // Todo se prepara con podman, sin el shell con terminal. La subida coloca el archivo por la cola del shell persistente, que
    // también abre con el bash 4.2 de CentOS 7: se mide en las tres.
    public sealed partial class ContenedorSudoTests
    {
        private const string CentOs7 = "centos7";
        private const string Rocky8 = "rocky8";
        private const string Ubuntu2004 = "ubuntu2004";

        public static TheoryData<string, string> BashViejoPorHerramienta()
        {
            TheoryData<string, string> datos = [];
            foreach (string distro in new[] { CentOs7, Rocky8, Ubuntu2004 })
                foreach (string herramienta in new[] { "ssh_read_file", "ssh_search", "ssh_find", "ssh_list_dir", "ssh_stat", "ssh_info", "ssh_logs", "subida", "bajada", "ssh_set_cwd_solo_lectura" })
                    datos.Add(distro, herramienta);
            return datos;
        }

        [TheoryContenedor]
        [MemberData(nameof(BashViejoPorHerramienta))]
        public async Task BashViejo_HerramientaPorCanalExec_Funciona(string distro, string herramienta)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            string directorio = entorno.DirectorioUsuario;
            string app = $"nsviejo{Guid.NewGuid():N}"[..20];
            _ = entorno.Servidor.ComoUsuario("cd \"$1\" && mkdir nsviejo_sub && printf 'linea-viejo\\n' > nsviejo_f.txt && mkdir -p ~/.pm2/logs && printf 'log-viejo-pm2-%s\\n' \"$2\" > ~/.pm2/logs/\"$2\"-out.log", directorio, app);
            (HerramientasSsh h, string bandeja) = HerramientasTransferencia(entorno);
            try
            {
                // Act + Assert
                switch (herramienta)
                {
                    case "ssh_read_file":
                        _ = (await h.LeerArchivoAsync(entorno.Destino, $"{directorio}/nsviejo_f.txt")).Should().Be("[Líneas 1-1 de 1]\nlinea-viejo\n");
                        break;
                    case "ssh_search":
                        _ = (await h.BuscarAsync(entorno.Destino, "linea-viejo", directorio)).Should().StartWith($"{directorio}/nsviejo_f.txt:1:linea-viejo\n");
                        break;
                    case "ssh_find":
                        _ = (await h.BuscarPorNombreAsync(entorno.Destino, "nsviejo_*", directorio)).Should().Be("nsviejo_f.txt");
                        break;
                    case "ssh_list_dir":
                        _ = (await h.ListarDirectoriosAsync(entorno.Destino, directorio)).Should().Be("nsviejo_sub");
                        break;
                    case "ssh_stat":
                        ResultadoMetadatos metadatos = await h.ConsultarMetadatosAsync(entorno.Destino, $"{directorio}/nsviejo_f.txt");
                        _ = metadatos.Existe.Should().BeTrue(metadatos.Error ?? metadatos.Mensaje);
                        _ = metadatos.TamanoBytes.Should().Be(12);
                        _ = metadatos.Tipo.Should().Be("archivo regular");
                        break;
                    case "ssh_info":
                        string info = await h.InformarHerramientaAsync(entorno.Destino, detalle: true);
                        salida.WriteLine(info);
                        _ = info.Should().Contain("ssh_search (recién comprobado, ");
                        break;
                    case "ssh_logs":
                        _ = (await h.LeerLogsAsync(entorno.Destino, "pm2", app)).Should().Contain($"log-viejo-pm2-{app}\n");
                        break;
                    case "subida":
                        await File.WriteAllTextAsync(Path.Combine(bandeja, "send", "sub.txt"), "subida-vieja\n");
                        ResultadoComando subida = await FinAsync(h, await h.SubirArchivoAsync(entorno.Destino, "sub.txt", $"{directorio}/sub.txt", esperarSegundos: 60).ComoComando());
                        _ = subida.Estado.Should().Be(EstadoPeticionEnum.Completado, subida.Salida);
                        _ = subida.Salida.Should().Contain("Vía exec");
                        _ = entorno.Servidor.ComoUsuario("cat \"$1\"", $"{directorio}/sub.txt").Should().Be("subida-vieja\n");
                        break;
                    case "bajada":
                        ResultadoComando bajada = await FinAsync(h, await h.BajarArchivoAsync(entorno.Destino, $"{directorio}/nsviejo_f.txt", "baj.txt", esperarSegundos: 60).ComoComando());
                        _ = bajada.Estado.Should().Be(EstadoPeticionEnum.Completado, bajada.Salida);
                        _ = (await File.ReadAllTextAsync(Path.Combine(bandeja, "recv", "baj.txt"))).Should().Be("linea-viejo\n");
                        break;
                    case "ssh_set_cwd_solo_lectura":
                        // En un destino de solo lectura, ssh_set_cwd valida la ruta por un canal exec (no abre el shell).
                        HerramientasSsh soloLectura = HerramientasSoloLectura(entorno, bandeja);
                        ResultadoDirectorioTrabajo fijado = await soloLectura.FijarDirectorioAsync(entorno.Destino, $"{directorio}/nsviejo_sub");
                        _ = fijado.Directorio.Should().Be($"{directorio}/nsviejo_sub", fijado.Mensaje);
                        _ = (await soloLectura.LeerArchivoAsync(entorno.Destino, "../nsviejo_f.txt")).Should().Be("[Líneas 1-1 de 1]\nlinea-viejo\n");
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(herramienta), herramienta, null);
                }
            }
            finally
            {
                _ = entorno.Servidor.ComoUsuario("rm -f ~/.pm2/logs/\"$1\"-out.log", app);
                Directory.Delete(bandeja, recursive: true);
            }
        }
    }
}
