using System.Globalization;
using System.Linq;
using System.Text;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;

namespace NativeSsh.Test.Herramientas.Core
{
    public sealed partial class InformeEscrituraTests
    {
        private const string Id = "0123456789abcdef0123456789abcdef";
        private const string Marca = "__NS_W_" + Id + "__ ";
        private const string Temporal = "/srv/app/.f.txt.tmp.Ab12Cd";
        private const string Copia = "/srv/app/.f.txt.orig.Ef34Gh";

        private static string Base64(string texto) => Convert.ToBase64String(Encoding.UTF8.GetBytes(texto));

        private static string Anuncios(params string[] lineas) => string.Concat(lineas.Select(linea => Marca + linea + "\n"));

        // El anuncio final como lo escribe el script al salir (anunciar_final): qué hizo con el temporal y la copia, su última fase, lo
        // que no pudo devolver, lo que haya que citar en base64 (el temporal, la copia, la orden de las capacidades) y el largo de todo.
        private static string Final(string limpieza, string fase = "ninguna", string perdidos = "-", string? temporal = null, string? copia = null, string? capacidad = null)
        {
            string datos = $"{limpieza} {fase} {perdidos} {EnBase64(temporal)} {EnBase64(copia)} {EnBase64(capacidad)}";
            return string.Create(CultureInfo.InvariantCulture, $"{datos} {datos.Length}");
        }

        private static string EnBase64(string? texto) => texto is null ? "-" : Base64(texto);

        private static readonly string RutasCreadas = Anuncios($"tmp {Base64(Temporal)}", $"copia {Base64(Copia)}");

        [Fact]
        public void Leer_SeparaLosAnunciosDelTexto()
        {
            // Arrange: rutas con un salto de línea y una comilla, ruido de otro proceso delante de un anuncio y un anuncio de
            // otra petición, que es texto.
            string temporal = "/srv/a'b\nc/.x.tmp.Ab12Cd";
            string salida = $"aviso de sudo\nruido{Marca}tmp {Base64(temporal)}\n{Anuncios($"copia {Base64(Copia)}", "fase escribiendo", "fase escrito", Final("limpio", "escrito"))}__NS_W_ffffffffffffffffffffffffffffffff__ fase fallido\nError: algo\n";

            // Act
            InformeEscritura informe = InformeEscritura.Leer(salida, Id);

            // Assert
            _ = informe.Should().BeEquivalentTo(new InformeEscritura("escrito", [], temporal, Copia, null, LimpiezaEscrituraEnum.Limpio, "aviso de sudo\nruido\n__NS_W_ffffffffffffffffffffffffffffffff__ fase fallido\nError: algo"));
        }

        // El aviso de bash al recoger un hijo que murió por una señal («ns: línea N: PID Superado el límite... (`core'
        // generado) orden», en el idioma del servidor) no es un error del script y no forma parte del texto; otros avisos de
        // bash con el nombre del script sí.
        [Fact]
        public void Leer_QuitaDelTextoLosAvisosDeBashDeHijosMuertosPorUnaSenal()
        {
            // Arrange
            string salida = "ns: línea 155: 2904918 Superado el límite de tamaño de fichero              (`core' generado) cat -- \"$tmp\" > \"$destino\"\n"
                + "ns: line 12: 4021 Killed                  cat -- \"$copia\" > \"$destino\"\n"
                + "ns: línea 3: base64: orden no encontrada\n"
                + "Error: falló la escritura en el sitio de f.txt; se ha restaurado su contenido original.\n";

            // Act
            InformeEscritura informe = InformeEscritura.Leer(salida, Id);

            // Assert
            _ = informe.Texto.Should().Be("ns: línea 3: base64: orden no encontrada\nError: falló la escritura en el sitio de f.txt; se ha restaurado su contenido original.");
        }

        // Un error de bash con una ruta del usuario que empieza por dígitos y un espacio («ns: línea 12: 12 x: Permiso
        // denegado») tiene la misma cabecera que el aviso de un hijo muerto por una señal, pero no es un aviso: se queda en el
        // texto. Solo se quitan los avisos con su forma completa: tras el PID (con «%5d», alineado con espacios si es corto),
        // la orden del script tal como la escribió, con sus variables sin expandir («"$destino"»), que una ruta expandida no
        // contiene.
        [Theory]
        [InlineData("ns: línea 12: 12 x: Permiso denegado", true)]
        [InlineData("ns: line 7: 12 x: Permission denied", true)]
        [InlineData("ns: línea 12: 4021 Killed: no es un aviso", true)]
        [InlineData("ns: line 12:   402 Killed                     cat -- \"$copia\" > \"$destino\"", false)]
        [InlineData("ns: línea 30: 3569366 Terminado (killed)         base64 -d > \"$tmp\"", false)]
        [InlineData("ns: línea 9: 77777 Violación de segmento     (`core' generado) chmod -- u+s \"$destino\" 2> /dev/null", false)]
        public void Leer_SoloQuitaLosAvisosDeBashConSuFormaCompleta(string linea, bool isTexto)
        {
            // Act
            InformeEscritura informe = InformeEscritura.Leer(linea + "\n", Id);

            // Assert
            _ = informe.Texto.Should().Be(isTexto ? linea : string.Empty);
        }

        [Theory]
        [InlineData("colocado", true)]
        [InlineData("escrito", false)]
        [InlineData("creado", false)]
        [InlineData(null, false)]
        public void IsAtomica_SoloSiElContenidoSeColocoConUnRenombradoOUnEnlace(string? fase, bool isAtomica)
        {
            // Act
            InformeEscritura informe = InformeEscritura.Leer(fase is null ? string.Empty : Anuncios($"fase {fase}"), Id);

            // Assert
            _ = informe.IsAtomica.Should().Be(isAtomica);
        }

        [Fact]
        public void AvisoExito_EnElSitio_DiceQueNoEsAtomicaYSiLaCopiaSeBorro()
        {
            // Act
            string limpio = InformeEscritura.Leer(RutasCreadas + Anuncios("fase escribiendo", "fase escrito", Final("limpio", "escrito")), Id).AvisoExito();
            string conRestos = InformeEscritura.Leer(RutasCreadas + Anuncios("fase escribiendo", "fase escrito", Final("restos", "escrito", temporal: Temporal, copia: Copia)), Id).AvisoExito();
            string sinLimpieza = InformeEscritura.Leer(RutasCreadas + Anuncios("fase escribiendo", "fase escrito"), Id).AvisoExito();

            // Assert
            _ = limpio.Should().Contain("Escritura no atómica").And.Contain("ya borrada").And.NotContain(Copia);
            _ = conRestos.Should().Contain("Escritura no atómica").And.Contain($"en '{Copia}', que no se pudo borrar");
            _ = sinLimpieza.Should().Contain($"en '{Copia}', que puede seguir en el servidor").And.NotContain("no se pudo borrar");
            _ = InformeEscritura.Leer(Anuncios("fase colocando", "fase colocado", Final("limpio", "colocado")), Id).AvisoExito().Should().BeEmpty();
        }

        // Un 0 sin la fase que da el contenido por puesto no dice nada bueno del archivo, ni siquiera con el anuncio final: el script siguió después de
        // abandonar la orden que lo colocaba. Con lo que escribió bash al abandonarla.
        [Theory]
        [InlineData("", "No consta ninguna modificación de '/srv/app/f.txt'.", "")]
        [InlineData("limpio ninguna - - - - 22", "No se llegó a modificar '/srv/app/f.txt'.", "")]
        [InlineData("limpio ninguna - - - - 22", "No se llegó a modificar '/srv/app/f.txt'.", "ns: trap: line 2: unexpected EOF")]
        [InlineData("limpio restaurado - - - - 25", "Se restauró el contenido original de '/srv/app/f.txt'.", "")]
        [InlineData("fase anexando", "Al final de '/srv/app/f.txt' puede haberse anexado solo una parte del contenido.", "")]
        public void MensajeError_DeUnCeroSinConfirmar_DiceLoQueSeSabeYPideComprobarlo(string anuncio, string sabido, string deBash)
        {
            // Act
            string mensaje = InformeEscritura.Leer((deBash.Length == 0 ? string.Empty : deBash + "\n") + (anuncio.Length == 0 ? string.Empty : Anuncios(anuncio)), Id).MensajeError("por defecto", "/srv/app/f.txt", 0, Id);

            // Assert
            _ = mensaje.Should().Be($"La escritura en '/srv/app/f.txt' terminó con el código 0 sin que el script confirmara que el contenido quedó puesto (petición {Id}). {sabido} Compruébalo con ssh_stat o ssh_read_file antes de repetirla."
                + (deBash.Length == 0 ? string.Empty : $" Salida del script: {deBash}"));
        }

        // Con el anuncio final, un error después de poner el contenido y una señal ajena (la trampa sale con 128 + ella) dicen cómo quedó el
        // archivo; antes, solo el código, o el error de rm, con el contenido nuevo ya puesto. También el de una copia que falla al crear el
        // archivo, que queda a medias. Los demás errores del script, los suyos. Si no se sabe cómo quedó, pide comprobarlo antes de repetirla.
        [Theory]
        [InlineData("colocado", 130, "", " (la señal 2)", "'/srv/app/f.txt' ya tiene el contenido nuevo completo (renombrado atómico).")]
        [InlineData("creado", 143, "", " (la señal 15)", "'/srv/app/f.txt' ya se creó con el contenido nuevo completo.")]
        [InlineData("escrito", 129, "", " (la señal 1)", "'/srv/app/f.txt' ya tiene el contenido nuevo completo (escrito en el sitio).")]
        [InlineData("colocado", 1, "rm: cannot remove 'x'", "", "'/srv/app/f.txt' ya tiene el contenido nuevo completo (renombrado atómico).")]
        [InlineData("colocando", 143, "", " (la señal 15)", "Se interrumpió durante el renombrado atómico del contenido nuevo: '/srv/app/f.txt' tiene su contenido anterior (o no existe, si era nuevo) o el nuevo completo, nunca una mezcla. Compruébalo con ssh_stat o ssh_read_file antes de repetirla.")]
        [InlineData("creando", 143, "", " (la señal 15)", "'/srv/app/f.txt', que no existía, puede haber quedado creado con solo una parte del contenido nuevo. Compruébalo con ssh_stat o ssh_read_file antes de repetirla.")]
        [InlineData("creando", 1, "cat: write error: No space left on device", "", "'/srv/app/f.txt', que no existía, puede haber quedado creado con solo una parte del contenido nuevo. Compruébalo con ssh_stat o ssh_read_file antes de repetirla.")]
        [InlineData("ninguna", 130, "", " (la señal 2)", "No se llegó a modificar '/srv/app/f.txt'.")]
        public void MensajeError_TrasPonerElContenidoOConUnaSenal_DiceComoQuedoElArchivo(string fase, int codigo, string texto, string senal, string sabido)
        {
            // Act
            string mensaje = InformeEscritura.Leer((texto.Length == 0 ? string.Empty : texto + "\n") + Anuncios(Final("limpio", fase)), Id).MensajeError("por defecto", "/srv/app/f.txt", codigo, Id);

            // Assert
            _ = mensaje.Should().Be($"La escritura en '/srv/app/f.txt' terminó con el código {codigo}{senal} (petición {Id}). {sabido}" + (texto.Length == 0 ? string.Empty : $" Salida del script: {texto}"));
        }

        // Una señal que llega antes de que el script tenga sus trampas lo mata sin que anuncie nada: aún no había tocado el archivo. El error era
        // solo lo que escribe bash al recogerlo. Con el 130 no se sabe: el Ctrl+C de un ssh_input hace que el terminal tire lo que el script
        // acababa de anunciar. Un código más alto que los de las señales no es el de una.
        [Theory]
        [InlineData("Terminated", 143, " (la señal 15)", "No consta ninguna modificación de '/srv/app/f.txt'.")]
        [InlineData("", 137, " (SIGKILL: p. ej. el OOM killer o un kill -9)", "No consta ninguna modificación de '/srv/app/f.txt'.")]
        [InlineData("", 130, " (la señal 2)", "No se sabe si '/srv/app/f.txt' se modificó. Compruébalo con ssh_stat o ssh_read_file antes de repetirla.")]
        public void MensajeError_DeUnaSenalSinNingunAnuncio_DiceLoQueSeSabeDelArchivo(string texto, int codigo, string senal, string sabido)
        {
            // Act
            string mensaje = InformeEscritura.Leer(texto + "\n", Id).MensajeError("por defecto", "/srv/app/f.txt", codigo, Id);

            // Assert
            _ = mensaje.Should().Be($"La escritura en '/srv/app/f.txt' terminó con el código {codigo}{senal} sin que el script confirmara cómo terminó (petición {Id}). {sabido}"
                + (texto.Length == 0 ? string.Empty : $" Salida del script: {texto}"));
            _ = InformeEscritura.Leer(texto + "\n", Id).MensajeError("por defecto", "/srv/app/f.txt", 255, Id).Should().Be(texto.Length == 0 ? "por defecto" : texto);
        }

        // Tampoco se sabe si se descartó el principio de la salida: lo que falta puede ser lo que anunció. Con su final sí, que va detrás.
        [Theory]
        [InlineData(false, "No se sabe si '/srv/app/f.txt' se modificó. Compruébalo con ssh_stat o ssh_read_file antes de repetirla.")]
        [InlineData(true, "No consta ninguna modificación de '/srv/app/f.txt'.")]
        public void MensajeError_DeUnaSenalConLaSalidaIncompleta_SoloDiceQueNoConstaSiLlegoElFinal(bool isFinal, string sabido)
        {
            // Act
            string mensaje = InformeEscritura.Leer(isFinal ? Anuncios(Final("limpio")) : "Terminated\n", Id, isSalidaCompleta: false).MensajeError("por defecto", "/srv/app/f.txt", 143, Id);

            // Assert
            _ = mensaje.Should().Contain($"(petición {Id}). {sabido} La salida del script superó el máximo de bytes por petición");
        }

        // Si la trampa tuvo que restaurar el original, o no pudo, el error es el del script, que ya lo dice.
        [Theory]
        [InlineData("limpio", "restaurado", "Error: se interrumpió la escritura en el sitio de f.txt; se ha restaurado su contenido original.")]
        [InlineData("conservados", "fallido", "Error: se interrumpió la escritura en el sitio de f.txt y no se pudo restaurar su contenido original: la copia de seguridad del original está en /srv/x.")]
        public void MensajeError_DeUnaSenalConElOriginalRestaurado_EsElDelScript(string limpieza, string fase, string error)
        {
            // Act
            string mensaje = InformeEscritura.Leer(error + "\n" + Anuncios(Final(limpieza, fase)), Id).MensajeError("por defecto", "/srv/app/f.txt", 130, Id);

            // Assert
            _ = mensaje.Should().Be(error);
        }

        // El error del script lleva las rutas de la copia y del contenido nuevo, y con una carpeta muy larga no cabe entero: lo que se recorta es
        // justo lo que hace falta para recuperar el archivo. Lo da el anuncio final.
        [Theory]
        [InlineData(1)]
        [InlineData(143)]
        public void MensajeError_SinPoderRestaurarYConUnErrorQueNoCabe_DaLasRutasDeLoQueSeConserva(int codigo)
        {
            // Arrange
            string error = $"Error: falló la escritura en el sitio de /srv/{new string('a', 1200)}/f.txt y no se pudo restaurar su contenido original: la copia está en /srv/{new string('a', 1200)}/x";

            // Act
            string mensaje = InformeEscritura.Leer(error + "\n" + Anuncios(Final("conservados", "fallido", temporal: Temporal, copia: Copia)), Id).MensajeError("por defecto", "/srv/app/f.txt", codigo, Id);

            // Assert
            _ = mensaje.Should().Contain($"'/srv/app/f.txt' quedó a medio escribir y no se pudo restaurar: la copia de seguridad del original está en '{Copia}' y el contenido nuevo en '{Temporal}'");
        }

        // El script no pudo borrar un temporal que acababa de crear y cuya ruta aún no había anunciado: se dice cómo se llama, con el nombre del
        // archivo, escapado como en el resto del texto. Con '.tmp.*' a secas no se encontraba: el nombre va delante.
        [Theory]
        [InlineData("f.txt")]
        [InlineData("mi\narchivo.txt")]
        public void ConRestosSinSuRuta_DiceComoSeLlamaElTemporalQuePudoQuedar(string nombre)
        {
            // Arrange
            InformeEscritura informe = InformeEscritura.Leer(Anuncios(Final("restos")), Id);
            string visible = HerramientasSsh.RutaVisible(nombre);
            string esperado = $"No se llegó a modificar '/srv/app/{visible}'. No se pudo borrar un temporal del script: quedó en la carpeta del archivo ('.{visible}.tmp.*' o '.{visible}.orig.*'; con un enlace simbólico, la carpeta y el nombre de su destino) o en /tmp ('.ns_*').";

            // Act
            string interrumpida = informe.MensajeInterrupcion($"/srv/app/{nombre}", EstadoPeticionEnum.Cancelado, Id, null, isEjecutada: true);
            string fallida = informe.MensajeError("por defecto", $"/srv/app/{nombre}", 143, Id);

            // Assert
            _ = visible.Should().NotContain("\n");
            _ = interrumpida.Should().EndWith(esperado);
            _ = fallida.Should().EndWith(esperado);
        }

        // El script copia el archivo nuevo cuando no puede enlazarlo, sea porque el sistema de archivos no tiene enlaces duros o porque
        // una política del servidor no deja crearlos: el aviso dice lo que se sabe, no cuál de las dos.
        [Fact]
        public void AvisoExito_DeUnArchivoNuevoCopiado_NoDaPorHechoPorQueNoSeEnlazo()
        {
            // Act
            string aviso = InformeEscritura.Leer(Anuncios("fase colocando", "fase creando", "fase creado", Final("limpio", "creado")), Id).AvisoExito();

            // Assert
            _ = aviso.Should().Be(" Escritura no atómica: ahí no se pueden crear enlaces duros, así que el archivo nuevo se creó copiando el contenido.");
        }

        private const string NoConfirmado = " El script no confirmó cómo terminó (pudo interrumpirse o perderse su salida después de lo anterior, que es lo último que anunció): compruébalo con ssh_stat o ssh_read_file.";
        private const string AMedioEscribir = $"'/srv/app/f.txt' puede haber quedado a medio escribir. Tras la interrupción, el script restaura el original desde la copia de seguridad y solo después borra la copia y el contenido nuevo; si no lo consigue, la copia del original queda en '{Copia}' y el contenido nuevo en '{Temporal}' (para recuperar el original, copia la primera sobre el archivo).";

        public static TheoryData<string, string> Interrupciones => new()
        {
            { $"tmp {Base64(Temporal)}\n{Final("limpio")}", "No se llegó a modificar '/srv/app/f.txt'." },
            { $"tmp {Base64(Temporal)}", $"No consta ninguna modificación de '/srv/app/f.txt'. Si la limpieza no llegó a ejecutarse, pueden quedar en el servidor el temporal '{Temporal}'.{NoConfirmado}" },
            { $"tmp {Base64(Temporal)}\nfase colocando", $"Se interrumpió mientras se colocaba el contenido nuevo: si '/srv/app/f.txt' ya existía, tiene su contenido anterior o el nuevo completo, nunca una mezcla; si era nuevo, puede que no exista, que esté completo o, si ahí no se pueden crear enlaces duros, que tenga solo una parte. Si la limpieza no llegó a ejecutarse, pueden quedar en el servidor el temporal '{Temporal}'.{NoConfirmado}" },
            { $"fase colocando\nfase colocado\n{Final("limpio", "colocado")}", "'/srv/app/f.txt' ya tiene el contenido nuevo completo (renombrado atómico)." },
            { "fase colocando\nfase colocado", $"'/srv/app/f.txt' ya tiene el contenido nuevo completo (renombrado atómico).{NoConfirmado}" },
            { "fase creando\nfase creado", $"'/srv/app/f.txt' ya se creó con el contenido nuevo completo.{NoConfirmado}" },
            { "fase escribiendo\nfase escrito -", $"'/srv/app/f.txt' ya tiene el contenido nuevo completo (escrito en el sitio).{NoConfirmado}" },
            { "fase colocando\nfase creando", $"'/srv/app/f.txt', que no existía, puede haber quedado creado con solo una parte del contenido nuevo.{NoConfirmado}" },
            { $"tmp {Base64(Temporal)}\ncopia {Base64(Copia)}\nfase escribiendo", AMedioEscribir + NoConfirmado },
            { $"tmp {Base64(Temporal)}\ncopia {Base64(Copia)}\nfase escribiendo\nfase restaurando", AMedioEscribir + NoConfirmado },
            { $"tmp {Base64(Temporal)}\ncopia {Base64(Copia)}\nfase escribiendo\nfase restaurando\nfase fallido\n{Final("conservados", "fallido", temporal: Temporal, copia: Copia)}", $"'/srv/app/f.txt' quedó a medio escribir y no se pudo restaurar: la copia de seguridad del original está en '{Copia}' y el contenido nuevo en '{Temporal}' (no se han borrado; para recuperar el original, copia la primera sobre el archivo)." },
            { $"tmp {Base64(Temporal)}\ncopia {Base64(Copia)}\nfase escribiendo\nfase restaurando\nfase restaurado\n{Final("limpio", "restaurado")}", "Se restauró el contenido original de '/srv/app/f.txt'." },
            { $"tmp {Base64(Temporal)}\ncopia {Base64(Copia)}\nfase escribiendo\nfase escrito\n{Final("limpio", "escrito")}", "'/srv/app/f.txt' ya tiene el contenido nuevo completo (escrito en el sitio)." },
            { "fase anexando", $"Al final de '/srv/app/f.txt' puede haberse anexado solo una parte del contenido.{NoConfirmado}" },
        };

        // Solo se afirma lo que el script llegó a anunciar: la última fase y, si no los borró, dónde quedan los temporales.
        // Si no confirmó cómo terminó (falta su anuncio final: la salida se cortó o sigue en marcha), se dice que es lo
        // último anunciado.
        [Theory]
        [MemberData(nameof(Interrupciones))]
        public void MensajeInterrupcion_DiceQuePasoConElArchivoSegunLaUltimaFaseAnunciada(string anuncios, string esperado)
        {
            // Arrange
            string salida = Anuncios(anuncios.Split('\n'));

            // Act
            string mensaje = InformeEscritura.Leer(salida, Id).MensajeInterrupcion("/srv/app/f.txt", EstadoPeticionEnum.TiempoAgotado, Id, null, isEjecutada: true);

            // Assert
            _ = mensaje.Should().Be($"La escritura en '/srv/app/f.txt' no terminó (estado: TiempoAgotado; petición {Id}). {esperado}");
        }

        // Si la salida superó el máximo por petición y se descartó su principio, pueden faltar anuncios: no se afirma que no se
        // modificó nada y se dice por qué. Si el anuncio final llegó (está al final, que es lo que se conserva), el mensaje
        // dice que el script anunció que terminó, no que no lo confirmó; sin él, que no lo confirmó.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void SalidaIncompleta_NoSeApoyaEnLosAnunciosQueQuedanYDiceSiLlegoElFinal(bool isFinal)
        {
            // Arrange
            string Terminado(string fase) => isFinal ? Anuncios(Final("limpio", fase)) : string.Empty;
            InformeEscritura informe = InformeEscritura.Leer(Anuncios("fase restaurado") + Terminado("restaurado"), Id, isSalidaCompleta: false);

            // Act
            string interrupcion = InformeEscritura.Leer(Terminado("ninguna"), Id, isSalidaCompleta: false).MensajeInterrupcion("f.txt", EstadoPeticionEnum.TiempoAgotado, Id, null, isEjecutada: true);
            string error = informe.MensajeError("por defecto", "f.txt", 1, Id);
            string exito = InformeEscritura.Leer(Anuncios("fase colocando", "fase colocado") + Terminado("colocado"), Id, isSalidaCompleta: false).AvisoExito();
            string colocando = InformeEscritura.Leer(Anuncios("fase colocando") + Terminado("colocando"), Id, isSalidaCompleta: false).MensajeInterrupcion("f.txt", EstadoPeticionEnum.TiempoAgotado, Id, null, isEjecutada: true);

            // Assert
            string descartada = isFinal
                ? "La salida del script superó el máximo de bytes por petición y se descartó su principio: el script anunció que terminó, pero puede faltar parte de lo que anunció antes."
                : "La salida del script superó el máximo de bytes por petición y se descartó su principio: puede faltar parte de lo que anunció.";
            _ = interrupcion.Should().Contain("No consta ninguna modificación de 'f.txt'.").And.NotContain("No se llegó a modificar").And.Contain(descartada);
            _ = exito.Should().Be($" {descartada}");
            _ = colocando.Should().Contain("si era nuevo, puede que no exista, que esté completo o, si ahí no se pueden crear enlaces duros, que tenga solo una parte.").And.Contain(descartada);
            if (isFinal)
            {
                _ = interrupcion.Should().NotContain("no confirmó");
                _ = error.Should().StartWith($"La escritura en 'f.txt' terminó con el código 1; el script anunció que terminó, pero se descartó el principio de su salida (petición {Id}). Se restauró el contenido original de 'f.txt'. {descartada}");
            }
            else
            {
                _ = interrupcion.Should().Contain(NoConfirmado.Trim());
                _ = error.Should().StartWith($"La escritura en 'f.txt' terminó con el código 1 sin que el script confirmara cómo terminó (petición {Id}").And.Contain(descartada);
            }
        }

        // La ruta (resuelta con el directorio de trabajo, que viene del servidor) y las de la copia y el temporal (que anuncia
        // el script) salen con sus saltos, separadores de línea y demás controles escapados, como el directorio: no parten la
        // línea que lee el modelo ni imitan otra de native_ssh.
        [Fact]
        public void Mensajes_EscapanLosControlesDeLaRutaYDeLasRutasAnunciadas()
        {
            // Arrange
            const string Visible = @"/srv/d\u2028e\nf";
            const string Real = "/srv/d\u2028e\nf";
            string anuncios = Anuncios($"tmp {Base64(Real + "/.f.tmp.Ab")}", $"copia {Base64(Real + "/.f.orig.Cd")}", "fase escribiendo");

            // Act
            string interrupcion = InformeEscritura.Leer(anuncios, Id).MensajeInterrupcion(Real + "/f.txt", EstadoPeticionEnum.TiempoAgotado, Id, null, isEjecutada: true);
            string error = InformeEscritura.Leer(anuncios + Anuncios("fase fallido"), Id).MensajeError("por defecto", Real + "/f.txt", 1, Id);

            // Assert
            _ = new[] { interrupcion, error }.Should().AllSatisfy(m => m.Should().NotContain("\u2028").And.NotContain("e\nf").And.Contain(Visible + "/f.txt").And.Contain(Visible + "/.f.orig.Cd"));
        }

        // Lo que el script anuncia en base64 (la copia, el temporal, la orden de las capacidades, un anuncio ilegible) se decodifica
        // aquí, después de tapar la salida del shell: base64 no es ninguna forma de un secreto. Al citarlo se tapa con los secretos
        // de la sesión de la petición (los que recibe Leer), sin depender del contexto de una llamada, y después se escapa: un
        // secreto con una comilla y un separador de línea, escapado antes, ya no se reconocía.
        [Fact]
        public void Mensajes_ConLosSecretosDeLaSesion_LoAnunciadoEnBase64SaleTapado()
        {
            // Arrange
            const string Secreto = "Qx7v\"Wz\u2028n-k9";
            NativeSsh.Buffers.SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            string anuncios = Anuncios($"tmp {Base64("/srv/" + Secreto + "/.f.tmp.Ab")}", $"copia {Base64("/srv/" + Secreto + "/.f.orig.Cd")}", $"capacidad {Base64("setcap cap_net_bind_service=ep " + Secreto)}", "fase escribiendo");

            // Act
            string interrupcion = InformeEscritura.Leer(anuncios, Id, secretos: secretos).MensajeInterrupcion("/srv/app/f.txt", EstadoPeticionEnum.TiempoAgotado, Id, null, isEjecutada: true);
            string error = InformeEscritura.Leer(anuncios + Anuncios("fase fallido"), Id, secretos: secretos).MensajeError("por defecto", "/srv/app/f.txt", 1, Id);
            string capacidades = InformeEscritura.Leer(anuncios + Anuncios("fase escrito capacidades", Final("limpio", "escrito", "capacidades")), Id, secretos: secretos).AvisoExito();
            string ilegible = InformeEscritura.Leer(Anuncios($"tmp {Base64("(ilegible: " + Secreto)}", $"copia {Base64(Copia)}", "fase escribiendo"), Id, secretos: secretos).MensajeInterrupcion("/srv/app/f.txt", EstadoPeticionEnum.TiempoAgotado, Id, null, isEjecutada: true);

            // Assert
            _ = new[] { interrupcion, error }.Should().AllSatisfy(m => m.Should().Contain("/srv/" + NativeSsh.Buffers.TapadoSecretos.Marca + "/.f.orig.Cd").And.NotContain("Qx7v").And.NotContain("n-k9"));
            _ = capacidades.Should().NotContain("Qx7v").And.NotContain("n-k9");
            _ = ilegible.Should().NotContain("Qx7v").And.NotContain("n-k9");
        }

        // Un anuncio que no se puede decodificar se cita tal como llegó (sin base64 válido, o con bytes que no son UTF-8): lo citado
        // es texto del servidor y lleva el secreto de la sesión tal cual (un secreto con el alfabeto de base64), tapado.
        [Theory]
        [InlineData("!!Kq7WZ3Pm!!", "que no es base64 válido")]
        [InlineData("////Kq7WZ3Pm", "tiene bytes que no son UTF-8")]
        public void AnuncioIlegible_ConUnSecretoDeLaSesion_SaleTapado(string copia, string motivo)
        {
            // Arrange
            const string Secreto = "Kq7WZ3Pm";
            NativeSsh.Buffers.SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            string anuncios = Anuncios($"tmp {Base64("/srv/app/.f.tmp.Ab")}", $"copia {copia}", "fase escribiendo");

            // Act
            string interrupcion = InformeEscritura.Leer(anuncios, Id, secretos: secretos).MensajeInterrupcion("/srv/app/f.txt", EstadoPeticionEnum.TiempoAgotado, Id, null, isEjecutada: true);

            // Assert
            _ = interrupcion.Should().Contain(motivo).And.Contain(NativeSsh.Buffers.TapadoSecretos.Marca).And.NotContain(Secreto);
        }


        // Una petición que no llegó a ejecutarse (cancelada en la cola) no modificó nada, sin matices.
        [Fact]
        public void MensajeInterrupcion_PeticionQueNoLlegoAEjecutarse_DiceQueNoSeModifico()
        {
            // Act
            string mensaje = InformeEscritura.Leer(string.Empty, Id).MensajeInterrupcion("f.txt", EstadoPeticionEnum.Cancelado, Id, "Cancelada antes de empezar.", isEjecutada: false);

            // Assert
            _ = mensaje.Should().EndWith("No se llegó a ejecutar: 'f.txt' no se ha modificado. Cancelada antes de empezar.");
        }

        // Sin haber podido leer la salida del script, lo que se sabe por la petición sigue mandando: si no llegó a ejecutarse, no
        // modificó nada.
        [Fact]
        public void MensajeInterrupcion_SinSalidaDeUnaPeticionQueNoLlegoAEjecutarse_DiceQueNoSeModifico()
        {
            // Act
            string mensaje = InformeEscritura.Leer(string.Empty, Id, porQueSinSalida: "native_ssh la descartó").MensajeInterrupcion("f.txt", EstadoPeticionEnum.Cancelado, Id, null, isEjecutada: false);

            // Assert
            _ = mensaje.Should().EndWith("No se llegó a ejecutar: 'f.txt' no se ha modificado.");
        }

        // La salida del script (sin sus anuncios) va en el error también con una fase anunciada: ssh_output no da la de una
        // petición interna, así que es el único sitio donde se ve (p. ej. «No space left on device»).
        [Fact]
        public void MensajeInterrupcion_AnadeElAvisoDeLaPeticionYLaSalidaDelScript()
        {
            // Act
            string sinAnuncios = InformeEscritura.Leer("[sudo] password for ana: \n", Id).MensajeInterrupcion("f.txt", EstadoPeticionEnum.Cancelado, Id, "Cancelado: se envió Ctrl+C al proceso.", isEjecutada: true);
            string conAnuncios = InformeEscritura.Leer("Error: x\n" + Anuncios("fase colocando", "fase colocado", Final("limpio", "colocado")), Id).MensajeInterrupcion("f.txt", EstadoPeticionEnum.Cancelado, Id, null, isEjecutada: true);

            // Assert
            _ = sinAnuncios.Should().EndWith($"No consta ninguna modificación de 'f.txt'.{NoConfirmado} Cancelado: se envió Ctrl+C al proceso. Salida del script: [sudo] password for ana:");
            _ = conAnuncios.Should().EndWith("'f.txt' ya tiene el contenido nuevo completo (renombrado atómico). Salida del script: Error: x");
        }

        // Lo que el núcleo quita al escribir en el sitio y no se pudo devolver se dice explícitamente, con el valor original
        // de las capacidades para poder devolverlas; si se devolvió todo, se dice que se comprobó.
        [Fact]
        public void Perdidos_SeDicenExplicitamenteEnElExitoEnElErrorYEnLaInterrupcion()
        {
            // Arrange
            string anuncios = RutasCreadas + Anuncios($"capacidad {Base64("setfattr -n security.capability -v 0x0100000200")}", "fase escribiendo");

            // Act
            string exito = InformeEscritura.Leer(anuncios + Anuncios("fase escrito setuid,setgid,capacidades", Final("limpio", "escrito", "setuid,setgid,capacidades")), Id).AvisoExito();
            string sinComprobar = InformeEscritura.Leer(anuncios + Anuncios("fase escrito capacidades?", Final("limpio", "escrito", "capacidades?")), Id).AvisoExito();
            string todoDevuelto = InformeEscritura.Leer(anuncios + Anuncios("fase escrito -", Final("limpio", "escrito")), Id).AvisoExito();
            string error = InformeEscritura.Leer(anuncios + Anuncios("fase restaurando", "fase restaurado setuid", Final("limpio", "restaurado", "setuid")) + "Error: falló.\n", Id).MensajeError("x", "f", 1, Id);
            string interrupcion = InformeEscritura.Leer(anuncios + Anuncios("fase restaurando", "fase restaurado capacidades", Final("limpio", "restaurado", "capacidades")), Id).MensajeInterrupcion("f", EstadoPeticionEnum.TiempoAgotado, Id, null, isEjecutada: true);

            // Assert
            _ = exito.Should().Contain("con estas excepciones. ATENCIÓN: el núcleo quitó al escribir el bit setuid y no se pudo devolver (chmod u+s, como propietario o con sudo=true). el núcleo quitó al escribir el bit setgid")
                .And.EndWith("hace falta sudo=true y setfattr o setcap. Para devolverlas, con privilegios: «setfattr -n security.capability -v 0x0100000200 <archivo>».");
            _ = sinComprobar.Should().EndWith("ATENCIÓN: no se pudo comprobar si el archivo tenía capacidades (security.capability): en el servidor no hay getfattr ni getcap; si las tenía, el núcleo las borró al escribir.");
            _ = new[] { exito, sinComprobar }.Should().AllSatisfy(aviso => aviso.Should().NotContain("se devolvieron y se comprobaron"));
            _ = todoDevuelto.Should().EndWith("El modo con sus bits setuid y setgid y las capacidades (security.capability), que el núcleo quita al escribir en un archivo (los bits, salvo si escribe root), se devolvieron y se comprobaron.").And.NotContain("ATENCIÓN");
            _ = error.Should().Be("Error: falló. ATENCIÓN: el núcleo quitó al escribir el bit setuid y no se pudo devolver (chmod u+s, como propietario o con sudo=true).");
            _ = interrupcion.Should().EndWith("Se restauró el contenido original de 'f'. ATENCIÓN: el núcleo borró al escribir las capacidades del archivo (security.capability) y no se pudieron devolver: hace falta sudo=true y setfattr o setcap. Para devolverlas, con privilegios: «setfattr -n security.capability -v 0x0100000200 <archivo>».");
        }

        // Si el script confirmó cómo terminó (su anuncio final) o falló antes de anunciar nada, el error es el suyo.
        [Fact]
        public void MensajeError_EsElTextoDelScriptSinLosAnuncios()
        {
            // Act
            InformeEscritura informe = InformeEscritura.Leer(RutasCreadas + Anuncios("fase escribiendo", "fase restaurando", "fase restaurado") + "Error: falló la escritura en el sitio de f.txt; se ha restaurado su contenido original.\n" + Anuncios(Final("limpio", "restaurado")), Id);

            // Assert
            _ = informe.MensajeError("por defecto", "f.txt", 1, Id).Should().Be("Error: falló la escritura en el sitio de f.txt; se ha restaurado su contenido original.");
            _ = InformeEscritura.Leer(Anuncios(Final("limpio")), Id).MensajeError("por defecto", "f.txt", 1, Id).Should().Be("por defecto");
            _ = InformeEscritura.Leer("Error: la ruta es un directorio: f.txt\n", Id).MensajeError("por defecto", "f.txt", 1, Id).Should().Be("Error: la ruta es un directorio: f.txt");
        }

        public static TheoryData<string, string> FallosSinConfirmar => new()
        {
            { $"tmp {Base64(Temporal)}\ncopia {Base64(Copia)}\nfase escribiendo", $"'/srv/app/f.txt' puede haber quedado a medio escribir y el script ya no lo restaurará: la copia de seguridad del original está en '{Copia}' y el contenido nuevo en '{Temporal}' (para recuperar el original, copia la primera sobre el archivo)." },
            { $"tmp {Base64(Temporal)}\ncopia {Base64(Copia)}\nfase escribiendo\nfase restaurando", $"'/srv/app/f.txt' puede haber quedado a medio escribir y el script ya no lo restaurará: la copia de seguridad del original está en '{Copia}' y el contenido nuevo en '{Temporal}' (para recuperar el original, copia la primera sobre el archivo)." },
            { $"tmp {Base64(Temporal)}", $"No consta ninguna modificación de '/srv/app/f.txt'. Si la limpieza no llegó a ejecutarse, pueden quedar en el servidor el temporal '{Temporal}'." },
            { "fase anexando", "Al final de '/srv/app/f.txt' puede haberse anexado solo una parte del contenido. Compruébalo con ssh_stat o ssh_read_file antes de repetirla." },
            { "fase colocando", "Se interrumpió mientras se colocaba el contenido nuevo: si '/srv/app/f.txt' ya existía, tiene su contenido anterior o el nuevo completo, nunca una mezcla; si era nuevo, puede que no exista, que esté completo o, si ahí no se pueden crear enlaces duros, que tenga solo una parte. Compruébalo con ssh_stat o ssh_read_file antes de repetirla." },
            { "fase colocando\nfase creando", "'/srv/app/f.txt', que no existía, puede haber quedado creado con solo una parte del contenido nuevo. Compruébalo con ssh_stat o ssh_read_file antes de repetirla." },
        };

        // Un código distinto de 0 sin el anuncio final, con algo ya anunciado: el script murió a mitad (SIGKILL del OOM killer,
        // kill -9) y no dejó su propio error, o no tiene trampa de salida (anexar). El mensaje dice el estado según lo último
        // anunciado, las rutas y el id.
        [Theory]
        [MemberData(nameof(FallosSinConfirmar))]
        public void MensajeError_SinElAnuncioFinalDelScript_DiceElEstadoSegunLoAnunciadoYElId(string anuncios, string esperado)
        {
            // Arrange
            string salida = Anuncios(anuncios.Split('\n'));

            // Act
            string mensaje = InformeEscritura.Leer(salida, Id).MensajeError("Fallo al escribir (código 137).", "/srv/app/f.txt", 137, Id);

            // Assert
            _ = mensaje.Should().Be($"La escritura en '/srv/app/f.txt' terminó con el código 137 (SIGKILL: p. ej. el OOM killer o un kill -9) sin que el script confirmara cómo terminó (petición {Id}). {esperado}");
        }

        // Lo que el script llegó a escribir en su salida (sin los anuncios) se añade al final.
        [Fact]
        public void MensajeError_SinElAnuncioFinalConSalidaDelScript_LaAnade()
        {
            // Act
            string mensaje = InformeEscritura.Leer(RutasCreadas + Anuncios("fase escribiendo") + "cat: error de escritura\n", Id).MensajeError("x", "f.txt", 1, Id);

            // Assert
            _ = mensaje.Should().StartWith($"La escritura en 'f.txt' terminó con el código 1 sin que el script confirmara cómo terminó (petición {Id}). 'f.txt' puede haber quedado a medio escribir").And.EndWith(" Salida del script: cat: error de escritura");
        }

        // Interrumpida escribiendo o restaurando en el sitio, el script sigue en marcha: con el candado tomado, el error dice
        // que las operaciones nuevas sobre el archivo fallan hasta que termine (y, si no se pudo comprobar que esté sobre el
        // archivo de la ruta, en qué caso no excluye); sin candado, por qué y que no se escriba en él hasta comprobar que
        // terminó; sin anuncio del candado (o con uno desconocido), nada.
        [Theory]
        [InlineData("candado tomado", nameof(CandadoEscrituraEnum.Tomado), "Mientras el script siga en marcha tiene tomado el candado del archivo (flock): las escrituras, los anexados y los reemplazos nuevos sobre él fallan al momento sin tocarlo; reintenta cuando termine.")]
        [InlineData("candado sin_comprobar", nameof(CandadoEscrituraEnum.SinComprobar), "Mientras el script siga en marcha tiene tomado el candado del archivo (flock): las escrituras, los anexados y los reemplazos nuevos sobre él fallan al momento sin tocarlo; reintenta cuando termine. Pero no se pudo comprobar que quedara sobre el archivo que está en la ruta (en el servidor no hay /proc, ni stat de GNU coreutils, python3 o perl con que comparar los inodos, o no se pudo consultar la ruta): si otro proceso lo sustituyó justo mientras se tomaba, no excluye a nadie.")]
        [InlineData("candado ninguno", nameof(CandadoEscrituraEnum.SinHerramienta), "El script no pudo tomar el candado del archivo (flock): en el servidor no hay flock (de util-linux, o uno sin -E como el de busybox que funcione), python3 ni perl que lo consigan, o el sistema de archivos no admite flock. Hasta que el script termine, una escritura nueva sobre el archivo podría mezclarse con la restauración: antes de escribir, comprueba con ssh_stat o ssh_read_file que ya terminó.")]
        [InlineData("candado sin_abrir", nameof(CandadoEscrituraEnum.SinAbrir), "El script no pudo tomar el candado del archivo (flock): no pudo abrirlo ni para leer ni para anexar (sin permiso, o el archivo desapareció entretanto). Hasta que el script termine, una escritura nueva sobre el archivo podría mezclarse con la restauración: antes de escribir, comprueba con ssh_stat o ssh_read_file que ya terminó.")]
        [InlineData("candado otro", nameof(CandadoEscrituraEnum.SinAnuncio), null)]
        [InlineData(null, nameof(CandadoEscrituraEnum.SinAnuncio), null)]
        public void MensajeInterrupcion_EscribiendoEnElSitio_DiceQuePasaConLasEscriturasNuevas(string? anuncio, string candado, string? esperado)
        {
            // Arrange
            string anuncios = (anuncio is null ? string.Empty : Anuncios(anuncio)) + RutasCreadas + Anuncios("fase escribiendo");

            // Act
            InformeEscritura informe = InformeEscritura.Leer(anuncios, Id);
            string mensaje = informe.MensajeInterrupcion("f.txt", EstadoPeticionEnum.Cancelado, Id, null, isEjecutada: true);
            string trasSigkill = informe.MensajeError("x", "f.txt", 137, Id);

            // Assert
            _ = informe.Candado.ToString().Should().Be(candado);
            _ = esperado is null
                ? mensaje.Should().NotContain("candado")
                : mensaje.Should().Contain($"(para recuperar el original, copia la primera sobre el archivo). {esperado} El script no confirmó");
            _ = trasSigkill.Should().NotContain("candado", "con el script muerto ya no hay restauración en curso");
        }

        // Una escritura terminada sin candado (ninguna herramienta pudo tomarlo, o no se pudo abrir el archivo) o con un
        // candado que no se pudo comprobar lo avisa, con el motivo; con el candado tomado y comprobado, nada.
        [Theory]
        [InlineData("candado ninguno", " El script no pudo tomar el candado del archivo (flock): en el servidor no hay flock (de util-linux, o uno sin -E como el de busybox que funcione), python3 ni perl que lo consigan, o el sistema de archivos no admite flock. La escritura no estuvo protegida frente a otra simultánea sobre el mismo archivo.")]
        [InlineData("candado sin_abrir", " El script no pudo tomar el candado del archivo (flock): no pudo abrirlo ni para leer ni para anexar (sin permiso, o el archivo desapareció entretanto). La escritura no estuvo protegida frente a otra simultánea sobre el mismo archivo.")]
        [InlineData("candado sin_comprobar", " El script tomó el candado del archivo (flock), pero no se pudo comprobar que quedara sobre el archivo que está en la ruta (en el servidor no hay /proc, ni stat de GNU coreutils, python3 o perl con que comparar los inodos, o no se pudo consultar la ruta): si otro proceso lo sustituyó justo mientras se tomaba, la escritura no estuvo protegida frente a otra simultánea sobre el mismo archivo.")]
        [InlineData("candado tomado", "")]
        [InlineData("candado otro", "")]
        public void AvisoSinCandado_SoloSiNoSePudoTomarOComprobar(string anuncio, string esperado)
        {
            // Act
            InformeEscritura informe = InformeEscritura.Leer(Anuncios(anuncio, "fase colocado", Final("limpio", "colocado")), Id);

            // Assert
            _ = informe.AvisoExito().Should().Be(informe.AvisoSinCandado());
            _ = informe.AvisoSinCandado().Should().Be(esperado);
        }

        // Una ruta anunciada que no es base64 (la línea llegó cortada o mezclada) o cuyo contenido no es UTF-8 (un nombre de
        // Linux con otra codificación) no se pierde: el mensaje la da tal como llegó, sin comillas (no es una ruta que copiar).
        // La orden de las capacidades, igual, dicha como orden.
        [Theory]
        [InlineData("L3Nydi9h!!", "el servidor anunció {0} como 'L3Nydi9h!!', que no es base64 válido)")]
        [InlineData("L3Nydi/p", "{0} tiene bytes que no son UTF-8; en base64: 'L3Nydi/p')")]
        public void Leer_ConUnaRutaIlegible_LaDaTalComoLlego(string anunciada, string esperada)
        {
            // Arrange
            string salida = Anuncios($"tmp {anunciada}", $"copia {anunciada}", $"capacidad {anunciada}", "fase fallido -");

            // Act
            InformeEscritura informe = InformeEscritura.Leer(salida, Id);
            string mensaje = informe.MensajeError("Fallo.", "/srv/f.txt", 1, "p1");

            // Assert
            string ruta = "(ilegible: " + string.Format(System.Globalization.CultureInfo.InvariantCulture, esperada, "la ruta");
            _ = informe.Temporal.Should().Be(ruta);
            _ = informe.Copia.Should().Be(ruta);
            _ = informe.Capacidad.Should().Be("(ilegible: " + string.Format(System.Globalization.CultureInfo.InvariantCulture, esperada, "la orden"));
            _ = mensaje.Should().Contain($"está en {ruta} y").And.NotContain("'(ilegible");
        }

        // Un anuncio válido (base64 y UTF-8) que el servidor manda empezando como uno ilegible no sale tal cual: lo que empieza así
        // lo compone solo native_ssh, ya escapado, y se cita sin escapar otra vez. Se dice que lo anunció así el servidor.
        [Fact]
        public void Leer_ConUnAnuncioQueEmpiezaComoUnoIlegible_DiceQueLoAnuncioAsiElServidor()
        {
            // Arrange: «(ilegible: falso)» en base64.
            string salida = Anuncios("tmp KGlsZWdpYmxlOiBmYWxzbyk=", "capacidad KGlsZWdpYmxlOiBmYWxzbyk=", "fase fallido -");

            // Act
            InformeEscritura informe = InformeEscritura.Leer(salida, Id);

            // Assert
            _ = informe.Temporal.Should().Be("(ilegible: el servidor anunció la ruta como '(ilegible: falso)', que empieza como un anuncio ilegible)");
            _ = informe.Capacidad.Should().Be("(ilegible: el servidor anunció la orden como '(ilegible: falso)', que empieza como un anuncio ilegible)");
        }
    }
}
