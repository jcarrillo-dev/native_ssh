using System.Linq;
using System.Reflection;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Herramientas.Exec;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Sesion;
using NativeSsh.Test.Buffers;
using NativeSsh.Test.Configuracion;

namespace NativeSsh.Test.Sesion
{
    // Al cerrar su sesión (Peticion.Sellar, antes de que ssh_disconnect libere sus secretos), todo campo de texto de lo que guarda
    // una petición y puede citar una respuesta posterior queda tapado con sus secretos: la petición, su transferencia
    // (EstadoTransferencia) y el informe de guardarSalida (FiltroMarcasGuardado, InformeGuardado). La prueba recorre sus campos
    // por reflexión, pone el secreto en cada campo de texto, sella y mira que no quede en ninguno ni un trozo salvo en los que no
    // se citan, cada uno con su razón: el de su sesión, el de otra sesión abierta (el sello tapa también con las abiertas) y el
    // de su sesión partido por una secuencia de escape (el sello lo ve a través). Un campo de texto nuevo sin sellar, o un campo
    // de un tipo que la prueba no clasifica, la hace fallar; también una excepción que ya no existe. Los secretos son de todo
    // el proceso (SecretosVivos): se liberan al terminar, y la prueba corre sin otras que los usen a la vez.
    [Collection(ColeccionSecretosVivos.Nombre)]
    public sealed class SelladoCampoACampoTests
    {
        private const string Secreto = "SelladoCampo-5Tq8";
        private const string ConSecreto = "antes " + Secreto + " despues";
        private const string DeLaOtra = "OtraCampo-Rv8Kq2Wz";

        // Campos de texto que no se sellan, con su razón (Tipo.campo, el de los auto-propiedades con su nombre).
        private static readonly Dictionary<string, string> SinSellar = new(StringComparer.Ordinal)
        {
            ["Peticion.IdTexto"] = "El id de la petición: 32 hexadecimales que genera native_ssh.",
            ["Peticion.Herramienta"] = "El nombre de la herramienta que la lanzó: un texto de native_ssh.",
            ["Peticion.HerramientaEscritura"] = "El nombre de la herramienta de escritura que la lanzó: un texto de native_ssh.",
            ["Peticion._idComandoQueNoLeyo"] = "El id de otra petición: 32 hexadecimales que genera native_ssh.",
            ["Peticion._mensajeSinSudo"] = "Solo lo cita la herramienta que lanzó la petición, en su propia respuesta, que anota la sesión (la tapa la frontera, y el cierre la espera o la hace fallar cerrada); nada lo lee después.",
            ["Peticion.DirectorioAlEncolar"] = "Solo lo cita ssh_set_cwd en su propia respuesta (MensajeFijacionRechazada), que anota la sesión; nada lo lee después.",
            ["Peticion.HomeExigido"] = "No se cita: solo se compara con el $HOME del shell antes de enviarla (SesionShell.COLA).",
            ["EstadoTransferencia.Herramienta"] = "El nombre de la herramienta de la transferencia: un texto de native_ssh.",
            ["EstadoTransferencia.Via"] = "sftp o exec: un texto de native_ssh.",
            ["EstadoTransferencia.Fase"] = "La fase en que está: un texto de native_ssh.",
        };

        // Campos que no son texto pero lo guardan o lo alcanzan, con por qué no los recorre esta prueba.
        private static readonly Dictionary<string, string> Revisados = new(StringComparer.Ordinal)
        {
            ["Peticion.Salida"] = "La salida, en bytes: la sella PaginadorSalida.Sellar (sus pruebas), no se recorre aquí.",
            ["Peticion.ScriptHerramienta"] = "El script de una herramienta con sus datos, en bytes que se ponen a cero al escribirlos al terminal o al terminar; no se cita.",
            ["Peticion.Destino"] = "El destino resuelto (DestinoSsh): el argumento del modelo y la configuración local, que ssh_status muestra tal cual.",
            ["Peticion.Transferencia"] = "Se recorre aparte (EstadoTransferencia).",
            ["Peticion.FiltroGuardado"] = "Se recorre aparte (FiltroMarcasGuardado e InformeGuardado).",
            ["Peticion.Instantanea"] = "El directorio de la llamada con que se compone el envío (SesionShell.COLA); no lo cita ninguna respuesta.",
            ["Peticion.SesionEsperada"] = "La sesión de la llamada: una referencia, no texto de la petición.",
            ["Peticion.SecretosSesion"] = "Los secretos con que se tapa.",
            ["Peticion.TapadoDeLaCola"] = "El contexto de tapado de la cola: lleva la sesión, no texto.",
            ["Peticion.ContextoTraza"] = "La traza interna de depuración (solo con NATIVE_SSH_DEPURACION): no va a ninguna respuesta.",
            ["Peticion.EtiquetaPrueba"] = "Solo en las pruebas: quién la creó.",
            ["Peticion._anteriorConTecleadoDescartado"] = "Otra petición, que se sella con su propia sesión.",
            ["Peticion._avisoEnCurso"] = "La fuente del aviso de una petición en curso (un texto de native_ssh), que se compone al leerlo y se cita con la sesión (SesionParaCitar); se suelta al terminar.",
            ["Peticion._isBorradoGuardadoPedido"] = "Una consulta de la sesión (si ya se mandó borrar el archivo): no da texto.",
            ["Peticion.AvisosTecleadoOmitidos"] = "Recuentos de líneas omitidas: no da texto.",
            ["EstadoTransferencia._muestras"] = "Muestras de velocidad (momento y bytes): no da texto.",
            ["EstadoTransferencia._taparTrasSello"] = "Con qué se tapa lo que llegue tras el sello: lo fija el sello.",
            ["FiltroMarcasGuardado._nonce"] = "El nonce de las marcas que genera native_ssh.",
            ["FiltroMarcasGuardado._retenido"] = "Bytes del terminal retenidos hasta completar una marca: van a la salida, que se tapa al escribirse.",
            ["FiltroMarcasGuardado._informe"] = "Se recorre aparte (InformeGuardado).",
            ["FiltroMarcasGuardado._taparTrasSello"] = "Con qué se tapa lo que llegue tras el sello: lo fija el sello.",
            ["FiltroMarcasGuardado.Salida"] = "La salida de la petición, la misma que Peticion.Salida.",
            ["FiltroMarcasGuardado.AlCrearArchivo"] = "Un gancho de la sesión: no da texto.",
        };

        // Tipos sin texto que guardan las clases recorridas (contadores, banderas, candados, relojes, la tarea del final).
        private static readonly Type[] SinTexto =
        [
            typeof(bool), typeof(int), typeof(long), typeof(int?), typeof(long?), typeof(Guid), typeof(Guid?), typeof(TimeSpan),
            typeof(EstadoPeticionEnum), typeof(Lock), typeof(TaskCompletionSource), typeof(TaskCompletionSource<long>), typeof(CancellationTokenSource),
            typeof(TimeProvider),
        ];

        // Los campos de un comando que recuerda ssh_search (ComandosGuardados.Recordado) que no son texto ni de un tipo sin texto,
        // con por qué no los recorre esta prueba (hoy ninguno).
        private static readonly Dictionary<string, string> RecordadoRevisados = new(StringComparer.Ordinal);

        // Los campos de texto de un comando que recuerda ssh_search (ComandosGuardados.Recordado) que no se sellan, con su razón; los
        // demás se sellan al cerrar su sesión (ComandosGuardados.SellarCon).
        private static readonly Dictionary<string, string> RecordadoSinSellar = new(StringComparer.Ordinal)
        {
            ["Recordado.Destino"] = "La clave del destino (usuario@servidor:puerto): el argumento del modelo resuelto, que ssh_status muestra tal cual.",
        };

        private static string Nombre(FieldInfo campo)
        {
            string nombre = campo.Name.StartsWith('<') ? campo.Name[1..campo.Name.IndexOf('>', StringComparison.Ordinal)] : campo.Name;
            return $"{campo.DeclaringType!.Name}.{nombre}";
        }

        private static FieldInfo[] Campos(Type tipo) => tipo.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        private static Peticion Nueva(SecretosSesion secretos)
        {
            if (!DestinoSsh.TryParse("ana@uno", "ana", out DestinoSsh destino))
                throw new InvalidOperationException("destino de prueba no válido");
            Peticion peticion = new(destino, "comando", TimeSpan.FromSeconds(10), 4096, TimeProvider.System, Guid.NewGuid())
            {
                Transferencia = new EstadoTransferencia("ssh_upload_file", "origen", "destino", TimeProvider.System)
            };
            peticion.UsarSecretosSesion(secretos, isTaparEnLaSalida: true);
            return peticion;
        }

        // Los objetos que se recorren, cada uno con su tipo: la petición, su transferencia, su filtro de guardarSalida y el informe.
        private static (Type Tipo, object Objeto)[] Recorridos(Peticion peticion)
        {
            FieldInfo informe = typeof(FiltroMarcasGuardado).GetField("_informe", BindingFlags.Instance | BindingFlags.NonPublic)!;
            return
            [
                (typeof(Peticion), peticion),
                (typeof(EstadoTransferencia), peticion.Transferencia!),
                (typeof(FiltroMarcasGuardado), peticion.FiltroGuardado!),
                (typeof(InformeGuardado), informe.GetValue(peticion.FiltroGuardado!)!),
            ];
        }

        // propio: el secreto de su sesión; otra_sesion: el de otra sesión abierta, que lo registra después de escribirse el campo y
        // antes del sello (solo el sello puede taparlo); partido: el de su sesión partido por una secuencia de escape.
        [Theory]
        [InlineData("propio")]
        [InlineData("otra_sesion")]
        [InlineData("partido")]
        public void CadaCampo_DeTextoSeSellaONoSeCitaYDiceSuRazon(string variante)
        {
            // Arrange
            SecretosSesion secretos = new();
            SecretosSesion otra = new();
            try
            {
                _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto)).Should().NotBeNull();
                (string conSecreto, string buscado) = variante switch
                {
                    "otra_sesion" => ($"antes {DeLaOtra} despues", DeLaOtra),
                    "partido" => ($"antes {Secreto[..7]}\u001b[0m{Secreto[7..]} despues", Secreto),
                    _ => (ConSecreto, Secreto)
                };
                Peticion peticion = Nueva(secretos);
                (Type Tipo, object Objeto)[] recorridos = Recorridos(peticion);
                List<string> sinClasificar = [];
                List<FieldInfo> deTexto = [];
                foreach ((Type tipo, object objeto) in recorridos)
                    foreach (FieldInfo campo in Campos(tipo))
                        if (campo.FieldType == typeof(string))
                        {
                            deTexto.Add(campo);
                            campo.SetValue(objeto, conSecreto);
                        }
                        else if (!Revisados.ContainsKey(Nombre(campo)) && !SinTexto.Contains(campo.FieldType))
                            sinClasificar.Add($"{Nombre(campo)} ({campo.FieldType.Name})");
                if (variante == "otra_sesion")
                    _ = otra.Registrar(Encoding.UTF8.GetBytes(DeLaOtra)).Should().NotBeNull();

                // Act: el sello sustituye el informe por otro tapado; se leen los objetos de después.
                peticion.Sellar();
                (Type Tipo, object Objeto)[] sellados = Recorridos(peticion);

                // Assert
                using AssertionScope condiciones = new();
                _ = sinClasificar.Should().BeEmpty("cada campo que no es texto es de un tipo sin texto o está revisado con su razón");
                _ = deTexto.Should().NotBeEmpty();
                foreach (FieldInfo campo in deTexto)
                {
                    object objeto = sellados.Single(r => r.Tipo == campo.DeclaringType).Objeto;
                    string? valor = (string?)campo.GetValue(objeto);
                    if (!SinSellar.ContainsKey(Nombre(campo)))
                        _ = CorteSinTrozoFuzzTests.Trozo(valor ?? string.Empty, [buscado]).Should().BeNull($"{Nombre(campo)} es texto que puede citar una respuesta tras el cierre: se sella («{valor}»)");
                }

                string[] todos = [.. recorridos.SelectMany(r => Campos(r.Tipo)).Select(Nombre)];
                foreach (string nombre in SinSellar.Keys.Concat(Revisados.Keys))
                    _ = todos.Should().Contain(nombre, "una excepción de un campo que ya no existe sobra");
                foreach (string nombre in SinSellar.Keys)
                    _ = deTexto.Select(Nombre).Should().Contain(nombre, "SinSellar es de campos de texto");
            }
            finally
            {
                otra.Liberar();
                secretos.Liberar();
            }
        }

        // El comando que recuerda ssh_search de un ssh_exec con guardarSalida dura más que la petición en el registro: se sella al
        // cerrar su sesión (las dos pasadas de GestorSesiones.LiberarSecretos), y el que se recuerda con la sesión ya liberada nace
        // sellado. Un campo de texto nuevo de Recordado hay que clasificarlo aquí.
        [Fact]
        public void ComandoRecordado_SeSellaAlCerrarSuSesion_YElQueNaceTrasElCierreNaceSellado()
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto)).Should().NotBeNull();
            ComandosGuardados guardados = new(4);
            guardados.Recordar("antes", ConSecreto, ConSecreto, secretos);

            // Act
            guardados.SellarCon(secretos);
            secretos.Liberar();
            guardados.SellarCon(secretos);
            guardados.Recordar("despues", ConSecreto, ConSecreto, secretos);

            // Assert
            using AssertionScope condiciones = new();
            FieldInfo[] deTexto = [.. Campos(typeof(ComandosGuardados.Recordado)).Where(c => c.FieldType == typeof(string))];
            _ = deTexto.Select(Nombre).Except(RecordadoSinSellar.Keys).Should().BeEquivalentTo(["Recordado.Comando"], "cada campo de texto de Recordado se sella o no se cita y dice su razón");
            _ = Campos(typeof(ComandosGuardados.Recordado)).Where(c => c.FieldType != typeof(string) && !SinTexto.Contains(c.FieldType) && !RecordadoRevisados.ContainsKey(Nombre(c)))
                .Select(c => $"{Nombre(c)} ({c.FieldType.Name})").Should().BeEmpty("cada campo de Recordado que no es texto es de un tipo sin texto o está revisado con su razón");
            string[] deRecordado = [.. Campos(typeof(ComandosGuardados.Recordado)).Select(Nombre)];
            foreach (string nombre in RecordadoSinSellar.Keys.Concat(RecordadoRevisados.Keys))
                _ = deRecordado.Should().Contain(nombre, "una excepción de un campo que ya no existe sobra");
            foreach (string id in new[] { "antes", "despues" })
            {
                _ = guardados.TryBuscarGuardadoPrueba(id, out ComandosGuardados.Recordado recordado).Should().BeTrue();
                foreach (FieldInfo campo in deTexto)
                    if (!RecordadoSinSellar.ContainsKey(Nombre(campo)))
                        _ = ((string?)campo.GetValue(recordado)).Should().NotContain(Secreto, $"{id}: {Nombre(campo)}");
            }
        }
    }
}
