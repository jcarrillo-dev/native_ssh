using System.Linq;
using System.Text;
using FluentAssertions;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // Un ~/.bashrc que no termina los comandos de sshd pero toca sus salidas o su entorno, donde lo ejecuta todo comando de
    // sshd (RomperBashrc): las herramientas que van por canales exec deben funcionar igual que sin él y dar lo mismo. Son las
    // variantes con las que la marca de inicio solo en stderr fallaba ('exec 2>/dev/null', 'exec 2>&-'; un '2>&1' da ahora
    // el error de los errores mezclados con la salida: PerfilQueMandaLosErroresALaSalida)
    // o con las que lo que escribe el perfil llegaba al resultado (un 'echo' a stdout o a stderr), y las que alcanzan al bash
    // del programa (un BASH_ENV exportado con 'exit', un 'set -x' con SHELLOPTS exportado).
    public sealed partial class ContenedorSudoTests
    {
        public static TheoryData<string, string> PerfilesQueTocanLasSalidas()
        {
            string[] lineas =
            [
                "echo Bienvenido-al-servidor",
                "echo aviso-del-perfil >&2",
                "exec 2>/dev/null",
                "exec 2>&-",
                "printf 'exit\\n' > ~/.ns_env; export BASH_ENV=~/.ns_env",
                "set -x; export SHELLOPTS",
                "set -e; export SHELLOPTS"
            ];
            TheoryData<string, string> datos = [];
            foreach (string distro in (string[])[ContenedorSudo.Debian, ContenedorSudo.CentOs, ContenedorSudo.Ubi])
                foreach (string linea in lineas)
                    datos.Add(distro, linea);
            return datos;
        }

        [TheoryContenedor]
        [MemberData(nameof(PerfilesQueTocanLasSalidas))]
        public async Task PerfilQueTocaLasSalidas_LasHerramientasPorCanalExecDanLoMismo(string distro, string linea)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            (HerramientasSsh h, string bandeja) = HerramientasTransferencia(entorno, canales: 1);
            string directorio = entorno.DirectorioUsuario;
            string subidas = $"/var/tmp/native_ssh-{entorno.Servidor.Usuario}/subidas";
            byte[] datos = Datos(TrozoContenedor + 1000);
            _ = entorno.Servidor.ComoUsuario("printf 'linea1\\nlinea2\\nlinea3\\n' > \"$1/datos.txt\" && : > \"$1/vacio.txt\"", directorio);
            string temporal = Path.Combine(Path.GetTempPath(), $"ns_cont_{Guid.NewGuid():N}");
            await File.WriteAllBytesAsync(temporal, datos);
            _ = ContenedorSudo_Copiar(entorno, temporal, $"{directorio}/bajar.bin");
            File.Delete(temporal);
            await File.WriteAllBytesAsync(Path.Combine(bandeja, "send", "subir.bin"), datos);
            string carpeta = directorio[(directorio.LastIndexOf('/') + 1)..];
            RomperBashrc(entorno, linea);
            try
            {
                // Act
                string leido = await h.LeerArchivoAsync(entorno.Destino, $"{directorio}/datos.txt");
                string leidoCasa = await h.LeerArchivoAsync(entorno.Destino, $"~/{carpeta}/datos.txt");
                string vacio = await h.LeerArchivoAsync(entorno.Destino, $"{directorio}/vacio.txt");
                string busqueda = await h.BuscarAsync(entorno.Destino, "linea2", directorio);
                string sinCoincidencias = await h.BuscarAsync(entorno.Destino, "zzzqqq", directorio);
                string porNombre = await h.BuscarPorNombreAsync(entorno.Destino, "*.txt", directorio);
                string listado = await h.ListarDirectoriosAsync(entorno.Destino, directorio, profundidadMax: 1, incluirArchivos: true);
                CallToolResult metadatos = await h.ConsultarMetadatosHerramientaAsync(entorno.Destino, $"{directorio}/datos.txt");
                ResultadoComando bajada = await FinAsync(h, await h.BajarArchivoAsync(entorno.Destino, $"{directorio}/bajar.bin", "bajado.bin", esperarSegundos: 30).ComoComando());
                ResultadoComando subida = await FinAsync(h, await h.SubirArchivoAsync(entorno.Destino, "subir.bin", $"{directorio}/subido.bin", esperarSegundos: 30).ComoComando());
                ResultadoComando guardado = await h.EjecutarAsync(entorno.Destino, "seq 1 3", esperarSegundos: 30, guardarSalida: true).ComoComando();
                string? directorioGuardado = guardado.Archivo is { } archivo ? archivo[..archivo.LastIndexOf('/')] : null;
                ResultadoAccion desconexion = await h.DesconectarAsync(entorno.Destino);
                string guardadoTras = entorno.Root("[ -e \"$1\" ] && echo sigue || echo borrado", directorioGuardado ?? "/nada");
                byte[] bajado = await File.ReadAllBytesAsync(Path.Combine(bandeja, "recv", "bajado.bin"));
                string subido = entorno.Root("sha256sum < \"$1\"", $"{directorio}/subido.bin");

                // Assert
                salida.WriteLine($"{linea}\n{busqueda}\n{porNombre}\n{listado}\n{bajada.Estado}: {bajada.Salida} {bajada.Aviso}\n{subida.Estado}: {subida.Salida} {subida.Aviso}\n{guardado.Estado} {guardado.Archivo} {guardado.Aviso}\n{desconexion.Mensaje}");
                _ = leido.Should().Be("[Líneas 1-3 de 3]\nlinea1\nlinea2\nlinea3\n");
                _ = leidoCasa.Should().Be(leido);
                _ = vacio.Should().Be("[Líneas 0-0 de 0]\n");
                _ = busqueda.Should().StartWith($"{directorio}/datos.txt:2:linea2\n").And.NotContain("Bienvenido").And.NotContain("aviso-del-perfil");
                _ = sinCoincidencias.Should().StartWith("No se encontraron");
                _ = porNombre.Split('\n').Take(2).Should().Equal("datos.txt", "vacio.txt");
                _ = listado.Split('\n').Should().Contain(["bajar.bin", "datos.txt", "vacio.txt"]).And.OnlyContain(n => !n.Contains("Bienvenido") && !n.Contains("__NS_"));
                _ = metadatos.IsError.Should().NotBe(true, Texto(metadatos));
                _ = Texto(metadatos).Should().Contain("\"tamanoBytes\":21");
                _ = bajada.Estado.Should().Be(EstadoPeticionEnum.Completado, $"{bajada.Salida} {bajada.Aviso}");
                _ = bajado.Should().Equal(datos);
                _ = subida.Estado.Should().Be(EstadoPeticionEnum.Completado, $"{subida.Salida} {subida.Aviso}");
                _ = subido.Should().StartWith(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(datos)));
                _ = guardado.Estado.Should().Be(EstadoPeticionEnum.Completado);
                _ = desconexion.Mensaje.Should().Contain("Se borraron del servidor");
                _ = guardadoTras.Should().Be("borrado\n");
            }
            finally
            {
                RestaurarBashrc(entorno);
                _ = entorno.Servidor.RootConCodigo("rm -rf -- \"$1\" \"$2\" /tmp/ns_log_*; true", subidas, $"/home/{entorno.Servidor.Usuario}/.ns_env");
                Directory.Delete(bandeja, recursive: true);
            }
        }

        // Un perfil que cierra o redirige las dos salidas sin terminar el shell de login ('exec >/dev/null 2>&1': el programa se
        // ejecuta, pero no llega ninguna de sus marcas) o solo stdout ('exec >&-': la preparación no da su resultado). La subida
        // por exec no puede saber si su preparación creó el temporal: no dice que no se creó nada, sino dónde estaría (y ahí
        // está).
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian, "exec >/dev/null 2>&1")]
        [InlineData(ContenedorSudo.CentOs, "exec >/dev/null 2>&1")]
        [InlineData(ContenedorSudo.Ubi, "exec >/dev/null 2>&1")]
        [InlineData(ContenedorSudo.Debian, "exec >&-")]
        [InlineData(ContenedorSudo.CentOs, "exec >&-")]
        public async Task PerfilQueCierraLaSalida_LaSubidaAnunciaElTemporalQueNoPuedeComprobar(string distro, string linea)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            (HerramientasSsh h, string bandeja) = HerramientasTransferencia(entorno, canales: 1);
            string subidas = $"/var/tmp/native_ssh-{entorno.Servidor.Usuario}/subidas";
            await File.WriteAllBytesAsync(Path.Combine(bandeja, "send", "subir.bin"), Datos(1000));
            RomperBashrc(entorno, linea);
            try
            {
                // Act
                ResultadoComando subida = await FinAsync(h, await h.SubirArchivoAsync(entorno.Destino, "subir.bin", $"{entorno.DirectorioUsuario}/subido.bin", esperarSegundos: 0).ComoComando());
                string restos = entorno.Root("ls -A \"$1\" 2>/dev/null; true", subidas);

                // Assert
                string texto = $"{subida.Salida}\n{subida.Aviso}";
                salida.WriteLine($"{subida.Estado}: {texto}\nrestos: {restos}");
                _ = subida.Estado.Should().Be(EstadoPeticionEnum.Error);
                _ = texto.Should().Contain("No se pudo comprobar si la preparación llegó a crear el temporal").And.Contain("/var/tmp/native_ssh-<usuario>/subidas/").And.NotContain("No se llegó a crear nada");
                _ = restos.Should().EndWith(".parcial\n", "la preparación sí se ejecutó y creó el temporal");
                _ = texto.Should().Contain(restos.Trim());
            }
            finally
            {
                RestaurarBashrc(entorno);
                _ = entorno.Servidor.RootConCodigo("rm -rf -- \"$1\"", subidas);
                Directory.Delete(bandeja, recursive: true);
            }
        }

        // 'exec 2> >(head -c 20 >&2)' cierra la tubería de stderr a los 20 bytes: la línea de fin de stderr del programa
        // da SIGPIPE y no llegaba la de stdout (todas las herramientas por canal exec daban un trozo de la marca como error).
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        public async Task PerfilQueCortaStderrConHead_LeerYListarDanElResultadoSinMarcas(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            (HerramientasSsh h, string bandeja) = HerramientasTransferencia(entorno, canales: 1);
            string directorio = entorno.DirectorioUsuario;
            _ = entorno.Servidor.ComoUsuario("printf 'linea1\\nlinea2\\nlinea3\\n' > \"$1/datos.txt\"", directorio);
            RomperBashrc(entorno, "exec 2> >(head -c 20 >&2)");
            try
            {
                // Act
                string leido = await h.LeerArchivoAsync(entorno.Destino, $"{directorio}/datos.txt");
                string listado = await h.ListarDirectoriosAsync(entorno.Destino, directorio, profundidadMax: 1, incluirArchivos: true);
                NativeSshException? noExiste = await Record.ExceptionAsync(() => h.LeerArchivoAsync(entorno.Destino, $"{directorio}/no_existe.txt")) as NativeSshException;
                NativeSshException? sinCoincidencias = await Record.ExceptionAsync(() => h.BuscarAsync(entorno.Destino, "zzzqqq", directorio)) as NativeSshException;

                // Assert
                salida.WriteLine($"{leido}\n{listado}\n{noExiste?.Message}\n{sinCoincidencias?.Message}");
                _ = noExiste.Should().NotBeNull();
                _ = noExiste!.Message.Should().NotContain("__NS_").And.Contain("corta o tira la salida de errores");
                _ = sinCoincidencias.Should().NotBeNull();
                _ = sinCoincidencias!.Message.Should().NotContain("__NS_").And.Contain("corta o tira la salida de errores");
                _ = leido.Should().Be("[Líneas 1-3 de 3]\nlinea1\nlinea2\nlinea3\n");
                _ = listado.Split('\n').Should().Contain("datos.txt");
                _ = leido.Should().NotContain("__NS_");
                _ = listado.Should().NotContain("__NS_");
            }
            finally
            {
                RestaurarBashrc(entorno);
                _ = await h.DesconectarAsync(entorno.Destino);
                Directory.Delete(bandeja, recursive: true);
            }
        }

        private static string Texto(CallToolResult resultado)
        {
            StringBuilder texto = new();
            foreach (ContentBlock bloque in resultado.Content)
                if (bloque is TextContentBlock { Text: var t })
                    _ = texto.Append(t);
            return texto.ToString();
        }
    }
}
