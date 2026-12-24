using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Sesion
{
    // La carrera del sello: una petición que se liga a los secretos de su sesión con ella abierta y se registra después de que
    // ssh_disconnect la sellara y liberara (las dos pasadas de GestorSesiones.LiberarSecretos caen entre ligar y registrar).
    // Antes quedaba en el registro 30 min sin sellar con la sesión ya liberada: lo que guardaba (la descripción, el comando,
    // las rutas de su transferencia) seguía en claro en memoria, y ssh_status daba el origen de la transferencia en claro.
    // Las dos capas se prueban por separado:
    // - el origen: ligar y registrar no dejan hueco frente al sello (por el gestor, con el gancho entre las dos cosas, donde se
    //   ejecuta el ssh_disconnect entero), y todo final de una petición liberada sin sellar la sella;
    // - la salida: con el estado ya armado a mano (ligada con la sesión abierta, liberada y registrada, sin el gestor), todo lo
    //   que una respuesta compone de ella sale como la marca, también si el origen fallara.
    // En el proceso de pruebas, con una conexión falsa y el filtro de las respuestas (FiltroPrueba).
    public sealed partial class CarreraDelSelloTests
    {
        private const string Secreto = "Zq8Wx3Kv-Pn7Jt4Ry";
        private const string Marcador = "carrera_sello";

        // El del estado armado a mano: otro que el de la sesión del gestor, que sigue abierta y taparía el suyo en la respuesta.
        private const string Armado = "Lb5Rn2Ty-Hq9Wd3Xs";

        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(20);

        // EjecutarEnSesion (el borrado del temporal de una escritura volcada): ssh_disconnect sella y libera entre ligarla y
        // registrarla. La petición queda sellada: ni su descripción ni su comando guardan la ruta del servidor en claro, y las
        // respuestas no la dan.
        [Fact]
        public async Task Origen_EjecutarEnSesion_LiberadaEntreLigarYRegistrar_QuedaSellada()
        {
            // Arrange
            await using Entorno e = new();

            // Act
            Peticion creada = e.ConLaCarrera(() => e.Gestor.EjecutarEnSesion(e.Sesion, $"rm -f '/srv/{Secreto}/.ns_tmp'", TimeSpan.FromSeconds(30), herramienta: "ssh_write_file", herramientaEscritura: "ssh_write_file", descripcion: $"[ssh_write_file] /srv/{Secreto}/volcado.bin ({Marcador})", grupo: Guid.NewGuid()));
            await EsperasPrueba.EsperarHastaAsync(() => creada.Finalizacion.IsCompleted, Limite);

            // Assert
            await e.ComprobarSelladaAsync(creada);
        }

        // Encolar (lo de una herramienta por el shell en la sesión del destino): la misma carrera.
        [Fact]
        public async Task Origen_Encolar_LiberadaEntreLigarYRegistrar_QuedaSellada()
        {
            // Arrange
            await using Entorno e = new();

            // Act
            Peticion creada = e.ConLaCarrera(() => e.Gestor.Ejecutar("ana@servidor", $"cat '/srv/{Secreto}/f'", TimeSpan.FromSeconds(30), herramienta: "ssh_write_file", herramientaEscritura: "ssh_write_file", descripcion: $"[ssh_write_file] /srv/{Secreto}/f ({Marcador})"));
            await EsperasPrueba.EsperarHastaAsync(() => creada.Finalizacion.IsCompleted, Limite);

            // Assert
            await e.ComprobarSelladaAsync(creada);
        }

        // RegistrarTransferencia (ssh_download_file con la ruta que resolvió el servidor): la misma carrera, con la transferencia
        // aún en curso (nada la termina ni la sella después). Antes ssh_status daba su origen en claro.
        [Fact]
        public async Task Origen_RegistrarTransferencia_LiberadaEntreLigarYRegistrar_QuedaSellada()
        {
            // Arrange
            await using Entorno e = new();
            SesionDeLlamada llamada = e.Gestor.Atar("ana@servidor");
            EstadoTransferencia transferencia = new("ssh_download_file", $"/srv/{Secreto}/datos_{Marcador}.bin", "/tmp/local.bin", TimeProvider.System);

            // Act
            Peticion creada = e.ConLaCarrera(() => e.Gestor.RegistrarTransferencia(llamada, transferencia, TimeSpan.FromSeconds(30), Guid.NewGuid()));
            // Como la transferencia real: al cancelarla (ssh_cancel), publica su final.
            using CancellationTokenRegistration alCancelar = creada.TokenInterrupcion.Register(() => _ = creada.TryFinalizarConTexto(EstadoPeticionEnum.Cancelado, 130, "Cancelada.", null));

            // Assert
            try
            {
                _ = creada.Estado.Should().Be(EstadoPeticionEnum.Ejecutando, "precondición: la transferencia sigue en curso");
                await e.ComprobarSelladaAsync(creada, transferencia.Origen);
            }
            finally
            {
                _ = creada.TryFinalizarConTexto(EstadoPeticionEnum.Cancelado, 130, "fin de la prueba", null);
            }
        }

        // Cualquier final de una petición ligada con la sesión abierta y liberada sin sellar la sella: lo que guarda (la
        // descripción y el comando, con la ruta del servidor) deja de estar en claro durante los 30 min que el registro la
        // conserva. Antes solo lo hacía el final con texto de una transferencia; los demás la dejaban así.
        [Theory]
        [InlineData("TryFinalizar")]
        [InlineData("TryFinalizarErrorInterno")]
        [InlineData("TryRechazarOtraSesion")]
        [InlineData("TryRechazarSoloLectura")]
        [InlineData("SolicitarCancelacion")]
        [InlineData("PublicarFinalReservado")]
        public void Final_LiberadaSinSellar_LaSella(string final)
        {
            // Arrange
            (Peticion peticion, SecretosSesion secretos) = LigadaAbierta(new Peticion(Destino(), $"rm -f '/srv/{Armado}/.ns_tmp'", TimeSpan.FromSeconds(30), 65536, TimeProvider.System) { Herramienta = "ssh_write_file", Descripcion = $"[ssh_write_file] /srv/{Armado}/f" }, isTaparEnLaSalida: false);
            secretos.Liberar();

            // Act
            bool isTerminada = final switch
            {
                "TryFinalizar" => peticion.TryFinalizar(EstadoPeticionEnum.Cancelado, 130, "La sesión se cerró antes de ejecutar el comando."),
                "TryFinalizarErrorInterno" => peticion.TryFinalizarErrorInterno("Error interno: prueba"),
                "TryRechazarOtraSesion" => peticion.TryRechazarOtraSesion("No se ha enviado: la sesión ya se cerró."),
                "TryRechazarSoloLectura" => peticion.TryRechazarSoloLectura("solo lectura", isSinComprobar: false),
                "SolicitarCancelacion" => peticion.SolicitarCancelacion(),
                _ => peticion.TryReservarFinal(EstadoPeticionEnum.Cancelado, 130, "reservado") && peticion.PublicarFinalReservado()
            };

            // Assert
            using (new AssertionScope())
            {
                _ = isTerminada.Should().BeTrue("precondición");
                _ = Sellada(peticion).Should().BeTrue();
                _ = DescripcionEnMemoria(peticion).Should().NotContain(Armado);
                _ = peticion.Comando.Should().NotContain(Armado);
            }
        }

        // La salida, sin el origen: ssh_status cita las rutas, la verificación y el resultado de una transferencia liberada sin
        // sellar (el estado de la carrera, armado a mano), y no pasaban por nada que mirara la sesión: salían en claro.
        [Fact]
        public async Task Salida_TransferenciaLiberadaSinSellar_SshStatusNoDaNadaEnClaro()
        {
            // Arrange
            await using Entorno e = new();
            EstadoTransferencia transferencia = new("ssh_upload_file", "/tmp/local.bin", $"/srv/{Armado}/remoto.bin", TimeProvider.System);
            string descripcion = $"[ssh_upload_file] {transferencia.Origen} -> {transferencia.Destino}";
            (Peticion peticion, SecretosSesion secretos) = LigadaAbierta(new Peticion(Destino(), descripcion, TimeSpan.FromSeconds(30), 65536, TimeProvider.System) { Herramienta = "ssh_upload_file", Descripcion = descripcion, Transferencia = transferencia }, isTaparEnLaSalida: true);
            _ = peticion.TryMarcarEjecutando();
            transferencia.Verificacion = $"sha256 de /srv/{Armado}/remoto.bin";
            transferencia.FijarResultado($"Subido a /srv/{Armado}/remoto.bin");
            secretos.Liberar();
            e.Registro.Registrar(peticion);

            // Act
            string estado = TextoDe(await FiltroPrueba.PorElFiltro(() => Task.FromResult(ComoJson(e.H.Estado(null)))));

            // Assert
            using (new AssertionScope())
            {
                _ = estado.Should().Contain(peticion.IdTexto, "precondición: ssh_status la lista");
                _ = estado.Should().Contain("\"transferencias\"", "precondición: con su transferencia");
                _ = estado.Should().NotContain(Armado);
            }
        }

        // La salida, sin el origen: ssh_output de un ssh_exec con guardarSalida liberado sin sellar cita el archivo que dio el
        // servidor (la marca A), y el aviso lo repite. Antes salían en claro.
        [Fact]
        public async Task Salida_GuardarSalidaLiberadaSinSellar_SshOutputNoDaElArchivoEnClaro()
        {
            // Arrange
            await using Entorno e = new();
            Guid nonce = Guid.NewGuid();
            (Peticion peticion, SecretosSesion secretos) = LigadaAbierta(new Peticion(Destino(), "cat f", TimeSpan.FromSeconds(30), 65536, TimeProvider.System, marcaGuardado: nonce), isTaparEnLaSalida: true);
            _ = peticion.TryMarcarEjecutando();
            string ruta = Convert.ToBase64String(Encoding.UTF8.GetBytes($"/tmp/native_ssh-ana/{Armado}/salida.out"));
            peticion.FiltroGuardado!.Escribir(Encoding.UTF8.GetBytes($"__NSG_{nonce:N}_A_{ruta}__\n"));
            _ = peticion.TryFinalizar(EstadoPeticionEnum.Error, -1, null);
            secretos.Liberar();
            e.Registro.Registrar(peticion);

            // Act
            string salida = await ErrorOLlamada(() => e.H.LeerSalidaAsync(peticion.IdTexto));

            // Assert
            using (new AssertionScope())
            {
                _ = peticion.InformeGuardado!.Archivo.Should().Contain(Armado, "precondición: el informe lo guarda sin sellar");
                _ = salida.Should().Contain("\"archivo\"", "precondición: la respuesta cita el archivo");
                _ = salida.Should().NotContain(Armado);
            }
        }

        // La salida, sin el origen: el aviso de antipatrón de ssh_output cita el archivo del comando, que se compone del comando
        // guardado de la petición liberada sin sellar. Antes salía en claro.
        [Fact]
        public async Task Salida_ComandoLiberadoSinSellar_SshOutputNoLoCitaEnClaro()
        {
            // Arrange
            await using Entorno e = new();
            (Peticion peticion, SecretosSesion secretos) = LigadaAbierta(new Peticion(Destino(), $"cat /srv/{Armado}/.env", TimeSpan.FromSeconds(30), 65536, TimeProvider.System), isTaparEnLaSalida: true);
            _ = peticion.TryMarcarEjecutando();
            _ = peticion.TryFinalizar(EstadoPeticionEnum.Completado, 0, null);
            secretos.Liberar();
            e.Registro.Registrar(peticion);

            // Act
            string salida = await ErrorOLlamada(() => e.H.LeerSalidaAsync(peticion.IdTexto));

            // Assert
            _ = salida.Should().NotContain(Armado);
        }

        // La salida, sin el origen: la descripción en ssh_status y en el texto de una petición interna (MensajePeticionInterna),
        // recién registrada y tras terminarla como el camino real (TryFinalizar Cancelado). La tapa la sesión que da
        // Peticion.DescripcionParaCitar, y es la única capa en este camino (sin ella, en claro).
        [Fact]
        public async Task Salida_DescripcionLiberadaSinSellar_NoSaleEnClaro()
        {
            // Arrange
            await using Entorno e = new();
            (Peticion peticion, SecretosSesion secretos) = LigadaAbierta(new Peticion(Destino(), "[ssh_write_file] x", TimeSpan.FromSeconds(10), 65536, TimeProvider.System) { Herramienta = "ssh_write_file", Descripcion = $"[ssh_write_file] /home/{Armado}/x" }, isTaparEnLaSalida: false);
            secretos.Liberar();
            e.Registro.Registrar(peticion);

            // Act
            string recien = TextoDe(await FiltroPrueba.PorElFiltro(() => Task.FromResult(ComoJson(e.H.Estado(null)))));
            string interna = HerramientasSsh.MensajePeticionInterna(peticion, "ssh_write_file", "prueba", peticion.Estado);
            _ = peticion.TryFinalizar(EstadoPeticionEnum.Cancelado, 130, "La sesión se cerró antes de ejecutar el comando.");
            string terminada = TextoDe(await FiltroPrueba.PorElFiltro(() => Task.FromResult(ComoJson(e.H.Estado(null)))));

            // Assert
            using (new AssertionScope())
            {
                _ = recien.Should().Contain(peticion.IdTexto, "precondición: ssh_status la lista");
                foreach (string texto in (string[])[recien, interna, terminada])
                    _ = texto.Should().NotContain(Armado);
            }
        }

        // La salida, sin el origen: un aviso que cita el texto del servidor, guardado con la sesión abierta y con ella liberada
        // después sin sellar, sale tapado en ssh_output. Lo fija quien lo guarda (Peticion.TaparAviso): el aviso final se cita tal
        // como se guardó.
        [Fact]
        public async Task Salida_AvisoLiberadoSinSellar_SshOutputNoLoDaEnClaro()
        {
            // Arrange
            await using Entorno e = new();
            (Peticion peticion, SecretosSesion secretos) = LigadaAbierta(new Peticion(Destino(), "ls", TimeSpan.FromSeconds(30), 65536, TimeProvider.System), isTaparEnLaSalida: true);
            _ = peticion.TryMarcarEjecutando();
            _ = peticion.TryFinalizar(EstadoPeticionEnum.Error, -1, $"El directorio /srv/{Armado} ya no existe.");
            secretos.Liberar();
            e.Registro.Registrar(peticion);

            // Act
            string salida = await ErrorOLlamada(() => e.H.LeerSalidaAsync(peticion.IdTexto));

            // Assert
            using (new AssertionScope())
            {
                _ = salida.Should().Contain("\"aviso\"", "precondición: la respuesta cita el aviso");
                _ = salida.Should().NotContain(Armado);
            }
        }

        private static (Peticion Peticion, SecretosSesion Secretos) LigadaAbierta(Peticion peticion, bool isTaparEnLaSalida)
        {
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Armado));
            peticion.UsarSecretosSesion(secretos, isTaparEnLaSalida);
            return (peticion, secretos);
        }

        private static DestinoSsh Destino()
        {
            _ = DestinoSsh.TryParse("ana@servidor", "ana", out DestinoSsh destino);
            return destino;
        }

        private static bool Sellada(Peticion peticion) => (bool)typeof(Peticion).GetField("_isSellada", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(peticion)!;

        private static string DescripcionEnMemoria(Peticion peticion) => (string?)typeof(Peticion).GetField("_descripcion", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(peticion) ?? string.Empty;

        private static async Task<string> ErrorOLlamada(Func<Task<CallToolResult>> llamada)
        {
            try
            {
                return TextoDe(await FiltroPrueba.PorElFiltro(llamada));
            }
            catch (NativeSshException ex)
            {
                return ex.Message;
            }
        }

        private static CallToolResult ComoJson<T>(T valor) =>
            new() { Content = [new TextContentBlock { Text = JsonSerializer.Serialize(valor, ContextoJsonNativeSsh.OpcionesHerramientas) }] };

        private static string TextoDe(CallToolResult resultado) =>
            string.Join("\n", resultado.Content.OfType<TextContentBlock>().Select(b => b.Text));

        // Un gestor con una sesión del destino 'ana@servidor' (sin conectar) con un secreto registrado, y el gancho entre ligar y
        // registrar: en la petición de la prueba (su descripción lleva el marcador), una vez, ejecuta ahí el ssh_disconnect
        // entero de esa sesión (sus dos pasadas del sello y la liberación).
        private sealed class Entorno : IAsyncDisposable
        {
            private Action<Peticion>? _alRegistrar;

            public Entorno()
            {
                OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana", AntesDeRegistrarPeticionPrueba = p => _alRegistrar?.Invoke(p) };
                Registro = new RegistroPeticiones(opciones, TimeProvider.System);
                Gestor = new GestorSesiones(new FabricaFalsa(_ => new RespuestaFalsa("ok\n", 0)), new LimitadorConexiones(opciones, TimeProvider.System), Registro, opciones, TimeProvider.System, NullLoggerFactory.Instance);
                H = new HerramientasSsh(Gestor, opciones);
                Sesion = Gestor.ObtenerSesion("ana@servidor");
                _ = Sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            }

            public RegistroPeticiones Registro { get; }

            public GestorSesiones Gestor { get; }

            public HerramientasSsh H { get; }

            public SesionShell Sesion { get; }

            // 'crear' con el ssh_disconnect entero entre ligar su petición y registrarla.
            public Peticion ConLaCarrera(Func<Peticion> crear)
            {
                int disparado = 0;
                bool isLiberadaAlRegistrar = false;
                _alRegistrar = p =>
                {
                    if (!p.Descripcion.Contains(Marcador, StringComparison.Ordinal) || Interlocked.Exchange(ref disparado, 1) != 0)
                        return;
                    _ = Task.Run(() => H.DesconectarAsync("ana@servidor")).Wait(Limite);
                    isLiberadaAlRegistrar = Sesion.Secretos.IsLiberado;
                };
                try
                {
                    Peticion creada = crear();
                    _ = disparado.Should().Be(1, "precondición: el gancho se ejecutó");
                    _ = isLiberadaAlRegistrar.Should().BeTrue("precondición: la sesión se liberó entre ligar y registrar");
                    return creada;
                }
                finally
                {
                    _alRegistrar = null;
                }
            }

            // Sellada en memoria (ni la descripción ni el comando guardan el secreto, ni 'enMemoria', lo que guarda su transferencia)
            // y sin él en ssh_status, ssh_output ni ssh_cancel.
            public async Task ComprobarSelladaAsync(Peticion creada, string? enMemoria = null)
            {
                string estado = TextoDe(await FiltroPrueba.PorElFiltro(() => Task.FromResult(ComoJson(H.Estado(null)))));
                string output = await ErrorOLlamada(() => H.LeerSalidaAsync(creada.IdTexto));
                string cancel = await ErrorOLlamada(() => H.CancelarAsync(creada.IdTexto));
                using (new AssertionScope())
                {
                    _ = Sellada(creada).Should().BeTrue("ligar y registrar no dejan hueco frente al sello");
                    _ = DescripcionEnMemoria(creada).Should().NotContain(Secreto);
                    _ = creada.Comando.Should().NotContain(Secreto);
                    _ = (enMemoria ?? string.Empty).Should().NotContain(Secreto, "sellada, lo que guarda su transferencia tampoco");
                    _ = estado.Should().Contain(creada.IdTexto, "precondición: ssh_status la lista");
                    foreach (string respuesta in (string[])[estado, output, cancel])
                        _ = respuesta.Should().NotContain(Secreto);
                }
            }

            public ValueTask DisposeAsync() => Gestor.DisposeAsync();
        }
    }
}
