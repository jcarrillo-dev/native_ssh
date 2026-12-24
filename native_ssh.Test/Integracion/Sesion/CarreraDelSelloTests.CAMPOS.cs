using System.Linq;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using ModelContextProtocol.Protocol;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Sesion;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Sesion
{
    // La capa de la salida, campo a campo: cada campo que una respuesta cita de una petición o de su transferencia sin sellar,
    // con la sesión ya liberada (el estado de la carrera del sello, armado a mano), lleva el secreto solo él, y se mira en su
    // propio campo de la respuesta. Así, si uno deja de citarse con la sesión, se pone rojo su caso y no el de otro: con el
    // secreto en varios campos a la vez, quitar la cita de uno no se veía porque lo delataba el vecino (el origen de una
    // transferencia vivía porque el caso común lo llevaba en el destino).
    public sealed partial class CarreraDelSelloTests
    {
        // ssh_status: los campos de una transferencia. El de la petición (su descripción) no lleva nada del servidor.
        [Theory]
        [InlineData("bajada_origen")]
        [InlineData("subida_origen")]
        [InlineData("bajada_destino")]
        [InlineData("subida_destino")]
        [InlineData("verificacion")]
        [InlineData("resultado")]
        public async Task Salida_CampoDeLaTransferencia_LiberadaSinSellar_SaleComoLaMarca(string campo)
        {
            // Arrange
            await using Entorno e = new();
            bool isSubida = campo is "subida_origen" or "subida_destino" or "verificacion" or "resultado";
            string origen = campo switch
            {
                "bajada_origen" => $"/srv/{Armado}/datos.bin",
                "subida_origen" => $"/tmp/{Armado}/local.bin",
                _ => isSubida ? "/tmp/local.bin" : "/srv/datos.bin"
            };
            string destino = campo switch
            {
                "bajada_destino" => $"/tmp/{Armado}/local.bin",
                "subida_destino" => $"/srv/{Armado}/remoto.bin",
                _ => isSubida ? "/srv/remoto.bin" : "/tmp/local.bin"
            };
            string herramienta = isSubida ? "ssh_upload_file" : "ssh_download_file";
            EstadoTransferencia transferencia = new(herramienta, origen, destino, TimeProvider.System);
            (Peticion peticion, SecretosSesion secretos) = LigadaAbierta(new Peticion(Destino(), $"[{herramienta}] transferencia", TimeSpan.FromSeconds(30), 65536, TimeProvider.System) { Herramienta = herramienta, Descripcion = $"[{herramienta}] transferencia", Transferencia = transferencia }, isTaparEnLaSalida: true);
            _ = peticion.TryMarcarEjecutando();
            if (campo == "verificacion")
                transferencia.Verificacion = $"sha256 de /srv/{Armado}/remoto.bin";
            if (campo == "resultado")
                transferencia.FijarResultado($"Subido a /srv/{Armado}/remoto.bin");
            secretos.Liberar();
            e.Registro.Registrar(peticion);
            string clave = campo switch
            {
                "bajada_origen" or "subida_origen" => "origen",
                "bajada_destino" or "subida_destino" => "destinoArchivo",
                _ => campo
            };
            string crudo = clave switch
            {
                "origen" => transferencia.Origen,
                "destinoArchivo" => transferencia.Destino,
                "verificacion" => transferencia.Verificacion ?? string.Empty,
                _ => transferencia.Resultado ?? string.Empty
            };

            // Act
            string estado = PrimerBloque(await FiltroPrueba.PorElFiltro(() => Task.FromResult(ComoJson(e.H.Estado(null)))));

            // Assert
            using JsonDocument json = JsonDocument.Parse(estado);
            JsonElement resumen = json.RootElement.GetProperty("transferencias").EnumerateArray().Single(t => t.GetProperty("id").GetString() == peticion.IdTexto);
            using (new AssertionScope())
            {
                _ = crudo.Should().Contain(Armado, "precondición: el campo lo guarda en claro");
                _ = Sellada(peticion).Should().BeFalse("precondición: la petición sigue sin sellar (la capa del origen no actúa)");
                _ = resumen.GetProperty(clave).GetString().Should().Be(FiltroPrueba.Marca, $"'{clave}', con la sesión liberada, sale como la marca");
                _ = estado.Should().NotContain(Armado);
            }
        }

        // ssh_output de un ssh_exec con guardarSalida: el archivo (el campo 'archivo' del control), la vista previa (el bloque de
        // la salida) y el motivo de no tenerla (el aviso). La vista previa se guarda compuesta con los secretos de entonces: aquí,
        // de antes de enviarse el secreto (no lo tapa), que la regla tras ssh_disconnect pide tapar igual.
        [Theory]
        [InlineData("archivo")]
        [InlineData("vista_previa")]
        [InlineData("motivo")]
        public async Task Salida_CampoDeGuardarSalida_LiberadaSinSellar_SaleComoLaMarca(string campo)
        {
            // Arrange
            await using Entorno e = new();
            Guid nonce = Guid.NewGuid();
            (Peticion peticion, SecretosSesion secretos) = LigadaAbierta(new Peticion(Destino(), "cat f", TimeSpan.FromSeconds(30), 65536, TimeProvider.System, marcaGuardado: nonce), isTaparEnLaSalida: true);
            _ = peticion.TryMarcarEjecutando();
            string archivo = campo == "archivo" ? $"/tmp/native_ssh-ana/{Armado}/salida.out" : "/tmp/native_ssh-ana/g/salida.out";
            peticion.FiltroGuardado!.Escribir(Encoding.UTF8.GetBytes($"__NSG_{nonce:N}_A_{Convert.ToBase64String(Encoding.UTF8.GetBytes(archivo))}__\n__NSG_{nonce:N}_F_3_30_0__\n"));
            if (campo == "vista_previa")
                peticion.FiltroGuardado.FijarVistaPrevia($"línea con /srv/{Armado}/x", null);
            else
                peticion.FiltroGuardado.FijarVistaPrevia(null, campo == "motivo" ? $"lectura fallida en /srv/{Armado}" : "su lectura terminó con código 1");
            _ = peticion.TryFinalizar(EstadoPeticionEnum.Completado, 0, null);
            secretos.Liberar();
            e.Registro.Registrar(peticion);
            InformeGuardado informe = peticion.InformeGuardado!;
            string crudo = campo switch
            {
                "archivo" => informe.Archivo ?? string.Empty,
                "vista_previa" => informe.VistaPrevia ?? string.Empty,
                _ => informe.MotivoSinVistaPrevia ?? string.Empty
            };

            // Act
            CallToolResult resultado = await FiltroPrueba.PorElFiltro(() => e.H.LeerSalidaAsync(peticion.IdTexto));

            // Assert
            string[] bloques = [.. resultado.Content.OfType<TextContentBlock>().Select(b => b.Text)];
            using JsonDocument control = JsonDocument.Parse(bloques[0]);
            string aviso = control.RootElement.TryGetProperty("aviso", out JsonElement a) ? a.GetString() ?? string.Empty : string.Empty;
            using (new AssertionScope())
            {
                _ = crudo.Should().Contain(Armado, "precondición: el informe lo guarda en claro");
                _ = Sellada(peticion).Should().BeFalse("precondición: la petición sigue sin sellar");
                switch (campo)
                {
                    case "archivo":
                        _ = control.RootElement.GetProperty("archivo").GetString().Should().Be(FiltroPrueba.Marca);
                        break;
                    case "vista_previa":
                        _ = bloques.Should().HaveCount(2, "precondición: con la vista previa en el bloque de la salida");
                        _ = bloques[1].Should().Contain("[vista previa").And.Contain(FiltroPrueba.Marca);
                        break;
                    default:
                        _ = aviso.Should().Contain($"Sin vista previa: no se pudo leer el principio del archivo ({FiltroPrueba.Marca})");
                        break;
                }

                _ = string.Join("\n", bloques).Should().NotContain(Armado);
            }
        }

        // Los cuatro campos del informe de guardarSalida, en lo que da la petición para citarlo: también el error, que hoy ninguna
        // respuesta cita (con error, ssh_output no da aviso del archivo), y que sin la cita quedaría en claro para el primero que
        // lo citara.
        [Theory]
        [InlineData("archivo")]
        [InlineData("vista_previa")]
        [InlineData("error")]
        [InlineData("motivo")]
        public void InformeParaCitar_CadaCampo_LiberadaSinSellar_SaleComoLaMarca(string campo)
        {
            // Arrange
            Guid nonce = Guid.NewGuid();
            (Peticion peticion, SecretosSesion secretos) = LigadaAbierta(new Peticion(Destino(), "cat f", TimeSpan.FromSeconds(30), 65536, TimeProvider.System, marcaGuardado: nonce), isTaparEnLaSalida: true);
            _ = peticion.TryMarcarEjecutando();
            string archivo = campo == "archivo" ? $"/tmp/native_ssh-ana/{Armado}/salida.out" : "/tmp/native_ssh-ana/g/salida.out";
            // La marca E (el archivo no se pudo preparar) solo se acepta antes de la A.
            string marcas = campo == "error"
                ? $"__NSG_{nonce:N}_E_archivo_{Convert.ToBase64String(Encoding.UTF8.GetBytes($"/srv/{Armado}/salida.out"))}_1_1__\n"
                : $"__NSG_{nonce:N}_A_{Convert.ToBase64String(Encoding.UTF8.GetBytes(archivo))}__\n";
            peticion.FiltroGuardado!.Escribir(Encoding.UTF8.GetBytes(marcas));
            if (campo == "vista_previa")
                peticion.FiltroGuardado.FijarVistaPrevia($"línea con /srv/{Armado}/x", null);
            if (campo == "motivo")
                peticion.FiltroGuardado.FijarVistaPrevia(null, $"lectura fallida en /srv/{Armado}");
            secretos.Liberar();

            // Act
            InformeGuardado citado = peticion.InformeParaCitar()!;

            // Assert
            InformeGuardado guardado = peticion.InformeGuardado!;
            (string? crudo, string? citadoCampo) = campo switch
            {
                "archivo" => (guardado.Archivo, citado.Archivo),
                "vista_previa" => (guardado.VistaPrevia, citado.VistaPrevia),
                "error" => (guardado.Error, citado.Error),
                _ => (guardado.MotivoSinVistaPrevia, citado.MotivoSinVistaPrevia)
            };
            using (new AssertionScope())
            {
                _ = crudo.Should().Contain(Armado, "precondición: el informe lo guarda en claro");
                _ = citadoCampo.Should().Be(FiltroPrueba.Marca);
            }
        }

        // ssh_output de una petición en curso: el aviso de su fuente en curso (FijarAvisoEnCurso) se compone al leerlo y se cita
        // con la sesión. Las fuentes de hoy (bytes, tiempos y la vía de una transferencia; el destino de una escritura bloqueada)
        // no llevan nada del servidor: esta fuente sí, para fijar la cita.
        [Fact]
        public async Task Salida_AvisoEnCursoLiberadoSinSellar_SaleComoLaMarca()
        {
            // Arrange
            await using Entorno e = new();
            (Peticion peticion, SecretosSesion secretos) = LigadaAbierta(new Peticion(Destino(), "sleep 100", TimeSpan.FromSeconds(30), 65536, TimeProvider.System), isTaparEnLaSalida: true);
            _ = peticion.TryMarcarEjecutando();
            peticion.FijarAvisoEnCurso(() => $"La escritura en /srv/{Armado}/x no avanza.");
            secretos.Liberar();
            e.Registro.Registrar(peticion);

            // Act
            CallToolResult resultado = await FiltroPrueba.PorElFiltro(() => e.H.LeerSalidaAsync(peticion.IdTexto));

            // Assert
            string[] bloques = [.. resultado.Content.OfType<TextContentBlock>().Select(b => b.Text)];
            using JsonDocument control = JsonDocument.Parse(bloques[0]);
            using (new AssertionScope())
            {
                _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Ejecutando, "precondición: en curso");
                _ = Sellada(peticion).Should().BeFalse("precondición: la petición sigue sin sellar");
                _ = (control.RootElement.GetProperty("aviso").GetString() ?? string.Empty).Replace(FiltroPrueba.AvisoMarca, string.Empty, StringComparison.Ordinal).Should().Contain(FiltroPrueba.Marca, "el aviso se cita, tapado");
                _ = string.Join("\n", bloques).Should().NotContain(Armado);
            }
        }

        // ssh_output: el aviso de antipatrón, compuesto del comando guardado (el archivo que lee). Y ssh_status: la descripción de
        // la petición (su campo 'comando'). Cada uno con el secreto solo en lo suyo.
        [Theory]
        [InlineData("antipatron")]
        [InlineData("descripcion")]
        public async Task Salida_ComandoYDescripcion_LiberadaSinSellar_NoSalenEnClaro(string campo)
        {
            // Arrange
            await using Entorno e = new();
            Peticion nueva = campo == "antipatron"
                ? new Peticion(Destino(), $"cat /srv/{Armado}/.env", TimeSpan.FromSeconds(30), 65536, TimeProvider.System) { Descripcion = "cat del archivo" }
                : new Peticion(Destino(), "[ssh_write_file] x", TimeSpan.FromSeconds(30), 65536, TimeProvider.System) { Herramienta = "ssh_write_file", Descripcion = $"[ssh_write_file] /home/{Armado}/x" };
            (Peticion peticion, SecretosSesion secretos) = LigadaAbierta(nueva, isTaparEnLaSalida: true);
            _ = peticion.TryMarcarEjecutando();
            _ = peticion.TryFinalizar(EstadoPeticionEnum.Completado, 0, null);
            secretos.Liberar();
            e.Registro.Registrar(peticion);

            // Act
            string texto = campo == "antipatron"
                ? AvisoDelControl(await FiltroPrueba.PorElFiltro(() => e.H.LeerSalidaAsync(peticion.IdTexto)))
                : ComandoEnElEstado(PrimerBloque(await FiltroPrueba.PorElFiltro(() => Task.FromResult(ComoJson(e.H.Estado(null))))), peticion.IdTexto);

            // Assert
            using (new AssertionScope())
            {
                _ = Sellada(peticion).Should().BeFalse("precondición: la petición sigue sin sellar");
                // El aviso de antipatrón se compone del comando citado (entero como la marca: ninguna orden que avisar); sin la cita,
                // el comando guardado daría un aviso que cita el archivo con el secreto.
                _ = campo == "antipatron"
                    ? HerramientasSsh.DetectarAvisoAntipatron(peticion.Comando).Should().Contain(Armado, "precondición: sin la cita, el aviso lo daría en claro")
                    : texto.Should().Contain(FiltroPrueba.Marca, "precondición: el campo se cita (tapado)");
                _ = texto.Should().NotContain(Armado);
            }
        }

        private static string PrimerBloque(CallToolResult resultado) => resultado.Content.OfType<TextContentBlock>().First().Text;

        private static string AvisoDelControl(CallToolResult resultado)
        {
            using JsonDocument control = JsonDocument.Parse(resultado.Content.OfType<TextContentBlock>().First().Text);
            return control.RootElement.TryGetProperty("aviso", out JsonElement aviso) ? aviso.GetString() ?? string.Empty : string.Empty;
        }

        private static string ComandoEnElEstado(string estado, string id)
        {
            using JsonDocument json = JsonDocument.Parse(estado);
            return json.RootElement.GetProperty("peticiones").EnumerateArray().Single(p => p.GetProperty("id").GetString() == id).GetProperty("comando").GetString() ?? string.Empty;
        }
    }
}
