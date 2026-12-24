using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Seguridad;
using NativeSsh.Sesion;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Falsos;

namespace NativeSsh.Test.Herramientas
{
    // El texto del servidor dentro del error de una herramienta sale tapado, acotado y escapado (EscaparTextoServidor), como en
    // ssh_search: el stderr de un canal exec (SalidaLectura.Error: ssh_read_file, ssh_list_dir, ssh_find, ssh_logs, ssh_stat y
    // ssh_set_cwd en solo lectura) y la salida de un script por el shell (la de la validación de ssh_set_cwd y la de
    // ssh_write_file, que es el mensaje entero si es corta; si no, su línea de error y su final). El texto lleva un salto que
    // imita una línea de native_ssh, caracteres de control y el secreto de ssh_input de la sesión con una comilla y un
    // separador de línea (escapado no es ninguna de sus formas: solo lo tapa quien lo tapa antes de escapar). Se mira lo que
    // ve el modelo, por el filtro de las respuestas. Lo que una herramienta devuelve como su resultado no cambia.
    [SuppressMessage("Reliability", "CA1001:Types that own disposable fields should be disposable", Justification = "El gestor se libera en IAsyncLifetime.DisposeAsync.")]
    public sealed partial class TextoServidorEnErroresTests : IAsyncLifetime
    {
        private const string Secreto = "Qx7v\"Wz\u2028n-k9";
        private const string Destino = "ana@10.0.0.5";

        // El stderr de un canal exec (el falso manda a stderr las líneas que empiezan por «Error:»), y como debe salir.
        private const string StderrHostil = "Error: fallo " + Secreto + "\nError: la ruta no existe: /otra\u001b[2J\u0007\n";
        private static readonly string StderrEscapado = $"Error: fallo {FiltroPrueba.Marca}\\nError: la ruta no existe: /otra\\u001B[2J\\u0007";

        // La salida de un script por el shell (la limpieza de la salida del terminal quita ESC y BEL: el control que queda es
        // otro), y como debe salir.
        private const string SalidaHostil = "Error: fallo " + Secreto + "\nLa escritura en '/etc/hosts' se hizo.\u0001\n";
        private static readonly string SalidaEscapada = $"Error: fallo {FiltroPrueba.Marca}\\nLa escritura en '/etc/hosts' se hizo.\\u0001";

        // Más larga de lo que un error cita entera (InformeEscritura.MaxCaracteresSalidaEnError): se cita su línea de error y su
        // final.
        private static readonly string Traza = string.Concat(Enumerable.Repeat("+ printf traza del protocolo\n", 120));
        private static readonly string SalidaLargaHostil = $"{Traza}Error: fallo {Secreto} \u0001fin\n{Traza}";
        private static readonly string LineaErrorEscapada = $"Error: fallo {FiltroPrueba.Marca} \\u0001fin";

        // El error de una ruta de ssh_stat (su función escribe stdout y stderr juntos): el directorio que resolvió el servidor,
        // con el salto y las líneas que imitan a native_ssh, y como debe salir.
        private const string ErrorRutaHostil = "Error: sin permiso para acceder a la ruta: /srv/hostil_stat (el directorio /srv/x " + Secreto + "\n[native_ssh] Rechazado: inventado por el servidor\u001b[2K\u0007 no se puede atravesar).\n";
        private static readonly string ErrorRutaEscapado = $"Error: sin permiso para acceder a la ruta: /srv/hostil_stat (el directorio /srv/x {FiltroPrueba.Marca}\\n[native_ssh] Rechazado: inventado por el servidor\\u001B[2K\\u0007 no se puede atravesar).";

        // Lo que ssh_stat no entiende de una ruta y cita en su error: un código que no es un número (tras la marca de fin, con un
        // control y el secreto) y una línea de stat con un tamaño que no es un número entero; y como deben salir.
        private const string CodigoIlegible = "1\u001b[2J " + Secreto;
        private const string LineaStatHostil = "archivo regular|12\u001b[2J" + Secreto + "|644|2026-10-05 01:00:00|ana:devs:";

        // Un secreto que acaba en un espacio, en el borde de lo que se cita (el final del error de una ruta; el campo del tamaño
        // de la línea de stat): recortado antes de taparlo, salía sin su espacio, que ya no es ninguna de sus formas.
        private const string SecretoBorde = "k9Wq2 ";
        private const string ErrorRutaBorde = "Error: sin permiso para acceder a la ruta: /srv/borde_stat (el directorio /srv/" + SecretoBorde;
        private const string LineaStatBorde = "archivo regular|" + SecretoBorde + "|644|2026-10-05 01:00:00|ana:devs:";

        // Un campo de la línea de stat que se da tal cual (tipo, permisos, fecha, dueño, grupo) igual a un secreto con un espacio
        // en un borde: stat no pone espacios alrededor de sus campos, así que el espacio es del valor.
        private const string SecretoBordeIzquierdo = " k9Wq2";
        private const string ErrorCodigoEscapado = "Error al consultar metadatos de '/srv/hostil_codigo' (código ilegible: '1\\u001B[2J " + FiltroPrueba.Marca + "').";
        // Un enlace cuyo readlink falló: la marca de su error y el error (con un control y el secreto).
        private const string EnlaceHostil = "enlace simbólico|12|777|2026-10-05 01:00:00|ana:devs:\n{SINDESTINO}readlink: /srv/\u001b[2J" + Secreto + ": No such file or directory\n";
        private const string ErrorEnlaceEscapado = "Error al consultar metadatos de '/srv/hostil_enlace': es un enlace simbólico, pero no se pudo leer su destino ('readlink: /srv/\\u001B[2J" + FiltroPrueba.Marca + ": No such file or directory\\n'). Puede que lo cambiaran o lo borraran mientras se consultaba: vuelve a consultar la ruta.";
        // El destino de un enlace (con un control y el secreto) detrás de algo que no es un enlace.
        private const string DestinoHostil = "archivo regular|12|644|2026-10-05 01:00:00|ana:devs:\n{DESTINO}/srv/\u001b[2J" + Secreto + "\n";
        private const string ErrorDestinoEscapado = "Error al consultar metadatos de '/srv/hostil_destino': su tipo es 'archivo regular', pero detrás llegó '/srv/\\u001B[2J" + FiltroPrueba.Marca + "\\n', que no corresponde a ese tipo. Puede que lo cambiaran mientras se consultaba: vuelve a consultar la ruta.";
        // Un dueño de otra fuente de cuentas con un secreto con ':' dentro y un salto detrás ('Vt3n:B8cX5q:' y 'Z'): la primera
        // línea pasa la comprobación y lo partía en dos campos sin tapar.
        private const string SecretoDosPuntos = "Vt3n:B8cX5q";
        private const string NombrePartido = "archivo regular|12|644|2026-10-05 01:00:00|" + SecretoDosPuntos + ":\nZ:devs:\n";
        private const string ErrorTamanoEscapado = "Error al consultar metadatos de '/srv/hostil_tamano': stat dio un tamaño que no es un número entero ('12\\u001B[2J" + FiltroPrueba.Marca + "'; su línea: 'archivo regular|12\\u001B[2J" + FiltroPrueba.Marca + "|644|2026-10-05 01:00:00|ana:devs:').";

        private readonly FabricaFalsa _fabrica = new(Guion) { DireccionRemota = _ => IPAddress.Parse("10.0.0.5") };
        // La bandeja de ssh_logs con guardarLocal.
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_textoservidor_{Guid.NewGuid():N}")).FullName;
        private GestorSesiones? _gestor;

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            if (_gestor is not null)
                await _gestor.DisposeAsync();
            Directory.Delete(_directorio, recursive: true);
        }

        private static RespuestaFalsa Guion(string comando) =>
            comando == "pregunta" ? new("¿Nombre? ", 0, ComportamientoFalsoEnum.PideEntrada)
            : comando.Contains("hostil_canal", StringComparison.Ordinal) ? new(StderrHostil, 1)
            : comando.Contains("hostil_stat", StringComparison.Ordinal) ? MetadatosFalsos.Responder(comando, static ruta => ruta.Contains("hostil_stat", StringComparison.Ordinal) ? (ErrorRutaHostil, 1) : ("archivo regular|2048|644|2026-10-05 01:00:00|ana:devs:\n", 0))
            : comando.Contains("hostil_codigo", StringComparison.Ordinal) ? ConCodigoIlegible(MetadatosFalsos.Responder(comando, static _ => (string.Empty, 1)))
            : comando.Contains("hostil_tamano", StringComparison.Ordinal) ? MetadatosFalsos.Responder(comando, static _ => (LineaStatHostil + "\n", 0))
            : comando.Contains("hostil_enlace", StringComparison.Ordinal) ? MetadatosFalsos.Responder(comando, static _ => (EnlaceHostil, 0))
            : comando.Contains("hostil_destino", StringComparison.Ordinal) ? MetadatosFalsos.Responder(comando, static _ => (DestinoHostil, 0))
            : comando.Contains("nombre_partido", StringComparison.Ordinal) ? MetadatosFalsos.Responder(comando, static _ => (NombrePartido, 0))
            : comando.Contains("borde_stat", StringComparison.Ordinal) ? MetadatosFalsos.Responder(comando, static _ => (ErrorRutaBorde, 1))
            : comando.Contains("borde_tamano", StringComparison.Ordinal) ? MetadatosFalsos.Responder(comando, static _ => (LineaStatBorde + "\n", 0))
            : comando.Contains("campo_dueno", StringComparison.Ordinal) ? MetadatosFalsos.Responder(comando, static _ => ("archivo regular|12|644|2026-10-05 01:00:00|" + SecretoBorde + ":devs:\n", 0))
            : comando.Contains("campo_grupo", StringComparison.Ordinal) ? MetadatosFalsos.Responder(comando, static _ => ("archivo regular|12|644|2026-10-05 01:00:00|ana:" + SecretoBordeIzquierdo + ":\n", 0))
            : comando.Contains("campo_permisos", StringComparison.Ordinal) ? MetadatosFalsos.Responder(comando, static _ => ("archivo regular|12|" + SecretoBordeIzquierdo + "|2026-10-05 01:00:00|ana:devs:\n", 0))
            : comando.Contains("campo_fecha", StringComparison.Ordinal) ? MetadatosFalsos.Responder(comando, static _ => ("archivo regular|12|644|" + SecretoBorde + "|ana:devs:\n", 0))
            : comando.Contains("campo_tipo", StringComparison.Ordinal) ? MetadatosFalsos.Responder(comando, static _ => (SecretoBorde + "|12|644|2026-10-05 01:00:00|ana:devs:\n", 0))
            : comando.Contains("hostil_largo", StringComparison.Ordinal) ? new(SalidaLargaHostil, 1)
            : comando.Contains("hostil_colgado", StringComparison.Ordinal) ? new(SalidaHostil, 0, ComportamientoFalsoEnum.Colgado)
            : comando.Contains("hostil_shell", StringComparison.Ordinal) ? new(SalidaHostil, 1)
            : comando.Contains("hostil_relativo", StringComparison.Ordinal) ? RutaRelativaHostil(comando)
            : comando.Contains("hostil_absoluto", StringComparison.Ordinal) ? RutaAbsolutaConSecreto(comando)
            : comando.Contains("hostil_senal", StringComparison.Ordinal) ? SenalHostil(comando)
            : new($"eco:{comando}\n", 0);

        public static TheoryData<string> HerramientasDeLectura => ["ssh_read_file", "ssh_list_dir", "ssh_find", "ssh_logs", "ssh_stat"];

        // SalidaLectura.Error: el stderr del script, en el error de cada herramienta de lectura.
        [Theory]
        [MemberData(nameof(HerramientasDeLectura))]
        public async Task Lectura_StderrDelServidorEnElError_SaleTapadoYEscapado(string herramienta)
        {
            // Arrange
            HerramientasSsh h = Crear();
            await RegistrarSecretoAsync(h);

            // Act
            string error = await ErrorPorElFiltroAsync(herramienta switch
            {
                "ssh_read_file" => async () => _ = await h.LeerArchivoAsync(Destino, "/srv/hostil_canal.txt"),
                "ssh_list_dir" => async () => _ = await h.ListarDirectoriosAsync(Destino, "/srv/hostil_canal"),
                "ssh_find" => async () => _ = await h.BuscarPorNombreAsync(Destino, "*.conf", "/srv/hostil_canal"),
                "ssh_logs" => async () => _ = await h.LeerLogsAsync(Destino, "systemd", "hostil_canal"),
                "ssh_stat" => async () => ExigirSinError(await h.ConsultarMetadatosHerramientaAsync(Destino, "/srv/hostil_canal")),
                _ => throw new ArgumentOutOfRangeException(nameof(herramienta))
            });

            // Assert
            AfirmarEscapado(error, StderrEscapado);
        }

        // ssh_stat: el error de una ruta (el contenido de su función, que no pasa por SalidaLectura.Error), en el error de la
        // herramienta con una ruta y en el campo 'error' de su entrada con varias.
        [Fact]
        public async Task Stat_ErrorDeUnaRuta_SaleTapadoYEscapado_ConUnaRutaYConVarias()
        {
            // Arrange
            HerramientasSsh h = Crear();
            await RegistrarSecretoAsync(h);

            // Act
            string una = await ErrorPorElFiltroAsync(async () => ExigirSinError(await h.ConsultarMetadatosHerramientaAsync(Destino, "/srv/hostil_stat")));
            CallToolResult varias = await FiltroPrueba.PorElFiltro(() => h.ConsultarMetadatosHerramientaAsync(Destino, rutas: ["/srv/bien.txt", "/srv/hostil_stat"]));
            ResultadoMetadatosVarios entradas = JsonSerializer.Deserialize<ResultadoMetadatosVarios>(varias.Content.OfType<TextContentBlock>().First().Text, ContextoJsonNativeSsh.OpcionesHerramientas)!;

            // Assert
            AfirmarEscapado(una, ErrorRutaEscapado);
            _ = entradas.Entradas[0].Error.Should().BeNull();
            AfirmarEscapado(entradas.Entradas[1].Error!, ErrorRutaEscapado);
        }

        // ssh_stat: el texto del servidor que cita el error de una ruta cuando no lo entiende (un código que no es un número; un
        // tamaño que no es un número entero, con su línea de stat; el error de un readlink que falló; el destino de un enlace en lo que
        // no lo es), tapado y escapado.
        [Theory]
        [InlineData("/srv/hostil_codigo", ErrorCodigoEscapado)]
        [InlineData("/srv/hostil_tamano", ErrorTamanoEscapado)]
        [InlineData("/srv/hostil_enlace", ErrorEnlaceEscapado)]
        [InlineData("/srv/hostil_destino", ErrorDestinoEscapado)]
        public async Task Stat_TextoIlegibleDelServidor_SaleTapadoYEscapado(string ruta, string esperado)
        {
            // Arrange
            HerramientasSsh h = Crear();
            await RegistrarSecretoAsync(h);

            // Act
            string error = await ErrorPorElFiltroAsync(async () => ExigirSinError(await h.ConsultarMetadatosHerramientaAsync(Destino, ruta)));

            // Assert
            AfirmarEscapado(error, esperado);
        }

        // ssh_stat: stat da más de una línea porque un nombre lleva un salto (y un secreto con ':' dentro): el error cita lo que dio
        // stat con el secreto entero tapado, nunca sus dos mitades, y escapado.
        [Fact]
        public async Task Stat_NombreConSaltoYUnSecretoDentro_ElErrorLoTapaEntero()
        {
            // Arrange
            HerramientasSsh h = Crear();
            await RegistrarSecretoAsync(h, SecretoDosPuntos);

            // Act
            string error = await ErrorPorElFiltroAsync(async () => ExigirSinError(await h.ConsultarMetadatosHerramientaAsync(Destino, "/srv/nombre_partido")));

            // Assert
            using (new AssertionScope())
            {
                _ = error.Should().Contain("stat dio más de una línea").And.Contain(FiltroPrueba.Marca + ":\\nZ:devs:");
                _ = error.Should().NotContain("Vt3n").And.NotContain("B8cX5q").And.NotContain("\n");
            }
        }

        // ssh_stat: un secreto que acaba en un espacio al final del error de una ruta, o como el tamaño de su línea de stat, se tapa
        // antes de recortar los espacios de los lados: recortado antes, salía sin su espacio («k9Wq2»), que no se reconocía.
        [Theory]
        [InlineData("/srv/borde_stat", "(el directorio /srv/" + FiltroPrueba.Marca)]
        [InlineData("/srv/borde_tamano", "('" + FiltroPrueba.Marca + "'; su línea: 'archivo regular|" + FiltroPrueba.Marca + "|644|")]
        public async Task Stat_SecretoConEspacioEnElBordeDeLoQueSeCita_SaleTapado(string ruta, string esperado)
        {
            // Arrange
            HerramientasSsh h = Crear();
            await RegistrarSecretoAsync(h, SecretoBorde);

            // Act
            string error = await ErrorPorElFiltroAsync(async () => ExigirSinError(await h.ConsultarMetadatosHerramientaAsync(Destino, ruta)));

            // Assert
            _ = error.Should().Contain(esperado).And.NotContain("k9Wq2");
        }

        // ssh_stat: un campo de la respuesta (dueño, grupo, permisos, fecha, tipo) igual a un secreto con un espacio en un borde sale
        // tal como lo dio stat, y la frontera tapa el secreto entero. Recortado, salía sin su espacio («k9Wq2»), que no se
        // reconocía.
        [Theory]
        [InlineData("/srv/campo_dueno", SecretoBorde, "propietario")]
        [InlineData("/srv/campo_grupo", SecretoBordeIzquierdo, "grupo")]
        [InlineData("/srv/campo_permisos", SecretoBordeIzquierdo, "permisos")]
        [InlineData("/srv/campo_fecha", SecretoBorde, "fecha")]
        [InlineData("/srv/campo_tipo", SecretoBorde, "tipo")]
        public async Task Stat_CampoQueEsUnSecretoConEspacioEnUnBorde_SaleEnteroYTapado(string ruta, string secreto, string campo)
        {
            // Arrange
            HerramientasSsh h = Crear();
            await RegistrarSecretoAsync(h, secreto);

            // Act
            CallToolResult respuesta = await FiltroPrueba.PorElFiltro(() => h.ConsultarMetadatosHerramientaAsync(Destino, ruta));
            string texto = respuesta.Content.OfType<TextContentBlock>().First().Text;
            ResultadoMetadatos resultado = JsonSerializer.Deserialize<ResultadoMetadatos>(texto, ContextoJsonNativeSsh.OpcionesHerramientas)!;

            // Assert
            string? valor = campo switch
            {
                "propietario" => resultado.Propietario,
                "grupo" => resultado.Grupo,
                "permisos" => resultado.Permisos,
                "fecha" => resultado.UltimaModificacion,
                _ => resultado.Tipo
            };
            using (new AssertionScope())
            {
                _ = valor.Should().Be(FiltroPrueba.Marca);
                _ = texto.Should().NotContain("k9Wq2");
            }
        }

        // SalidaLectura.Error en ssh_set_cwd a un destino de solo lectura (valida por un canal exec, no por el shell).
        [Fact]
        public async Task SetCwdEnSoloLectura_StderrDelServidorEnElError_SaleTapadoYEscapado()
        {
            // Arrange
            HerramientasSsh h = Crear();
            await RegistrarSecretoAsync(h);
            _ = await h.ActivarSoloLectura("10.0.0.5");

            // Act
            string error = await ErrorPorElFiltroAsync(async () => _ = await h.FijarDirectorioAsync(Destino, "/srv/hostil_canal"));

            // Assert
            AfirmarEscapado(error, StderrEscapado);
        }

        // La salida corta de la validación de ssh_set_cwd por el shell: es el error.
        [Fact]
        public async Task SetCwd_SalidaCortaDelScriptEnElError_SaleTapadaYEscapada()
        {
            // Arrange
            HerramientasSsh h = Crear();
            await RegistrarSecretoAsync(h);

            // Act
            string error = await ErrorPorElFiltroAsync(async () => _ = await h.FijarDirectorioAsync(Destino, "/srv/hostil_shell"));

            // Assert
            AfirmarEscapado(error, SalidaEscapada);
        }

        // La salida larga de la validación: su línea de error (buscada antes de escapar) y su final, acotado y escapado.
        [Fact]
        public async Task SetCwd_SalidaLargaDelScriptEnElError_LineaDeErrorYFinalTapadosYEscapados()
        {
            // Arrange
            HerramientasSsh h = Crear();
            await RegistrarSecretoAsync(h);

            // Act
            string error = await ErrorPorElFiltroAsync(async () => _ = await h.FijarDirectorioAsync(Destino, "/srv/hostil_largo"));

            // Assert
            AfirmarEscapado(error, LineaErrorEscapada);
            _ = error.Should().Contain("Salida del script (sus últimos").And.Contain("+ printf traza del protocolo\\n+ printf traza");
        }

        // La validación que no termina en su plazo: el error cita lo que escribió (la salida sin marcadores).
        [Fact]
        public async Task SetCwd_SinTerminar_LaSalidaQueCitaSaleTapadaYEscapada()
        {
            // Arrange
            HerramientasSsh h = Crear(TimeSpan.FromSeconds(1));
            await RegistrarSecretoAsync(h);

            // Act
            string error = await ErrorPorElFiltroAsync(async () => _ = await h.FijarDirectorioAsync(Destino, "/srv/hostil_colgado"));

            // Assert
            AfirmarEscapado(error, SalidaEscapada);
            _ = error.Should().Contain("Salida del script:");
        }

        // ssh_write_file: la salida corta del script es el mensaje de error entero.
        [Fact]
        public async Task Escritura_SalidaCortaDelScript_EsElErrorTapadoYEscapado()
        {
            // Arrange
            HerramientasSsh h = Crear();
            await RegistrarSecretoAsync(h);

            // Act
            string error = await ErrorPorElFiltroAsync(async () => _ = await h.EscribirArchivoAsync(Destino, "/srv/hostil_shell.txt", "contenido", overwrite: true));

            // Assert
            AfirmarEscapado(error, SalidaEscapada);
        }

        // ssh_write_file con la salida larga: su línea de error y su final, acotado y escapado.
        [Fact]
        public async Task Escritura_SalidaLargaDelScript_LineaDeErrorYFinalTapadosYEscapados()
        {
            // Arrange
            HerramientasSsh h = Crear();
            await RegistrarSecretoAsync(h);

            // Act
            string error = await ErrorPorElFiltroAsync(async () => _ = await h.EscribirArchivoAsync(Destino, "/srv/hostil_largo.txt", "contenido", overwrite: true));

            // Assert
            AfirmarEscapado(error, LineaErrorEscapada);
            _ = error.Should().Contain("Salida del script (sus últimos").And.Contain("+ printf traza del protocolo\\n+ printf traza");
        }

        // Lo que ve el modelo: el texto del servidor escapado (y con él el salto que imitaba una línea de native_ssh), el secreto
        // tapado y ningún control crudo.
        // La línea de fin de la ruta con un código que no es un número.
        private static RespuestaFalsa ConCodigoIlegible(RespuestaFalsa respuesta) =>
            respuesta with { Bytes = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(respuesta.Bytes!).Replace("__ 1\n", $"__ {CodigoIlegible}\n", StringComparison.Ordinal)) };

        private static void AfirmarEscapado(string error, string escapado)
        {
            using (new AssertionScope())
            {
                _ = error.Should().Contain(escapado);
                _ = error.Should().NotContain("\n").And.NotContain("\u001b").And.NotContain("\u0007").And.NotContain("\u0001").And.NotContain("\u2028");
                _ = error.Should().NotContain("Qx7v").And.NotContain("n-k9");
            }
        }

        private HerramientasSsh Crear(TimeSpan? timeoutForzado = null)
        {
            OpcionesNativeSsh opciones = new()
            {
                UsuarioPorDefecto = "ana",
                RutaBandeja = Path.Combine(_directorio, "bandeja"),
                SoloLecturaEnSesion = DestinosSoloLectura.VaciaEnSesion(resolver: static (_, _) => Task.FromException<IPAddress[]>(new SocketException((int)SocketError.HostNotFound)))
            };
            _gestor = new GestorSesiones(_fabrica, new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            return new HerramientasSsh(_gestor, opciones) { TimeoutForzado = timeoutForzado };
        }

        // Un secreto de ssh_input en la sesión: un comando que pide entrada y ssh_input con secreto=true, por el filtro.
        private async Task RegistrarSecretoAsync(HerramientasSsh h, string secreto = Secreto)
        {
            ResultadoComando pregunta = await h.EjecutarAsync(Destino, "pregunta", esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarSalidaAsync(_gestor!, pregunta.Id, "¿Nombre?");
            _ = await FiltroPrueba.PorElFiltro(() => h.EnviarEntradaAsync(pregunta.Id, secreto, esperarSegundos: 5, secreto: true));
        }

        // El error de la llamada, como lo ve el modelo: por el filtro de las respuestas (tapa lo que queda), el primer bloque.
        private static async Task<string> ErrorPorElFiltroAsync(Func<Task> llamada)
        {
            CallToolResult respuesta = await FiltroPrueba.PorElFiltro(async () =>
            {
                try
                {
                    await llamada();
                    return new CallToolResult { Content = [new TextContentBlock { Text = "sin error" }] };
                }
                catch (NativeSshException ex)
                {
                    return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = ex.Message }] };
                }
            });
            string texto = respuesta.Content.OfType<TextContentBlock>().First().Text;
            _ = respuesta.IsError.Should().BeTrue(texto);
            return texto;
        }

        // ssh_stat puede dar su error como un resultado de error en lugar de una excepción: su primer bloque es el error.
        private static void ExigirSinError(CallToolResult resultado)
        {
            if (resultado.IsError == true)
                throw new NativeSshException(resultado.Content.OfType<TextContentBlock>().First().Text);
        }
    }
}
