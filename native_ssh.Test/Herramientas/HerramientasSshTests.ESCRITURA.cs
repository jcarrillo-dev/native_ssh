using FluentAssertions;
using System.Linq;
using System.Runtime.Versioning;
using System.Text;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas
{
    public sealed partial class HerramientasSshTests
    {
        // La lectura previa de ssh_replace_file_content se interrumpe por el timeout: el error dice que el archivo no se tocó y
        // da el id de la petición (la sesión la finaliza como TiempoAgotado antes de que venza la espera de la herramienta).
        [Fact]
        public async Task ReplaceFileContent_LecturaPreviaConTiempoAgotado_DiceQueNoSeModificoYDaElId()
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => HerramientasConTimeoutCorto().ReemplazarContenidoArchivoAsync("servidor", "colgado_r.txt", "a", "b"))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().MatchRegex("^La operación no se completó \\(estado: TiempoAgotado; petición [0-9a-f]{32}\\)\\. ")
                .And.EndWith("No se ha modificado '/home/ana/colgado_r.txt'.").And.NotContain("parcial", "la salida de la lectura previa es el archivo en base64: no se da nunca");
            _ = _fabrica.Ultima!.Comandos.Should().NotContain(c => c.Contains("base64 -d", StringComparison.Ordinal));
        }

        // Cancelada con el token durante la lectura previa: la OperationCanceledException también dice que no se tocó.
        [Fact]
        public async Task ReplaceFileContent_LecturaPreviaCanceladaPorElToken_DiceQueNoSeModifico()
        {
            // Arrange
            using CancellationTokenSource cancelacion = new(TimeSpan.FromMilliseconds(300));

            // Act
            OperationCanceledException error = (await FluentActions.Awaiting(() => _herramientas.ReemplazarContenidoArchivoAsync("servidor", "colgado_r.txt", "a", "b", cancellationToken: cancelacion.Token))
                .Should().ThrowAsync<OperationCanceledException>()).Which;

            // Assert
            _ = error.Message.Should().MatchRegex("^Se canceló la operación \\(petición [0-9a-f]{32}\\)\\. No se ha modificado '/home/ana/colgado_r\\.txt'\\.$");
        }

        // Una escritura en cola detrás de un comando colgado y cancelada con el token: no llega a ejecutarse, y la
        // El shell se pierde con el comando de la escritura ya enviado y sin ninguna salida: no es un comando que no llegó
        // al shell (pudo ejecutarse), así que el error no dice que no se ejecutó ni que el archivo no se modificó, sino que
        // no consta y cómo comprobarlo.
        [Fact]
        public async Task WriteFile_ShellPerdidoConElComandoEnviadoYSinSalida_NoDiceQueNoSeEjecuto()
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.EscribirArchivoAsync("servidor", "perdido_mudo.txt", "hola"))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            Peticion peticion = _gestor.ListarPeticiones()[0];
            _ = (peticion.Estado, peticion.Salida.Longitud).Should().Be((EstadoPeticionEnum.ShellPerdido, 0));
            _ = error.Message.Should().Contain("estado: ShellPerdido").And.Contain("No consta ninguna modificación de '/home/ana/perdido_mudo.txt'")
                .And.NotContain("no llegó a ejecutarse").And.NotContain("no se ha modificado");
        }

        // OperationCanceledException dice que el archivo no se modificó y da el id de la petición.
        [Fact]
        public async Task WriteFile_EncoladaYCanceladaPorElToken_DiceQueNoSeModifico()
        {
            // Arrange
            ResultadoComando colgado = await _herramientas.EjecutarAsync("servidor", "colgado", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.BuscarPeticion(colgado.Id).Salida.Longitud > 0);
            using CancellationTokenSource cancelacion = new(TimeSpan.FromMilliseconds(300));

            // Act
            OperationCanceledException error = (await FluentActions.Awaiting(() => _herramientas.EscribirArchivoAsync("servidor", "nuevo.txt", "hola", cancellationToken: cancelacion.Token))
                .Should().ThrowAsync<OperationCanceledException>()).Which;

            // Assert
            _ = error.Message.Should().MatchRegex("^La escritura en '/home/ana/nuevo.txt' no terminó \\(estado: Cancelado; petición [0-9a-f]{32}\\)\\. No se llegó a ejecutar: '/home/ana/nuevo.txt' no se ha modificado\\. Cancelada antes de empezar\\.$");
            _ = _fabrica.Ultima!.Comandos.Should().NotContain(c => c.Contains("base64 -d", StringComparison.Ordinal));
            _ = (await _herramientas.CancelarAsync(colgado.Id).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Cancelado);
        }

        // ssh_cancel sobre el id de una escritura interna en cola (el que muestra ssh_status): la cancela, sin ejecutarse, y
        // responde sin su salida, diciendo de qué herramienta es; el error de la escritura dice que no se llegó a ejecutar.
        [Fact]
        public async Task WriteFile_EncoladaYCanceladaConSshCancel_LaCancelaSinDarSuSalida()
        {
            // Arrange
            ResultadoComando colgado = await _herramientas.EjecutarAsync("servidor", "colgado", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.BuscarPeticion(colgado.Id).Salida.Longitud > 0);
            Task<ResultadoEscritura> escritura = _herramientas.EscribirArchivoAsync("servidor", "encolada.txt", "contenido-secreto");
            await EsperasPrueba.EsperarHastaAsync(() => _gestor.ListarPeticiones().Any(p => p.IsHerramienta));
            string id = _herramientas.Estado().Peticiones.First(p => p.Comando.StartsWith("[ssh_write_file]", StringComparison.Ordinal)).Id;

            // Act
            CallToolResult cancelacion = await _herramientas.CancelarAsync(id);
            NativeSshException error = (await FluentActions.Awaiting(() => escritura).Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            string texto = string.Join("\n", cancelacion.Content.OfType<TextContentBlock>().Select(b => b.Text));
            _ = cancelacion.Content.Should().ContainSingle();
            _ = texto.Should().Contain("interna de ssh_write_file").And.Contain("Su resultado lo da la respuesta de ssh_write_file")
                .And.NotContain(Convert.ToBase64String("contenido-secreto"u8.ToArray())[..12]);
            _ = error.Message.Should().Contain("No se llegó a ejecutar: '/home/ana/encolada.txt' no se ha modificado");
            _ = _fabrica.Ultima!.Comandos.Should().NotContain(c => c.Contains("base64 -d", StringComparison.Ordinal));
            _ = (await _herramientas.CancelarAsync(colgado.Id).ComoComando()).Estado.Should().Be(EstadoPeticionEnum.Cancelado);
        }

        [Fact]
        public async Task ReplaceFileContent_LecturaConDatosDescartados_AbortaSinEscribir()
        {
            // Arrange
            (FabricaFalsa fabrica, GestorSesiones gestor, HerramientasSsh herramientas) = CrearConSalidaPequena();
            await using GestorSesiones gestorLiberable = gestor;

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_enorme.txt", "linea 002000", "cambiada", 1, 3000))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("superó");
            _ = error.Message.Should().Contain("No se ha escrito nada");
            _ = fabrica.Ultima!.Comandos.Should().NotContain(c => c.Contains("base64 -d", StringComparison.Ordinal));
        }

        // Una escritura cuya salida supera el máximo por petición pierde su principio, y con él anuncios (aquí, que empezó a
        // escribir en el sitio): el error lo dice y no vuelca la salida entera. El anuncio final sí llegó (es lo último): dice que el
        // script anunció que terminó y, con la fase que lleva, qué pasó con el archivo.
        [Fact]
        public async Task WriteFile_SalidaConDatosDescartados_ElErrorLoDiceYElAnuncioFinalDaLoQuePasoConElArchivo()
        {
            // Arrange
            (_, GestorSesiones gestor, HerramientasSsh herramientas) = CrearConSalidaPequena();
            await using GestorSesiones gestorLiberable = gestor;

            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => herramientas.EscribirArchivoAsync("servidor", "salida_desbordada.txt", "x", overwrite: true))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().StartWith("La escritura en '/home/ana/salida_desbordada.txt' terminó con el código 1; el script anunció que terminó, pero se descartó el principio de su salida (petición ")
                .And.Contain("Se restauró el contenido original de '/home/ana/salida_desbordada.txt'.")
                .And.Contain("superó el máximo de bytes por petición y se descartó su principio")
                .And.EndWith("Error: algo falló");
            _ = error.Message.Length.Should().BeLessThan(3000);
        }

        [Theory]
        [InlineData(1024 * 1024)]
        [InlineData(64 * 1024)]
        [InlineData(20_000)]
        [InlineData(4096 + 77)]
        [InlineData(4096 + 80)]
        public void MaxBytesArchivoEditable_SuBase64ConSaltosCabeConMargenYUnByteMasNo(int maxBytesSalida)
        {
            // Arrange
            static long Base64ConSaltos(long bytes)
            {
                long caracteres = (bytes + 2) / 3 * 4;
                return caracteres + ((caracteres + 75) / 76);
            }

            long disponible = maxBytesSalida - HerramientasSsh.MargenSalidaBase64;

            // Act
            long maximo = HerramientasSsh.CalcularMaxBytesArchivoEditable(maxBytesSalida);

            // Assert
            _ = Base64ConSaltos(maximo).Should().BeLessThanOrEqualTo(disponible);
            _ = Base64ConSaltos(maximo + 1).Should().BeGreaterThan(disponible);
        }
        private const string MarcaInicio = "__NS_B64_INICIO_" + IdMarcas + "__";
        private const string MarcaFin = "__NS_B64_FIN_" + IdMarcas + "__";

        [Fact]
        public void ExtraerArchivoEntreMarcadores_ConAvisosAlrededor_DevuelveSoloElContenido()
        {
            // Arrange: avisos de solo letras (base64 válido) antes y después, y CRLF del terminal.
            string salida = $"Info root\r\nsudo: aviso\n{MarcaInicio}\r\naG9sYQo=\r\n{MarcaFin} 5\r\nInfo root\n";

            // Act
            byte[] bytes = HerramientasSsh.ExtraerArchivoEntreMarcadores(salida, IdMarcas, "a.txt");

            // Assert
            _ = Encoding.UTF8.GetString(bytes).Should().Be("hola\n");
        }

        [Fact]
        public void ExtraerArchivoEntreMarcadores_ArchivoVacio_DevuelveCeroBytes()
        {
            // Act
            byte[] bytes = HerramientasSsh.ExtraerArchivoEntreMarcadores($"{MarcaInicio}\n\n{MarcaFin} 0\n", IdMarcas, "vacio.txt");

            // Assert
            _ = bytes.Should().BeEmpty();
        }

        public static TheoryData<string, string> SalidasDeLecturaInvalidas => new()
        {
            { "aG9sYQo=\n", "marcadores esperados (inicio: 0, fin: 0)" },
            { $"{MarcaInicio}\naG9sYQo=\n", "marcadores esperados (inicio: 1, fin: 0)" },
            { $"{MarcaFin} 5\n{MarcaInicio}\naG9sYQo=\n", "marcadores esperados (inicio: 1, fin: 1)" },
            { $"{MarcaInicio}\n{MarcaInicio}\naG9sYQo=\n{MarcaFin} 5\n", "marcadores esperados (inicio: 2, fin: 1)" },
            { $"{MarcaInicio}\naG9sYQo=\n{MarcaFin} 5\n{MarcaFin} 5\n", "marcadores esperados (inicio: 1, fin: 2)" },
            { "__NS_B64_INICIO_ffffffffffffffffffffffffffffffff__\naG9sYQo=\n__NS_B64_FIN_ffffffffffffffffffffffffffffffff__ 5\n", "marcadores esperados (inicio: 0, fin: 0)" },
            { $"Aviso{MarcaInicio}\naG9sYQo=\n{MarcaFin} 5\n", "marcadores esperados (inicio: 0, fin: 1)" },
            { $"{MarcaInicio}\naG9sYQo=\n{MarcaFin} cinco\n", "no indicó el tamaño" },
            { $"{MarcaInicio}\nsudo: aviso\naG9sYQo=\n{MarcaFin} 5\n", "texto ajeno al base64" },
            { $"{MarcaInicio}\nInfo root\naG9sYQo=\n{MarcaFin} 5\n", "texto ajeno al base64" },
            { $"{MarcaInicio}\nSGVs\naG9sYQo=\n{MarcaFin} 5\n", "Se leyeron 8 bytes" },
            { $"{MarcaInicio}\naG9sYQo\n{MarcaFin} 5\n", "no devolvió base64 válido" },
            { $"{MarcaInicio}\naG9sYQo=\n{MarcaFin} 9\n", "pero stat indicó 9" },
        };

        [Theory]
        [MemberData(nameof(SalidasDeLecturaInvalidas))]
        public void ExtraerArchivoEntreMarcadores_SalidaMezcladaOIncompleta_LanzaSinDevolverContenido(string salida, string mensajeEsperado)
        {
            // Act
            NativeSshException error = FluentActions.Invoking(() => HerramientasSsh.ExtraerArchivoEntreMarcadores(salida, IdMarcas, "a.txt"))
                .Should().Throw<NativeSshException>().Which;

            // Assert
            _ = error.Message.Should().Contain(mensajeEsperado).And.Contain("No se ha escrito nada en 'a.txt'.");
        }

        [Fact]
        public void DescripcionesDeEscritura_DocumentanSoloLecturaYLosAtributosQueSeConservan()
        {
            // Act
            string escribir = DescripcionDe(nameof(HerramientasSsh.EscribirArchivoAsync));
            string reemplazar = DescripcionDe(nameof(HerramientasSsh.ReemplazarContenidoArchivoAsync));

            // Assert
            string tema = HerramientasSsh.Guia("escritura");

            // Assert: lo que se queda en las descripciones y el detalle, en su tema de ssh_guide.
            _ = escribir.Should().Contain("archivos de solo lectura propios").And.Contain("conservando su modo").And.Contain("enlaces duros").And.Contain("isAtomica=false");
            _ = reemplazar.Should().Contain("garantías de ssh_write_file con overwrite=true").And.Contain("isAtomica=false").And.Contain("ssh_guide(escritura)");
            _ = tema.Should().Contain("ACL, propietario, grupo, atributos extendidos y contexto SELinux").And.Contain("enlaces duros");
            _ = (escribir + reemplazar + tema).Should().NotContain("el contexto SELinux no cuenta");

            // En el sitio no se afirma que se conserva todo: el núcleo quita las capacidades y, salvo a root, los bits setuid
            // y setgid, que se devuelven y se comprueban (las capacidades, solo con sudo); lo que no se pueda devolver o
            // comprobar lo dice la respuesta.
            _ = (escribir + reemplazar + tema).Should().NotContainEquivalentOf("conserva inodo, enlaces duros y todos los atributos");
            _ = tema.Should().Contain("bits setuid y setgid").And.Contain("salvo si escribe root").And.Contain("security.capability").And.Contain("lo que no se pueda devolver o comprobar lo dice la respuesta");

            // Si no termina (también por ssh_disconnect o una conexión perdida) o el script muere a mitad, el error dice qué pasó
            // con el archivo y da el id de la petición; interrumpida en el sitio, el script restaura el original por su cuenta.
            _ = escribir.Should().Contain("Si la escritura se interrumpe, el error dice en qué estado quedó el archivo");
            _ = tema.Should().Contain("`ssh_disconnect` o conexión perdida) o el script muere a mitad (p. ej. por SIGKILL)").And.Contain("el script restaura el original por su cuenta");
        }

        [Fact]
        public void MaxBytesArchivoEditable_ValorDocumentadoConElMaximoPorDefecto()
        {
            // Act & Assert: 1 MiB de salida por petición => 773 184 bytes (≈755 KiB) de archivo editable.
            _ = HerramientasSsh.CalcularMaxBytesArchivoEditable(new OpcionesNativeSsh().MaxBytesSalidaPorPeticion).Should().Be(773_184);
            _ = HerramientasSsh.CalcularMaxBytesArchivoEditable(HerramientasSsh.MargenSalidaBase64).Should().Be(0);
        }

        [Fact]
        public async Task ReplaceFileContent_ComandoDeLectura_CompruebaElTamanoAntesDeLeer()
        {
            // Act
            _ = await _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_prueba.txt", "linea 3", "linea 3b", 1, 5);

            // Assert
            string lectura = _fabrica.Ultima!.Comandos.First(c => c.Contains("base64", StringComparison.Ordinal));
            _ = lectura.Should().Contain("[ \"$tam\" -gt 773184 ] && exit 87");
        }

        [Theory]
        [InlineData("")]
        public async Task WriteFile_RutaVacia_LanzaExcepcion(string ruta)
        {
            // Act & Assert
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.EscribirArchivoAsync("servidor", ruta, "contenido")).Should().ThrowAsync<NativeSshException>()).Which;
            _ = error.Message.Should().Contain("vacía");
        }

        [Fact]
        public async Task WriteFile_ArchivoExisteSinOverwriteNiAppend_LanzaExcepcion()
        {
            // Act & Assert
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.EscribirArchivoAsync("servidor", "ya_existe.txt", "nuevo contenido", overwrite: false, append: false)).Should().ThrowAsync<NativeSshException>()).Which;
            _ = error.Message.Should().Contain("ya existe");
        }

        [Fact]
        public async Task WriteFile_SinOverwrite_CreacionExclusivaConLnSinMvForzado()
        {
            // Act
            _ = await _herramientas.EscribirArchivoAsync("servidor", "nuevo.txt", "hola");

            // Assert
            string comando = _fabrica.Ultima!.Comandos.Last(c => c.Contains("base64 -d", StringComparison.Ordinal));
            _ = comando.Should().Contain("ln -T -- \"$tmp\" \"$destino\"").And.Contain("ln -- \"$tmp\" \"$destino\"");
            _ = comando.Should().Contain("set -C");
            _ = comando.Should().NotContain("mv -f");
        }

        // Lo que evalúa el shell para una herramienta con sudo (ConstructorComando.InvocacionLanzador): env y bash por las rutas
        // medidas del shell falso, escritas con otra grafía ('/' y './' de más), el entorno vacío con PATH y HOME, y el lanzador
        // con su nonce, sudo=1, la ruta de sudo y la de bash medidas y las tres longitudes. La de sudo, la del stub de las pruebas
        // que mide el shell falso (ArnesProgramas), que solo se pone en Linux.
        [UnsupportedOSPlatform("windows")]
        private static string InvocacionConSudo() => @"^""[./]*/usr[./]*/bin[./]*/env"" -i 'PATH=[^']*' 'HOME=[^']*' ""[./]*/usr[./]*/bin[./]*/bash"" --norc --noprofile -c '.*' x [0-9a-f]{32} 1 '" + System.Text.RegularExpressions.Regex.Escape(NativeSsh.Sesion.Shell.SesionShell.ProgramasPruebaPorDefecto!.CandidatasSudo[0]) + @"' '/usr/bin/bash' [0-9]+ [0-9]+ [0-9]+ 2>/dev/null$";

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        [Trait("Categoria", "SoloLinux")]
        [SupportedOSPlatform("linux")]
        public async Task WriteFileOverwriteYReplace_ResuelvenEnlacesYCopianModoYPropietarioAlTemporal(bool isReplace)
        {
            // Act
            _ = isReplace
                ? await _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_prueba.txt", "linea 3", "linea 3b", 1, 5, sudo: true)
                : await _herramientas.EscribirArchivoAsync("servidor", "archivo.txt", "hola", overwrite: true, sudo: true);

            // Assert: todo el script, comprobaciones incluidas, en un único 'sudo bash' que lanza el lanzador, por las
            // rutas medidas del shell (env, bash y sudo); el script no lleva otro sudo y el contenido llega por stdin.
            LanzamientoFalso escritura = _fabrica.Ultima!.Lanzamientos.Last(l => l.Comando.Contains("base64 -d", StringComparison.Ordinal));
            string comando = escritura.Comando;
            _ = escritura.Invocacion.Should().MatchRegex(InvocacionConSudo(), "env y bash por las rutas medidas (con otra grafía) y el lanzador con sudo=1 y la ruta de sudo medida");
            _ = comando.Should().NotMatchRegex(@"(^|\W)sudo ", "ninguna orden sudo dentro del script (los mensajes sí nombran sudo=true)");
            _ = comando.Should().Contain("readlink -f -- \"$ruta\"");
            _ = comando.Should().Contain("mktemp -- \"$dir/.$corto.tmp.XXXXXX\"").And.Contain("mktemp -- \"$dir/.$corto.orig.XXXXXX\"");
            _ = comando.IndexOf("\nacortar_nombre\n", StringComparison.Ordinal).Should().BePositive().And.BeLessThan(comando.IndexOf("mktemp -- \"$dir/.$corto.tmp.XXXXXX\"", StringComparison.Ordinal));
            _ = comando.Should().Contain("cp --attributes-only --preserve=mode,ownership,xattr,context -- \"$1\" \"$2\"");
            _ = comando.Should().Contain("conservar_atributos \"$destino\" \"$tmp\"");
            _ = comando.Should().Contain("mv -f -T -- \"$tmp\" \"$destino\"").And.Contain("mv -f -- \"$tmp\" \"$destino\"");
            _ = comando.Should().Contain("base64 -d > \"$tmp\"");
        }

        // La escritura de ssh_replace_file_content recibe la huella de lo que se leyó (sha256 y "suma bytes" de cksum) para
        // comprobar en el servidor que el archivo no cambió; ssh_write_file no compara nada.
        [Fact]
        public async Task ReplaceFileContent_LaEscrituraRecibeLaHuellaDeLoLeido()
        {
            // Act
            _ = await _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_prueba.txt", "linea 3", "linea 3b");
            _ = await _herramientas.EscribirArchivoAsync("servidor", "otro.txt", "x", overwrite: true);

            // Assert
            byte[] leidos = Encoding.UTF8.GetBytes("linea 1\nlinea 2\nlinea 3\nlinea 4\nlinea 5\n");
            string sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(leidos));
            // Cada script llega con sus argumentos detrás, en la última línea (los que el lanzador leyó del terminal).
            string[] escrituras = [.. _fabrica.Ultima!.Comandos.Where(c => c.Contains("base64 -d > \"$tmp\"", StringComparison.Ordinal))];
            _ = escrituras.Should().HaveCount(2);
            byte[] x = "x"u8.ToArray();
            string huellaX = $"1 {Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(x))} '{CksumPosix.Calcular(x)} 1'";
            _ = escrituras[0].Should().Contain($" {sha} '{CksumPosix.Calcular(leidos)} {leidos.Length}' ");
            _ = escrituras[1].Should().EndWith($" '' '' {huellaX}");
            _ = escrituras[0].Should().Contain("sin_cambios || exit 1");
        }

        [Fact]
        [Trait("Categoria", "SoloLinux")]
        [SupportedOSPlatform("linux")]
        public async Task ReplaceFileContent_ConSudo_LaLecturaPreviaCompruebaTodoConSudo()
        {
            // Act
            _ = await _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_prueba.txt", "linea 3", "linea 3b", sudo: true);

            // Assert: existencia, tipo, tamaño y lectura dentro del mismo 'sudo bash': el script entero es lo que el lanzador
            // pasa a sudo, sin otro sudo dentro, por las rutas medidas del shell.
            LanzamientoFalso lectura = _fabrica.Ultima!.Lanzamientos.First(l => l.Comando.Contains("| base64", StringComparison.Ordinal));
            _ = lectura.Invocacion.Should().MatchRegex(InvocacionConSudo(), "env y bash por las rutas medidas (con otra grafía) y el lanzador con sudo=1 y la ruta de sudo medida");
            _ = lectura.Comando.Should().Contain("[ ! -e \"$ruta\" ]").And.NotContain("sudo");
        }

        [Fact]
        public async Task WriteFile_EscrituraEnElSitio_LoIndicaEnElMensaje()
        {
            // Act
            ResultadoEscritura resultado = await _herramientas.EscribirArchivoAsync("servidor", "no_atomico.txt", "hola", overwrite: true);

            // Assert
            _ = resultado.IsAtomica.Should().BeFalse();
            _ = resultado.Mensaje.Should().Contain("Archivo escrito correctamente: /home/ana/no_atomico.txt");
            _ = resultado.Mensaje.Should().Contain("no atómica");
            _ = resultado.Mensaje.Should().NotContain("__NS_");
        }

        [Trait("Categoria", "Tiempos")]
        [Fact]
        public async Task WriteFile_OverwriteYAppendSimultaneos_LanzaExcepcion()
        {
            // Act & Assert
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.EscribirArchivoAsync("servidor", "archivo.txt", "contenido", overwrite: true, append: true)).Should().ThrowAsync<NativeSshException>()).Which;
            _ = error.Message.Should().Contain("No se puede especificar 'overwrite=true' y 'append=true' simultáneamente.");
        }

        [Fact]
        public async Task WriteFile_EscrituraExitosa_DevuelveMensajeConfirmacion()
        {
            // Act
            ResultadoEscritura resultado = await _herramientas.EscribirArchivoAsync("servidor", "nuevo.txt", "hola mundo");

            // Assert
            _ = resultado.Should().BeEquivalentTo(new ResultadoEscritura("/home/ana/nuevo.txt", 10, null, true, "Archivo escrito correctamente: /home/ana/nuevo.txt (10 bytes; saltos de línea: 0 CRLF y 0 LF)."));
        }

        [Fact]
        public async Task WriteFile_AnexadoExitoso_DevuelveMensajeConfirmacion()
        {
            // Act
            ResultadoEscritura resultado = await _herramientas.EscribirArchivoAsync("servidor", "nuevo.txt", "hola", append: true);

            // Assert: anexar con '>>' no promete atomicidad.
            _ = resultado.Should().BeEquivalentTo(new ResultadoEscritura("/home/ana/nuevo.txt", 4, null, false, "Contenido anexado correctamente a: /home/ana/nuevo.txt (4 bytes; saltos de línea: 0 CRLF y 0 LF)."));
        }

        [Theory]
        [InlineData("", "target", 1, 5, "vacía")]
        [InlineData("archivo.txt", "", 1, 5, "targetContent")]
        [InlineData("archivo.txt", "target", 0, 5, "mayor o igual a 1")]
        [InlineData("archivo.txt", "target", 5, 2, "no puede ser menor")]
        public async Task ReplaceFileContent_ParametrosInvalidos_LanzaExcepcion(string ruta, string target, int inicio, int fin, string mensajeEsperado)
        {
            // Act & Assert
            NativeSshException error = (await FluentActions.Awaiting(() =>
                _herramientas.ReemplazarContenidoArchivoAsync("servidor", ruta, target, "replacement", inicio, fin))
                .Should().ThrowAsync<NativeSshException>()).Which;

            _ = error.Message.Should().Contain(mensajeEsperado);
        }

        [Fact]
        public async Task ReplaceFileContent_TargetNoEncontradoEnRango_LanzaExcepcion()
        {
            // Act & Assert
            NativeSshException error = (await FluentActions.Awaiting(() =>
                _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_prueba.txt", "inexistente", "nuevo", 1, 3))
                .Should().ThrowAsync<NativeSshException>()).Which;

            _ = error.Message.Should().Contain("No se encontró 'targetContent' en el rango de líneas 1-3");
        }

        [Fact]
        public async Task ReplaceFileContent_MultiplesAparicionesSinAllowMultiple_LanzaExcepcion()
        {
            // Act & Assert
            NativeSshException error = (await FluentActions.Awaiting(() =>
                _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_multiples.txt", "repetido", "nuevo", 1, 4, allowMultiple: false))
                .Should().ThrowAsync<NativeSshException>()).Which;

            _ = error.Message.Should().Contain("Se encontraron 2 apariciones de 'targetContent'");
        }

        [Fact]
        public async Task ReplaceFileContent_ReemplazoExitoso_DevuelveMensajeConfirmacion()
        {
            // Act
            ResultadoEscritura resultado = await _herramientas.ReemplazarContenidoArchivoAsync(
                "servidor",
                "archivo_prueba.txt",
                "linea 3",
                "linea 3 modificada",
                lineaInicio: 2,
                lineaFin: 4);

            // Assert: 'bytes' es el tamaño final del archivo ("linea 1\n..linea 5\n" + " modificada").
            _ = resultado.Should().Be(new ResultadoEscritura("/home/ana/archivo_prueba.txt", 51, 1, true, "Archivo modificado quirúrgicamente con éxito: /home/ana/archivo_prueba.txt (1 reemplazo(s) realizado(s); salto de línea: LF)."));
            _ = _fabrica.Ultima!.Comandos.Should().Contain(c => c.Contains("base64 -d"));
        }

        [Theory]
        [InlineData("archivo_latin1.txt", "UTF-8")]
        [InlineData("archivo_binario.bin", "binario")]
        public async Task ReplaceFileContent_ArchivoNoUtf8OBinario_SeRechazaSinEscribir(string ruta, string mensajeEsperado)
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.ReemplazarContenidoArchivoAsync("servidor", ruta, "linea", "otra", 1, 2))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain(mensajeEsperado);
            _ = error.Message.Should().Contain("No se ha escrito nada");
            _ = _fabrica.Ultima!.Comandos.Should().NotContain(c => c.Contains("base64 -d", StringComparison.Ordinal));
        }

        [Fact]
        public async Task ReplaceFileContent_ArchivoConBom_ConservaElBom()
        {
            // Act
            _ = await _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_bom.txt", "linea 2", "linea dos", 1, 2);

            // Assert
            // El contenido lo lee del terminal el lector del script, detrás de la carga del envío (nunca va en el comando).
            _ = _fabrica.Ultima!.CanalActual!.DatosRecibidos.Last().Should().Equal([0xEF, 0xBB, 0xBF, .. "linea 1\nlinea dos\n"u8]);
        }

        [Fact]
        public async Task ReplaceFileContent_ConAllowMultiple_ReemplazaTodas()
        {
            // Act
            ResultadoEscritura resultado = await _herramientas.ReemplazarContenidoArchivoAsync(
                "servidor",
                "archivo_multiples.txt",
                "repetido",
                "cambiado",
                lineaInicio: 1,
                lineaFin: 4,
                allowMultiple: true);

            // Assert
            _ = resultado.Reemplazos.Should().Be(2);
            _ = resultado.IsAtomica.Should().BeTrue();
            _ = resultado.Mensaje.Should().Be("Archivo modificado quirúrgicamente con éxito: /home/ana/archivo_multiples.txt (2 reemplazo(s) realizado(s); salto de línea: LF).");
        }

        private string PayloadUltimaEscritura()
        {
            // El contenido lo lee del terminal el lector del script, detrás de la carga del envío (nunca va en el comando).
            _ = _fabrica.Ultima!.Comandos.Last().Should().Contain("base64 -d", "la última orden es la escritura");
            return Encoding.UTF8.GetString(_fabrica.Ultima.CanalActual!.DatosRecibidos.Last());
        }

        [Fact]
        public async Task ReplaceFileContent_SinRango_BuscaEnTodoElArchivo()
        {
            // Act
            _ = await _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_prueba.txt", "linea 5", "linea cinco");

            // Assert
            _ = PayloadUltimaEscritura().Should().Be("linea 1\nlinea 2\nlinea 3\nlinea 4\nlinea cinco\n");
        }

        [Fact]
        public async Task ReplaceFileContent_SinRango_VariasAparicionesSinAllowMultiple_LanzaSinEscribir()
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_multiples.txt", "repetido", "nuevo"))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().Contain("Se encontraron 2 apariciones de 'targetContent' en todo el archivo");
            _ = _fabrica.Ultima!.Comandos.Should().NotContain(c => c.Contains("base64 -d", StringComparison.Ordinal));
        }

        [Fact]
        public async Task ReplaceFileContent_SinRango_ConAllowMultiple_ReemplazaTodas()
        {
            // Act
            _ = await _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_multiples.txt", "repetido", "cambiado", allowMultiple: true);

            // Assert
            _ = PayloadUltimaEscritura().Should().Be("linea 1\ncambiado\ncambiado\nlinea 4\n");
        }

        [Fact]
        public async Task ReplaceFileContent_SinRango_TargetNoEncontrado_LanzaMencionandoTodoElArchivo()
        {
            // Act & Assert
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_prueba.txt", "inexistente", "nuevo"))
                .Should().ThrowAsync<NativeSshException>()).Which;
            _ = error.Message.Should().Contain("No se encontró 'targetContent' en todo el archivo");
        }

        // Solo '\r\n' y '\n' se adaptan al separador del archivo; FF, NEL, LS, PS y un '\r' suelto son contenido.
        [Fact]
        public async Task ReplaceFileContent_ArchivoLf_SoloAdaptaLosSaltosCrlfYConservaLosDemasSeparadores()
        {
            // Act
            ResultadoEscritura resultado = await _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_separadores.txt", "dos\u0085tres\u2028cuatro\u2029cinco\rseis\r\nsiete", $"a{SeparadoresExoticos}b\r\nc\nd");

            // Assert
            _ = resultado.Reemplazos.Should().Be(1);
            _ = PayloadUltimaEscritura().Should().Be($"uno\fa{SeparadoresExoticos}b\nc\nd\n");
        }

        [Fact]
        public async Task ReplaceFileContent_ArchivoCrlf_AdaptaLosSaltosLfYConservaLosDemasSeparadores()
        {
            // Act: el objetivo con '\n' encuentra el texto con CRLF del archivo.
            ResultadoEscritura resultado = await _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_windows.txt", "uno\ndos", $"x{SeparadoresExoticos}y\nz\r\nw");

            // Assert
            _ = resultado.Reemplazos.Should().Be(1);
            _ = PayloadUltimaEscritura().Should().Be($"x{SeparadoresExoticos}y\r\nz\r\nw\r\ntres\r\n");
        }

        [Fact]
        public async Task ReplaceFileContent_ArchivoCrlf_ConRangoYConEdiciones_UsaCrlf()
        {
            // Act
            _ = await _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_windows.txt", "dos", "x\ny", lineaInicio: 2, lineaFin: 2);
            string conRango = PayloadUltimaEscritura();
            _ = await _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_windows.txt", ediciones: [new EdicionTexto("uno\ndos", "a\nb"), new EdicionTexto("tres", "c\nd")]);
            string conEdiciones = PayloadUltimaEscritura();

            // Assert
            _ = conRango.Should().Be("uno\r\nx\r\ny\r\ntres\r\n");
            _ = conEdiciones.Should().Be("a\r\nb\r\nc\r\nd\r\n");
        }

        // Un '\r' suelto es contenido, no un salto: un archivo con todos sus saltos en CRLF y un '\r' suelto sigue siendo CRLF.
        [Fact]
        public async Task ReplaceFileContent_ArchivoCrlfConUnCrSuelto_SigueSiendoCrlf()
        {
            // Act
            ResultadoEscritura resultado = await _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_crlf_cr.txt", "uno\ndos", "a\nb");

            // Assert
            _ = resultado.Reemplazos.Should().Be(1);
            _ = PayloadUltimaEscritura().Should().Be("a\r\nb\rmas\r\ntres\r\n");
        }

        [Theory]
        [InlineData(2, null)]
        [InlineData(null, 4)]
        public async Task ReplaceFileContent_SoloUnLimiteDelRango_LanzaErrorClaro(int? inicio, int? fin)
        {
            // Act & Assert
            NativeSshException error = (await FluentActions.Awaiting(() => _herramientas.ReemplazarContenidoArchivoAsync("servidor", "archivo_prueba.txt", "linea 3", "otra", inicio, fin))
                .Should().ThrowAsync<NativeSshException>()).Which;
            _ = error.Message.Should().Contain("lineaInicio y lineaFin");
            _ = _fabrica.Ultima.Should().BeNull();
        }

        // El 79 sin anuncios: el mensaje dice que el proceso de native_ssh no recibió entero lo que se le mandó y que no hizo
        // nada; la causa, como posible (antes, el 2 de 'bash --posix' con las causas de una función exportada, que ya no
        // existen: el lanzador es un 'env -i bash').
        [Theory]
        [InlineData(false, "No se ha modificado 'a.txt'.")]
        [InlineData(true, "No se ha anexado nada a 'a.txt'.")]
        public void MensajeEnvioHerramientaIncompleto_DiceQueNoHizoNadaYLaCausaComoPosible(bool isAnexar, string nadaHecho)
        {
            // Act
            string mensaje = HerramientasSsh.MensajeEnvioHerramientaIncompleto("a.txt", isAnexar);

            // Assert
            _ = mensaje.Should().Contain("no recibió entero").And.Contain("Causa posible").And.Contain(nadaHecho).And.NotContain("orden interna especial");
        }
    }
}
