using System.Linq;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using ModelContextProtocol.Protocol;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Sesion;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Sesion
{
    // La capa del sello, campo a campo (la de CAMPOS es la de la cita, sin sellar; la de después del sello, TapadoTrasLiberarTests):
    // lo que la petición guarda y una respuesta cita lleva el secreto solo en un campo, escrito antes de que la sesión lo
    // conociera (llegó antes de enviarlo: nada lo tapó al guardarlo). Después la sesión lo registra, la petición se sella con ella
    // abierta (Peticion.Sellar, lo que hace el cierre) y la sesión se libera. Tras el sello la cita va sin sesión y da lo guardado
    // tal cual: el campo sale tapado solo si el sello lo tapó, y sale con el resto de lo que decía (como con la sesión abierta).
    // Así, si el sello deja de tapar uno de sus campos, se pone rojo su caso y no el de otro.
    public sealed partial class CarreraDelSelloTests
    {
        // El que la sesión ya tenía al guardar el campo: sin ninguno registrado no hay nada que sellar (SellarBajoCandado).
        private const string Previo = "Mf4Gh8Qc-Yt2Np6Ws";

        // ssh_status: las rutas, la verificación y el resultado de una transferencia (EstadoTransferencia.Tapar).
        [Theory]
        [InlineData("bajada_origen")]
        [InlineData("subida_origen")]
        [InlineData("bajada_destino")]
        [InlineData("subida_destino")]
        [InlineData("verificacion")]
        [InlineData("resultado")]
        public async Task Sello_CampoDeLaTransferencia_SelladaYLiberada_SaleTapado(string campo)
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
            (Peticion peticion, SecretosSesion secretos) = LigadaConOtro(new Peticion(Destino(), $"[{herramienta}] transferencia", TimeSpan.FromSeconds(30), 65536, TimeProvider.System) { Herramienta = herramienta, Descripcion = $"[{herramienta}] transferencia", Transferencia = transferencia });
            _ = peticion.TryMarcarEjecutando();
            if (campo == "verificacion")
                transferencia.Verificacion = $"sha256 de /srv/{Armado}/remoto.bin";
            if (campo == "resultado")
                transferencia.FijarResultado($"Subido a /srv/{Armado}/remoto.bin");
            string clave = campo switch
            {
                "bajada_origen" or "subida_origen" => "origen",
                "bajada_destino" or "subida_destino" => "destinoArchivo",
                _ => campo
            };
            string crudo = Campo(transferencia, clave);
            SellarYLiberar(peticion, secretos);
            e.Registro.Registrar(peticion);

            // Act
            string estado = PrimerBloque(await FiltroPrueba.PorElFiltro(() => Task.FromResult(ComoJson(e.H.Estado(null)))));

            // Assert
            using JsonDocument json = JsonDocument.Parse(estado);
            JsonElement resumen = json.RootElement.GetProperty("transferencias").EnumerateArray().Single(t => t.GetProperty("id").GetString() == peticion.IdTexto);
            string citado = resumen.GetProperty(clave).GetString() ?? string.Empty;
            using (new AssertionScope())
            {
                _ = crudo.Should().Contain(Armado, "precondición: el campo lo guardaba en claro antes del sello");
                _ = Sellada(peticion).Should().BeTrue("precondición: sellada");
                _ = Campo(transferencia, clave).Should().NotContain(Armado, $"'{clave}' sellado no lo guarda en claro");
                _ = citado.Should().Be(crudo.Replace(Armado, FiltroPrueba.Marca, StringComparison.Ordinal), $"'{clave}' sale tapado y con el resto de lo que decía");
                _ = estado.Should().NotContain(Armado);
            }
        }

        // ssh_output de un ssh_exec con guardarSalida: el archivo (el campo 'archivo' del control y el aviso), la vista previa (el
        // bloque de la salida) y el motivo de no tenerla (el aviso). Y el error, que hoy ninguna respuesta cita: en lo que da la
        // petición para citarlo y en lo que guarda (FiltroMarcasGuardado.TaparInforme).
        [Theory]
        [InlineData("archivo")]
        [InlineData("vista_previa")]
        [InlineData("motivo")]
        [InlineData("error")]
        public async Task Sello_CampoDeGuardarSalida_SelladaYLiberada_SaleTapado(string campo)
        {
            // Arrange
            await using Entorno e = new();
            Guid nonce = Guid.NewGuid();
            (Peticion peticion, SecretosSesion secretos) = LigadaConOtro(new Peticion(Destino(), "cat f", TimeSpan.FromSeconds(30), 65536, TimeProvider.System, marcaGuardado: nonce));
            _ = peticion.TryMarcarEjecutando();
            string archivo = campo == "archivo" ? $"/tmp/native_ssh-ana/{Armado}/salida.out" : "/tmp/native_ssh-ana/g/salida.out";
            // La marca E (el archivo no se pudo preparar) solo se acepta antes de la A.
            string marcas = campo == "error"
                ? $"__NSG_{nonce:N}_E_archivo_{Convert.ToBase64String(Encoding.UTF8.GetBytes($"/srv/{Armado}/salida.out"))}_1_1__\n"
                : $"__NSG_{nonce:N}_A_{Convert.ToBase64String(Encoding.UTF8.GetBytes(archivo))}__\n__NSG_{nonce:N}_F_3_30_0__\n";
            peticion.FiltroGuardado!.Escribir(Encoding.UTF8.GetBytes(marcas));
            if (campo == "vista_previa")
                peticion.FiltroGuardado.FijarVistaPrevia($"línea con /srv/{Armado}/x", null);
            else if (campo != "error")
                peticion.FiltroGuardado.FijarVistaPrevia(null, campo == "motivo" ? $"lectura fallida en /srv/{Armado}" : "su lectura terminó con código 1");
            _ = peticion.TryFinalizar(campo == "error" ? EstadoPeticionEnum.Error : EstadoPeticionEnum.Completado, campo == "error" ? -1 : 0, null);
            string crudo = CampoDelInforme(peticion.InformeGuardado!, campo);
            SellarYLiberar(peticion, secretos);
            e.Registro.Registrar(peticion);

            // Act
            CallToolResult resultado = await FiltroPrueba.PorElFiltro(() => e.H.LeerSalidaAsync(peticion.IdTexto));
            string citadoError = peticion.InformeParaCitar()!.Error ?? string.Empty;

            // Assert
            string[] bloques = [.. resultado.Content.OfType<TextContentBlock>().Select(b => b.Text)];
            using JsonDocument control = JsonDocument.Parse(bloques[0]);
            string aviso = control.RootElement.TryGetProperty("aviso", out JsonElement a) ? a.GetString() ?? string.Empty : string.Empty;
            string tapado = crudo.Replace(Armado, FiltroPrueba.Marca, StringComparison.Ordinal);
            using (new AssertionScope())
            {
                _ = crudo.Should().Contain(Armado, "precondición: el informe lo guardaba en claro antes del sello");
                _ = Sellada(peticion).Should().BeTrue("precondición: sellada");
                _ = CampoDelInforme(peticion.InformeGuardado!, campo).Should().Be(tapado, $"'{campo}' sellado se guarda tapado");
                switch (campo)
                {
                    case "archivo":
                        _ = control.RootElement.GetProperty("archivo").GetString().Should().Be(tapado);
                        _ = aviso.Should().Contain($"Salida completa guardada en {tapado}");
                        break;
                    case "vista_previa":
                        _ = bloques.Should().HaveCount(2, "precondición: con la vista previa en el bloque de la salida");
                        _ = bloques[1].Should().Contain("[vista previa").And.Contain(tapado);
                        break;
                    case "motivo":
                        _ = aviso.Should().Contain($"Sin vista previa: no se pudo leer el principio del archivo ({tapado})");
                        break;
                    default:
                        _ = citadoError.Should().Be(tapado);
                        break;
                }

                _ = string.Join("\n", bloques).Should().NotContain(Armado);
            }
        }

        // Lo que guarda la petición misma (Peticion.SellarBajoCandado): su descripción (el campo 'comando' de ssh_status), su
        // comando (el aviso de antipatrón de ssh_output), su aviso final y el reservado por ssh_reset_shell (el aviso de
        // ssh_output), y su salida (el bloque de la salida de ssh_output).
        [Theory]
        [InlineData("descripcion")]
        [InlineData("comando")]
        [InlineData("aviso")]
        [InlineData("aviso_reservado")]
        [InlineData("salida")]
        public async Task Sello_CampoDeLaPeticion_SelladaYLiberada_SaleTapado(string campo)
        {
            // Arrange
            await using Entorno e = new();
            Peticion nueva = campo switch
            {
                "descripcion" => new Peticion(Destino(), "[ssh_write_file] x", TimeSpan.FromSeconds(30), 65536, TimeProvider.System) { Herramienta = "ssh_write_file", Descripcion = $"[ssh_write_file] /home/{Armado}/x" },
                "comando" => new Peticion(Destino(), $"cat /srv/{Armado}/.env", TimeSpan.FromSeconds(30), 65536, TimeProvider.System) { Descripcion = "cat del archivo" },
                _ => new Peticion(Destino(), "ls", TimeSpan.FromSeconds(30), 65536, TimeProvider.System)
            };
            (Peticion peticion, SecretosSesion secretos) = LigadaConOtro(nueva);
            _ = peticion.TryMarcarEjecutando();
            string texto = $"El directorio /srv/{Armado} ya no existe.";
            switch (campo)
            {
                case "aviso":
                    _ = peticion.TryFinalizar(EstadoPeticionEnum.Error, -1, texto);
                    break;
                case "aviso_reservado":
                    _ = peticion.TryReservarFinal(EstadoPeticionEnum.Cancelado, 130, texto).Should().BeTrue("precondición: reservado");
                    break;
                case "salida":
                    peticion.Salida.Escribir(Encoding.UTF8.GetBytes($"antes {texto} después\n"));
                    _ = peticion.TryFinalizar(EstadoPeticionEnum.Completado, 0, null);
                    break;
                default:
                    _ = peticion.TryFinalizar(EstadoPeticionEnum.Completado, 0, null);
                    break;
            }

            string crudo = campo switch
            {
                "descripcion" => DescripcionEnMemoria(peticion),
                "comando" => HerramientasAntipatron(peticion.Comando),
                "aviso" => peticion.Aviso ?? string.Empty,
                _ => texto
            };
            SellarYLiberar(peticion, secretos);
            if (campo == "aviso_reservado")
                _ = peticion.PublicarFinalReservado().Should().BeTrue("precondición: publicado tras el sello");
            e.Registro.Registrar(peticion);

            // Act
            string citado = campo == "descripcion"
                ? ComandoEnElEstado(PrimerBloque(await FiltroPrueba.PorElFiltro(() => Task.FromResult(ComoJson(e.H.Estado(null))))), peticion.IdTexto)
                : await CitadoEnLaSalidaAsync(e, peticion, campo);

            // Assert
            using (new AssertionScope())
            {
                _ = crudo.Should().Contain(Armado, "precondición: lo guardaba en claro antes del sello");
                _ = Sellada(peticion).Should().BeTrue("precondición: sellada");
                // El aviso de antipatrón se compone del comando citado: sale el de la ruta tapada, que no es el de la ruta en claro
                // con la marca en su lugar; de él se mira que no lo lleve, y del comando guardado, que el sello lo tapó.
                _ = campo == "comando"
                    ? peticion.Comando.Should().Be($"cat /srv/{FiltroPrueba.Marca}/.env", "el comando sellado se guarda tapado")
                    : citado.Should().Contain(crudo.Replace(Armado, FiltroPrueba.Marca, StringComparison.Ordinal), $"'{campo}' sale tapado y con el resto de lo que decía");
                _ = citado.Should().NotContain(Armado);
            }
        }

        // Lo que llega al informe de guardarSalida después del sello (la marca E del terminal, si el bucle de la sesión sigue tras el
        // tope del cierre del proceso), con la sesión ya liberada: el error no se guarda en claro. Lo tapa lo de después del sello
        // (FiltroMarcasGuardado.Tapado), campo a campo, como el archivo y la vista previa (TapadoTrasLiberarTests).
        [Fact]
        public void TrasElSello_ElErrorDeGuardarSalidaQueLlegaDespues_NoSeGuardaEnClaro()
        {
            // Arrange
            Guid nonce = Guid.NewGuid();
            (Peticion peticion, SecretosSesion secretos) = LigadaConOtro(new Peticion(Destino(), "cat f", TimeSpan.FromSeconds(30), 65536, TimeProvider.System, marcaGuardado: nonce));
            _ = peticion.TryMarcarEjecutando();
            SellarYLiberar(peticion, secretos);

            // Act
            peticion.FiltroGuardado!.Escribir(Encoding.UTF8.GetBytes($"__NSG_{nonce:N}_E_archivo_{Convert.ToBase64String(Encoding.UTF8.GetBytes($"/srv/{Armado}/salida.out"))}_1_1__\n"));

            // Assert
            using (new AssertionScope())
            {
                _ = peticion.InformeGuardado!.Error.Should().NotBeNull("precondición: la marca se aplicó");
                _ = peticion.InformeGuardado!.Error.Should().NotContain(Armado);
                _ = peticion.InformeParaCitar()!.Error.Should().NotContain(Armado);
            }
        }

        // Lo que una respuesta de ssh_output cita de 'campo': el aviso del control o el bloque de la salida.
        private static async Task<string> CitadoEnLaSalidaAsync(Entorno e, Peticion peticion, string campo)
        {
            CallToolResult resultado = await FiltroPrueba.PorElFiltro(() => e.H.LeerSalidaAsync(peticion.IdTexto));
            string[] bloques = [.. resultado.Content.OfType<TextContentBlock>().Select(b => b.Text)];
            if (campo == "salida")
                return bloques.Length > 1 ? bloques[1] : string.Empty;

            using JsonDocument control = JsonDocument.Parse(bloques[0]);
            return control.RootElement.TryGetProperty("aviso", out JsonElement aviso) ? aviso.GetString() ?? string.Empty : string.Empty;
        }

        private static string HerramientasAntipatron(string comando) => NativeSsh.Herramientas.HerramientasSsh.DetectarAvisoAntipatron(comando) ?? string.Empty;

        // Ligada a una sesión que ya tiene otro secreto (el campo se guarda sin tapar el de la prueba, que aún no conoce).
        private static (Peticion Peticion, SecretosSesion Secretos) LigadaConOtro(Peticion peticion)
        {
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Previo));
            peticion.UsarSecretosSesion(secretos, isTaparEnLaSalida: true);
            return (peticion, secretos);
        }

        // La sesión registra el secreto de la prueba, sella la petición con ella abierta (como el cierre) y se libera.
        private static void SellarYLiberar(Peticion peticion, SecretosSesion secretos)
        {
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Armado));
            peticion.Sellar();
            secretos.Liberar();
        }

        private static string Campo(EstadoTransferencia transferencia, string clave) => clave switch
        {
            "origen" => transferencia.Origen,
            "destinoArchivo" => transferencia.Destino,
            "verificacion" => transferencia.Verificacion ?? string.Empty,
            _ => transferencia.Resultado ?? string.Empty
        };

        private static string CampoDelInforme(InformeGuardado informe, string campo) => campo switch
        {
            "archivo" => informe.Archivo ?? string.Empty,
            "vista_previa" => informe.VistaPrevia ?? string.Empty,
            "error" => informe.Error ?? string.Empty,
            _ => informe.MotivoSinVistaPrevia ?? string.Empty
        };
    }
}
