using System.Linq;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // Un ~/.bashrc con 'exec 2> >(tee -a …)': stderr va a un 'tee' que lo repite en stdout cuando quiere, también después de la
    // marca de stdout. La marca de stderr llegaba por stdout tras la de stdout y ssh_find/ssh_list_dir daban éxito con ella
    // pegada al primer nombre (intermitente: carrera del 'tee'). Ahora, con la marca de
    // stderr en stdout, el resultado es un error con esa causa; sin ella (el 'tee' llegó tarde), el resultado exacto. Nunca
    // otra cosa, en varias pasadas.
    public sealed partial class ContenedorSudoTests
    {
        private const int PasadasPerfilTee = 10;

        [TheoryContenedor]
        [InlineData(ContenedorSudo.CentOs, "exec 2> >(tee -a /tmp/ns_log_$$)")]
        [InlineData(ContenedorSudo.Debian, "exec 2> >(tee -a /tmp/ns_log_$$)")]
        [InlineData(ContenedorSudo.Ubi, "exec 2> >(tee -a /tmp/ns_log_$$)")]
        [InlineData(ContenedorSudo.Debian, "exec 2> >(tee /dev/stderr)")]
        [InlineData(ContenedorSudo.CentOs, "exec 2> >(tee /dev/stderr)")]
        [InlineData(ContenedorSudo.Ubi, "exec 2> >(tee /dev/stderr)")]
        public async Task PerfilQueRepiteLosErroresEnLaSalida_NuncaDaUnResultadoFalso(string distro, string linea)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            (HerramientasSsh h, string bandeja) = HerramientasTransferencia(entorno, canales: 1);
            string directorio = entorno.DirectorioUsuario;
            _ = entorno.Servidor.ComoUsuario("printf 'linea1\\nlinea2\\nlinea3\\n' > \"$1/datos.txt\" && : > \"$1/vacio.txt\"", directorio);
            byte[] datos = Datos(TrozoContenedor + 1000);
            string temporal = Path.Combine(Path.GetTempPath(), $"ns_cont_{Guid.NewGuid():N}");
            await File.WriteAllBytesAsync(temporal, datos);
            _ = ContenedorSudo_Copiar(entorno, temporal, $"{directorio}/bajar.bin");
            File.Delete(temporal);
            RomperBashrc(entorno, linea);
            int errores = 0;
            int exactos = 0;
            try
            {
                for (int pasada = 0; pasada < PasadasPerfilTee; pasada++)
                {
                    // Act
                    string[] resultados =
                    [
                        await IntentoAsync(() => h.LeerArchivoAsync(entorno.Destino, $"{directorio}/datos.txt")),
                        await IntentoAsync(() => h.BuscarPorNombreAsync(entorno.Destino, "*.txt", directorio)),
                        await IntentoAsync(() => h.ListarDirectoriosAsync(entorno.Destino, directorio, profundidadMax: 1, incluirArchivos: true)),
                        await IntentoAsync(() => h.BuscarAsync(entorno.Destino, "linea2", directorio))
                    ];
                    string nombre = $"bajado{pasada}.bin";
                    (EstadoPeticionEnum estadoBajada, string textoBajada) = await BajarHastaElFinAsync(h, entorno.Destino, $"{directorio}/bajar.bin", nombre);
                    _ = await h.DesconectarAsync(entorno.Destino);

                    // Assert
                    salida.WriteLine($"pasada {pasada}:\n{string.Join("\n--\n", resultados)}");
                    salida.WriteLine($"bajada: {estadoBajada}: {textoBajada}");
                    if (estadoBajada == EstadoPeticionEnum.Completado)
                        _ = (await File.ReadAllBytesAsync(Path.Combine(bandeja, "recv", nombre))).Should().Equal(datos);
                    else
                        _ = textoBajada.Should().Contain("mezcla los errores").And.NotContain("está cambiando");
                    for (int i = 0; i < resultados.Length; i++)
                    {
                        string r = resultados[i];
                        if (r.StartsWith("ERROR: ", StringComparison.Ordinal))
                        {
                            errores++;
                            _ = r.Should().Contain("mezcla los errores").And.NotContain("__NS_");
                            continue;
                        }

                        exactos++;
                        _ = r.Should().NotContain("__NS_");
                        _ = i switch
                        {
                            0 => r.Should().Be("[Líneas 1-3 de 3]\nlinea1\nlinea2\nlinea3\n"),
                            1 => r.Split('\n').Take(2).Should().Equal("datos.txt", "vacio.txt"),
                            2 => r.Split('\n').Should().Contain(["datos.txt", "vacio.txt"]),
                            _ => (object)r.Should().StartWith($"{directorio}/datos.txt:2:linea2\n")
                        };
                    }
                }

                salida.WriteLine($"errores={errores} exactos={exactos}");
            }
            finally
            {
                RestaurarBashrc(entorno);
                _ = entorno.Servidor.RootConCodigo("rm -f /tmp/ns_log_*; true");
                Directory.Delete(bandeja, recursive: true);
            }
        }

        // Un archivo legítimo con las dos marcas (y uno que se llama como la de stderr), con el perfil de serie: la marca de
        // stderr llega por stderr, así que el contenido no se toca y no hay error.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.CentOs, null)]
        [InlineData(ContenedorSudo.Debian, null)]
        [InlineData(ContenedorSudo.Debian, "exec 2>/dev/null")]
        [InlineData(ContenedorSudo.CentOs, "exec 2>/dev/null")]
        [InlineData(ContenedorSudo.Debian, "echo 'Bienvenido a prod __NS_EXEC__ __NS_EXEC_ERR__'")]
        [InlineData(ContenedorSudo.CentOs, "echo 'Bienvenido a prod __NS_EXEC__ __NS_EXEC_ERR__'")]
        public async Task ArchivoConLasDosMarcas_SeLeeEntero(string distro, string? linea)
        {
            // Arrange: también con un perfil que tira stderr (la marca de stderr no llega por stderr); antes, con el literal fijo
            // en el contenido, daba el error falso «mezcla los errores».
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas();
            string directorio = entorno.DirectorioUsuario;
            _ = entorno.Servidor.ComoUsuario("printf '__NS_EXEC__\\n__NS_EXEC_ERR__\\nx\\n' > \"$1/marcas.txt\" && : > \"$1/__NS_EXEC_ERR__\"", directorio);
            if (linea is not null)
                RomperBashrc(entorno, linea);

            // Act
            string leido, porNombre, listado;
            try
            {
                leido = await h.LeerArchivoAsync(entorno.Destino, $"{directorio}/marcas.txt");
                porNombre = await h.BuscarPorNombreAsync(entorno.Destino, "__NS_*", directorio);
                listado = await h.ListarDirectoriosAsync(entorno.Destino, directorio, profundidadMax: 1, incluirArchivos: true);
            }
            finally
            {
                if (linea is not null)
                    RestaurarBashrc(entorno);
            }

            // Assert
            salida.WriteLine($"{leido}\n{porNombre}\n{listado}");
            _ = leido.Should().Be("[Líneas 1-3 de 3]\n__NS_EXEC__\n__NS_EXEC_ERR__\nx\n");
            _ = porNombre.Split('\n')[0].Should().Be("__NS_EXEC_ERR__");
            _ = listado.Split('\n').Should().Contain(["__NS_EXEC_ERR__", "marcas.txt"]);
        }

        // Un perfil que manda stderr a stdout ('exec 2>&1', también con un 'tee' delante): la marca de stderr llega por
        // stdout delante de la de stdout. Siempre es el error de los errores mezclados con la salida, que nombra la causa: las
        // lecturas, la bajada y la subida (que no puede saber si su preparación creó el temporal).
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian, "exec 2>&1")]
        [InlineData(ContenedorSudo.CentOs, "exec 2>&1")]
        [InlineData(ContenedorSudo.Ubi, "exec 2>&1")]
        [InlineData(ContenedorSudo.Debian, "exec > >(tee -a /tmp/ns_log_$$) 2>&1")]
        [InlineData(ContenedorSudo.CentOs, "exec > >(tee -a /tmp/ns_log_$$) 2>&1")]
        [InlineData(ContenedorSudo.Debian, "exec > >(tee /dev/stderr)")]
        public async Task PerfilQueMandaLosErroresALaSalida_ErrorQueNombraLaCausa(string distro, string linea)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            (HerramientasSsh h, string bandeja) = HerramientasTransferencia(entorno, canales: 1);
            string directorio = entorno.DirectorioUsuario;
            string subidas = $"/var/tmp/native_ssh-{entorno.Servidor.Usuario}/subidas";
            _ = entorno.Servidor.ComoUsuario("printf 'linea1\\nlinea2\\n' > \"$1/datos.txt\"", directorio);
            await File.WriteAllBytesAsync(Path.Combine(bandeja, "send", "subir.bin"), Datos(1000));
            RomperBashrc(entorno, linea);
            try
            {
                // Act
                string[] resultados =
                [
                    await IntentoAsync(() => h.LeerArchivoAsync(entorno.Destino, $"{directorio}/datos.txt")),
                    await IntentoAsync(() => h.BuscarPorNombreAsync(entorno.Destino, "*.txt", directorio)),
                    await IntentoAsync(() => h.ListarDirectoriosAsync(entorno.Destino, directorio, profundidadMax: 1, incluirArchivos: true)),
                    await IntentoAsync(() => h.BuscarAsync(entorno.Destino, "zzzqqq", directorio))
                ];
                (EstadoPeticionEnum estadoBajada, string textoBajada) = await BajarHastaElFinAsync(h, entorno.Destino, $"{directorio}/datos.txt", "bajado.txt");
                (EstadoPeticionEnum estadoSubida, string textoSubida) = await HastaElFinAsync(h, () => h.SubirArchivoAsync(entorno.Destino, "subir.bin", $"{directorio}/subido.bin", esperarSegundos: 30));

                // Assert
                salida.WriteLine($"{string.Join("\n--\n", resultados)}\nbajada: {estadoBajada}: {textoBajada}\nsubida: {estadoSubida}: {textoSubida}");
                _ = resultados.Should().OnlyContain(r => r.StartsWith("ERROR: ", StringComparison.Ordinal) && r.Contains("mezcla los errores") && r.Contains("exec 2>&1") && !r.Contains("__NS_"));
                _ = estadoBajada.Should().Be(EstadoPeticionEnum.Error);
                _ = textoBajada.Should().Contain("mezcla los errores");
                _ = estadoSubida.Should().Be(EstadoPeticionEnum.Error);
                _ = textoSubida.Should().Contain("mezcla los errores").And.Contain("No se pudo comprobar si la preparación llegó a crear el temporal").And.NotContain("No se llegó a crear nada");
            }
            finally
            {
                RestaurarBashrc(entorno);
                _ = entorno.Servidor.RootConCodigo("rm -rf -- \"$1\" /tmp/ns_log_*; true", subidas);
                Directory.Delete(bandeja, recursive: true);
            }
        }

        // Los canales con efecto ante el error de los errores mezclados con la salida: el borrado de las salidas guardadas
        // (al desconectar, y el de ssh_reset_shell que se dice al desconectar) no se da ni por hecho ni por no hecho.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian, false)]
        [InlineData(ContenedorSudo.Debian, true)]
        [InlineData(ContenedorSudo.CentOs, false)]
        public async Task PerfilQueMandaLosErroresALaSalida_SalidasGuardadas_NoSeComprueba(string distro, bool isConReset)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh h = entorno.Herramientas();
            string? directorio = null;
            try
            {
                ResultadoComando r = await h.EjecutarAsync(entorno.Destino, "seq 1 3", esperarSegundos: 30, guardarSalida: true).ComoComando();
                directorio = r.Archivo is { } archivo ? archivo[..archivo.LastIndexOf('/')] : null;
                RomperBashrc(entorno, "exec 2>&1");

                // Act
                string reinicio = isConReset ? h.ReiniciarShell(entorno.Destino).Mensaje : "";
                ResultadoAccion desconexion = await h.DesconectarAsync(entorno.Destino);

                // Assert
                salida.WriteLine($"{r.Estado} {r.Archivo}\n{reinicio}\n{desconexion.Mensaje}");
                _ = r.Estado.Should().Be(EstadoPeticionEnum.Completado);
                _ = desconexion.Mensaje.Should().NotContain("Se borraron del servidor").And.NotContain("NO se pudieron borrar");
                _ = desconexion.Mensaje.Should().Contain("No se pudo comprobar si se borraron").And.Contain("mezcla sus errores con su salida");
            }
            finally
            {
                RestaurarBashrc(entorno);
                if (directorio is not null)
                    _ = entorno.Servidor.RootConCodigo("rm -rf -- \"$1\"", directorio);
            }
        }

        // Un perfil que cierra o redirige stdout: el programa se ejecutó, pero su salida no llegó. Las lecturas
        // (también una búsqueda sin coincidencias, cuyo aviso del motor iba a stderr con '1>&2') y la bajada dicen esa causa,
        // sin marcas en el mensaje.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian, "exec >&-")]
        [InlineData(ContenedorSudo.CentOs, "exec >/dev/null")]
        [InlineData(ContenedorSudo.CentOs, "exec 1>&2")]
        [InlineData(ContenedorSudo.Ubi, "exec 1>&2")]
        public async Task PerfilQuePierdeLaSalida_ErrorQueNombraLaCausa(string distro, string linea)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            (HerramientasSsh h, string bandeja) = HerramientasTransferencia(entorno, canales: 1);
            string directorio = entorno.DirectorioUsuario;
            _ = entorno.Servidor.ComoUsuario("printf 'linea1\\nlinea2\\n' > \"$1/datos.txt\"", directorio);
            RomperBashrc(entorno, linea);
            try
            {
                // Act
                string[] resultados =
                [
                    await IntentoAsync(() => h.LeerArchivoAsync(entorno.Destino, $"{directorio}/datos.txt")),
                    await IntentoAsync(() => h.BuscarPorNombreAsync(entorno.Destino, "*.txt", directorio)),
                    await IntentoAsync(() => h.ListarDirectoriosAsync(entorno.Destino, directorio, profundidadMax: 1, incluirArchivos: true)),
                    await IntentoAsync(() => h.BuscarAsync(entorno.Destino, "zzzqqq", directorio))
                ];
                (EstadoPeticionEnum estadoBajada, string textoBajada) = await BajarHastaElFinAsync(h, entorno.Destino, $"{directorio}/datos.txt", "bajado.txt");

                // Assert
                salida.WriteLine($"{string.Join("\n--\n", resultados)}\nbajada: {estadoBajada}: {textoBajada}");
                _ = resultados.Should().OnlyContain(r => r.StartsWith("ERROR: ", StringComparison.Ordinal) && r.Contains("su salida estándar no llegó") && !r.Contains("__NS_"));
                _ = estadoBajada.Should().Be(EstadoPeticionEnum.Error);
                _ = textoBajada.Should().Contain("su salida estándar no llegó");
            }
            finally
            {
                RestaurarBashrc(entorno);
                Directory.Delete(bandeja, recursive: true);
            }
        }

        // Una transferencia hasta su final, o su error si falla al empezar (antes de dar la petición).
        private static async Task<(EstadoPeticionEnum Estado, string Texto)> HastaElFinAsync(HerramientasSsh h, Func<Task<ModelContextProtocol.Protocol.CallToolResult>> transferencia)
        {
            try
            {
                ResultadoComando fin = await FinAsync(h, await transferencia().ComoComando());
                return (fin.Estado, $"{fin.Salida} {fin.Aviso}");
            }
            catch (NativeSshException ex)
            {
                return (EstadoPeticionEnum.Error, ex.Message);
            }
        }

        private static Task<(EstadoPeticionEnum Estado, string Texto)> BajarHastaElFinAsync(HerramientasSsh h, string destino, string ruta, string nombre) =>
            HastaElFinAsync(h, () => h.BajarArchivoAsync(destino, ruta, nombre, esperarSegundos: 30));

        private static async Task<string> IntentoAsync(Func<Task<string>> operacion)
        {
            try
            {
                return await operacion();
            }
            catch (NativeSshException ex)
            {
                return $"ERROR: {ex.Message}";
            }
        }
    }
}
