using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Protocolo.Respuestas;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Sesion;
using NativeSsh.Ssh;
using NativeSsh.Test.Configuracion;
using NativeSsh.Test.Utilidades;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Buffers
{
    // El texto del servidor que native_ssh transforma (lo escapa, lo sanea, lo limpia, lo corta o lo parte) con dos sesiones
    // abiertas: la propia, que lo recibió, y otra con un secreto que el servidor repite. El log tapa con los secretos de todas
    // las abiertas, pero sobre el texto ya transformado: un secreto de la otra escapado (una comilla y un separador de línea),
    // saneado (sin sus «»), limpiado (sin su U+2028), partido por el corte, por un separador o por la marca de un secreto de la
    // propia que lleva dentro ya no casaba con ninguna de sus formas y salía en el error y en el log, entero o en parte. Ahora
    // ese texto se tapa antes con los de todas las abiertas, y cada corte mide con ellas (también uno registrado entre el tapado
    // y el corte) sin partir la marca.
    [Collection(ColeccionSecretosVivos.Nombre)]
    public sealed class TextoServidorConLasAbiertasTests
    {
        // El de la sesión propia cuando la prueba no la cruza con el de la otra: no sale en ningún texto.
        private const string PropioNeutro = "Propio-Lm4Vz";
        private const string Ascii = "OtraSesion_Kq7Wz3Pm9Rt";
        private static readonly JsonSerializerOptions ComoLasRespuestas = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        // Los secretos de la otra sesión, cada uno con lo que una transformación cambia, y el de la propia que va con él.
        public static TheoryData<string, string> Variantes => new()
        {
            { "Qx7v\"Wz\u2028n-k9", PropioNeutro },
            { "DOM\\adm\u2028in9Z", PropioNeutro },
            { "Clave«Muy»Otra99", PropioNeutro },
            { "Zero\u200BWidth77", PropioNeutro },
            { "hunter2-Qx-prod-2024", "hunter2-Qx" },
            { Ascii, PropioNeutro }
        };

        // Lo que compone cada sitio con el texto del servidor 's', recibido por la sesión 'p' (por su parámetro o por el contexto
        // de la llamada, como en producción).
        private static readonly Dictionary<string, Func<string, SecretosSesion, string>> Familias = new()
        {
            ["EscaparTextoServidor(sesion)"] = static (s, p) => HerramientasSsh.EscaparTextoServidor("ruta: " + s, p),
            ["EscaparTextoServidor(contexto)"] = static (s, p) => ConContexto(p, () => HerramientasSsh.EscaparTextoServidor("ruta: " + s)),
            ["EscaparMensajeExcepcion(sftp)"] = static (s, p) => HerramientasSsh.EscaparMensajeExcepcion(new ErrorSftpException(TipoErrorSftpEnum.Otro, "fallo: ", s, " (ruta)"), p),
            ["EscaparMensajeExcepcion(otra)"] = static (s, p) => HerramientasSsh.EscaparMensajeExcepcion(new InvalidOperationException("fallo " + s), p),
            ["CitarTextoCortoServidor"] = static (s, p) => HerramientasSsh.CitarTextoCortoServidor(s, p),
            ["DirectorioVisible(sesion)"] = static (s, p) => HerramientasSsh.DirectorioVisible("/srv/" + s, p),
            ["RutaVisible(contexto)"] = static (s, p) => ConContexto(p, () => HerramientasSsh.RutaVisible("/srv/" + s + "/a.txt")),
            ["EscaparDelServidor"] = static (s, p) => (string)Privado(typeof(FabricaConexionSsh), "EscaparDelServidor").Invoke(null, ["anunció " + s, p])!,
            ["Marcar"] = static (s, p) => ConContexto(p, () => (string)Privado(typeof(HerramientasSsh), "Marcar").Invoke(null, [s])!),
            ["EscaparNombre"] = static (s, p) => ConContexto(p, () => EscaparNombre(s + "\u2029")),
            ["Sanear"] = static (s, p) => ConContexto(p, () => HerramientasSsh.Sanear(s)),
            ["Limpiar"] = static (s, p) => RespuestaSinBash.Limpiar("perfil " + s, p),
            ["DescribirSalidaDelScript"] = static (s, p) => ConContexto(p, () => InformeEscritura.DescribirSalidaDelScript("Error: " + s)),
            ["DepurarErrores"] = static (s, p) => HerramientasSsh.DepurarErrores(new ResultadoCanalExec(1, null, ReadOnlyMemory<byte>.Empty, Encoding.UTF8.GetBytes("error: " + s), false), p).Citado,
            ["ATextoTapado"] = static (s, p) => ConversorTexto.ATextoTapado(Encoding.UTF8.GetBytes("salida " + s + "\n"), p, isComoTerminal: false),
            ["Recortar"] = static (s, p) => (string)Privado(typeof(HerramientasSsh), "Recortar").Invoke(null, ["[ssh_write_file] /srv/" + s, p])!,
            ["MensajeTextoLibre(delante)"] = static (s, p) => ConContexto(p, () => MensajeTextoLibre.Componer("delante " + s + ": ", "texto", ".")),
            ["MensajeTextoLibre(texto)"] = static (s, p) => ConContexto(p, () => MensajeTextoLibre.Componer("delante: ", "texto " + s, ".")),
            ["MensajeTextoLibre(detras)"] = static (s, p) => ConContexto(p, () => MensajeTextoLibre.Componer("delante: ", "texto", " detrás " + s)),
            ["DestinoEnlace(ssh_stat)"] = static (s, p) => ConContexto(p, () => DestinoEnlaceEnJson("/srv/" + s))
        };

        public static TheoryData<string, string, string> FamiliasPorVariante()
        {
            TheoryData<string, string, string> casos = [];
            foreach (string sitio in Familias.Keys)
                foreach (object[] variante in Variantes)
                    casos.Add(sitio, (string)variante[0], (string)variante[1]);
            return casos;
        }

        // Escapado, saneado, limpiado o tapado en bytes con la sesión propia (que lleva dentro el de la otra): el secreto de la
        // otra no sale, ni entero ni en parte, en el texto ni en el log.
        [Theory]
        [MemberData(nameof(FamiliasPorVariante))]
        public void Familia_SecretoDeOtraSesionAbierta_NoSaleNiEnteroNiEnParte(string sitio, string secreto, string propio)
        {
            // Arrange
            SecretosSesion p = new();
            SecretosSesion otra = new();
            _ = p.Registrar(Encoding.UTF8.GetBytes(propio));
            _ = otra.Registrar(Encoding.UTF8.GetBytes(secreto));
            try
            {
                // Act
                string texto = Familias[sitio]($"antes {secreto} después", p);
                string control = Familias[sitio]($"antes {TrozosSecreto.Neutro(secreto)} después", p);

                // Assert
                Comprobar(sitio, secreto, texto, control, isEnteroAdmitido: false);
            }
            finally
            {
                otra.Liberar();
                p.Liberar();
            }
        }

        // Un sitio que corta: 'Corte' en caracteres; con 'IsIzquierda', se queda con lo de detrás de él (los últimos
        // caracteres). Con 'IsSinTapar', el sitio no tapa antes de cortar (la vista previa, tapada en bytes con su sesión, y el
        // aviso de una búsqueda, ya tapado al leerlo): el secreto entero de la otra puede salir, como en la salida de un comando
        // (la respuesta tapa los de su sesión), pero no un trozo suyo partido por el corte.
        private sealed record SitioCorte(Func<string, SecretosSesion, string> Componer, int Corte, bool IsIzquierda = false, bool IsSinTapar = false);

        private static readonly Dictionary<string, SitioCorte> Cortes = new()
        {
            ["CitarTextoCortoServidor"] = new(static (s, p) => HerramientasSsh.CitarTextoCortoServidor(s, p), 256),
            ["EscaparMensajeExcepcion(sftp)"] = new(static (s, p) => HerramientasSsh.EscaparMensajeExcepcion(new ErrorSftpException(TipoErrorSftpEnum.Otro, string.Empty, s, string.Empty), p), 256),
            ["Sanear"] = new(static (s, p) => ConContexto(p, () => HerramientasSsh.Sanear(s)), 200),
            ["Limpiar"] = new(static (s, p) => RespuestaSinBash.Limpiar(s, p), 300),
            ["Recortar"] = new(static (s, p) => (string)Privado(typeof(HerramientasSsh), "Recortar").Invoke(null, [s, p])!, 119),
            ["DescribirSalidaDelScript"] = new(static (s, p) => ConContexto(p, () => InformeEscritura.DescribirSalidaDelScript(s)), 2000, IsIzquierda: true),
            ["AcotarSalidaDelScript"] = new(static (s, p) => ConContexto(p, () => InformeEscritura.AcotarSalidaDelScript(s)), 2000, IsIzquierda: true),
            // Como en producción: el stderr de la búsqueda, tapado en bytes al leerlo (DepurarErrores), acotado y escapado.
            ["AcotarErrores"] = new(static (s, p) => ConContexto(p, () => HerramientasSsh.EscaparTextoServidor((string)Privado(typeof(HerramientasSsh), "AcotarErrores").Invoke(null, [HerramientasSsh.DepurarErrores(new ResultadoCanalExec(2, null, ReadOnlyMemory<byte>.Empty, Encoding.UTF8.GetBytes(s), false), p).Texto])!, isCorchete: true)), 1000),
            ["VistaPreviaLogLocal"] = new(static (s, p) => VistaPreviaLogLocal(s, p), 512, IsSinTapar: true),
            // Una línea de más de 64 KiB: la vista previa enseña su final (sus últimos 512 caracteres).
            ["VistaPreviaLogLocal(final)"] = new(static (s, p) => VistaPreviaLogLocal(new string('x', 70_000) + s, p), 512, IsIzquierda: true, IsSinTapar: true)
        };

        public static TheoryData<string, int, bool> CortesPorPosicion()
        {
            TheoryData<string, int, bool> casos = [];
            foreach (string sitio in Cortes.Keys)
                for (int dentro = 1; dentro < Ascii.Length; dentro++)
                    foreach (bool isRegistradoAlTapar in new[] { false, true })
                        casos.Add(sitio, dentro, isRegistradoAlTapar);
            return casos;
        }

        // El secreto de la otra sesión cruza el corte ('dentro' caracteres antes de él): no queda su principio (o, en el corte que
        // se queda con el final, su final), en el texto ni en el log. Con isRegistradoAlTapar, la otra lo registra mientras el
        // sitio tapa el texto con su sesión (el gancho de su búsqueda): ese tapado ya no lo ve, y solo el corte, que mide con las
        // abiertas, lo deja fuera.
        [Theory]
        [MemberData(nameof(CortesPorPosicion))]
        public void Corte_SecretoDeOtraSesionQueLoCruza_NoDejaUnTrozo(string sitio, int dentro, bool isRegistradoAlTapar)
        {
            // Arrange
            SitioCorte corte = Cortes[sitio];
            SecretosSesion p = new();
            SecretosSesion otra = new();
            _ = p.Registrar(Encoding.UTF8.GetBytes(PropioNeutro));
            int registrado = 0;
            if (isRegistradoAlTapar)
                p.ConsultaPrueba = consulta =>
                {
                    if (consulta == "buscar" && Interlocked.Exchange(ref registrado, 1) == 0)
                        _ = otra.Registrar(Encoding.UTF8.GetBytes(Ascii));
                };
            else
                _ = otra.Registrar(Encoding.UTF8.GetBytes(Ascii));

            string Servidor(string secreto) => corte.IsIzquierda
                ? new string('x', 3000) + secreto + new string('y', corte.Corte - dentro)
                : new string('x', corte.Corte - Ascii.Length + dentro) + secreto + " " + new string('y', 1200);
            try
            {
                // Act
                string texto = corte.Componer(Servidor(Ascii), p);
                p.ConsultaPrueba = null;
                string control = corte.Componer(Servidor(TrozosSecreto.Neutro(Ascii)), p);

                // Assert
                _ = (!isRegistradoAlTapar || registrado == 1).Should().BeTrue("el gancho registró el secreto durante el tapado");
                Comprobar($"{sitio}, {dentro} dentro", Ascii, texto, control, isEnteroAdmitido: corte.IsSinTapar);
            }
            finally
            {
                p.ConsultaPrueba = null;
                otra.Liberar();
                p.Liberar();
            }
        }

        // El secreto de otra sesión abierta partido por un control suelto (un ESC, que con la letra de detrás sería una secuencia de
        // dos bytes, o un BEL) o por una secuencia de escape entera (un color, un título): cada sitio que escapa, sanea o limpia el
        // texto del servidor lo tapa antes, viendo a través de los controles y de las secuencias como la limpieza, y no sale ni
        // entero ni en parte, en el texto ni en el log. Escapado sin taparlo salía con el control a la vista («\u001B[0m») entre
        // sus trozos.
        public static TheoryData<string, string> FamiliasPorPartidor()
        {
            TheoryData<string, string> casos = [];
            foreach (string sitio in Familias.Keys)
                foreach (string partidor in new[] { "\u001b[0m", "\u001b", "\u0007", "\u001b]0;titulo\u0007" })
                    casos.Add(sitio, partidor);
            return casos;
        }

        [Theory]
        [MemberData(nameof(FamiliasPorPartidor))]
        public void Familia_SecretoDeOtraSesionPartidoPorUnControlOUnaSecuencia_NoSaleNiEnParte(string sitio, string partidor)
        {
            // Arrange
            SecretosSesion p = new();
            SecretosSesion otra = new();
            _ = p.Registrar(Encoding.UTF8.GetBytes(PropioNeutro));
            _ = otra.Registrar(Encoding.UTF8.GetBytes(Ascii));
            string neutro = TrozosSecreto.Neutro(Ascii);
            try
            {
                // Act
                string texto = Familias[sitio]($"antes {Ascii[..9]}{partidor}{Ascii[9..]} después", p);
                string control = Familias[sitio]($"antes {neutro[..9]}{partidor}{neutro[9..]} después", p);

                // Assert
                Comprobar(sitio, Ascii, texto, control, isEnteroAdmitido: false);
            }
            finally
            {
                otra.Liberar();
                p.Liberar();
            }
        }

        // El log: una línea con el secreto de una sesión abierta partido por un control o una secuencia sale tapada antes de
        // escapar sus controles (ProveedorLogsTapado).
        [Theory]
        [InlineData("\u001b[0m")]
        [InlineData("\u001b")]
        [InlineData("\u0007")]
        public void Log_SecretoDeUnaSesionAbiertaPartidoPorUnControlOUnaSecuencia_NoSaleEnParte(string partidor)
        {
            // Arrange
            SecretosSesion otra = new();
            _ = otra.Registrar(Encoding.UTF8.GetBytes(Ascii));
            try
            {
                // Act
                string log = PorElLog($"fallo {Ascii[..9]}{partidor}{Ascii[9..]} fin");

                // Assert
                using (new AssertionScope())
                {
                    _ = log.Should().Contain(TapadoSecretos.Marca);
                    for (int i = 0; i + 4 <= Ascii.Length; i++)
                        _ = log.Should().NotContain(Ascii.Substring(i, 4), $"el trozo {i} del secreto");
                }
            }
            finally
            {
                otra.Liberar();
            }
        }

        // El secreto de otra sesión abierta partido por una secuencia de escape entera, o con una a medias justo delante (que al
        // quitarla se comería su principio): ni Limpiar ni Sanear dejan un trozo suyo.
        [Theory]
        [InlineData("Limpiar", "", "\u001b[0m")]
        [InlineData("Limpiar", "\u001b(", "")]
        [InlineData("Sanear", "", "\u001b[0m")]
        [InlineData("Sanear", "\u001b(", "")]
        public void Secuencia_SecretoDeOtraSesionAbierta_NoDejaUnTrozo(string sitio, string delante, string enMedio)
        {
            // Arrange
            SecretosSesion p = new();
            SecretosSesion otra = new();
            _ = p.Registrar(Encoding.UTF8.GetBytes(PropioNeutro));
            _ = otra.Registrar(Encoding.UTF8.GetBytes(Ascii));
            try
            {
                // Act
                string texto = Familias[sitio]("antes " + delante + Ascii[..9] + enMedio + Ascii[9..] + " después", p);

                // Assert
                using (new AssertionScope())
                {
                    _ = texto.Should().Contain(TapadoSecretos.Marca);
                    for (int i = 0; i + 4 <= Ascii.Length; i++)
                        _ = texto.Should().NotContain(Ascii.Substring(i, 4), $"el trozo {i} del secreto de la otra sesión");
                }
            }
            finally
            {
                otra.Liberar();
                p.Liberar();
            }
        }

        // Partido por un separador antes de tapar (el '=' de una línea del sondeo, el '|' de la línea de stat, el espacio tras el
        // código de find): el campo que se cita lleva solo un trozo del secreto, que nada reconocía. Con el secreto en la otra
        // sesión y en la propia.
        public static TheoryData<string, bool> Partidos()
        {
            TheoryData<string, bool> casos = [];
            foreach (string sitio in new[] { "InterpretarSondeo", "InterpretarMetadatos", "MensajeFindFallido" })
            {
                casos.Add(sitio, false);
                casos.Add(sitio, true);
            }

            return casos;
        }

        [Theory]
        [MemberData(nameof(Partidos))]
        public void Partido_PorUnSeparador_ElCampoCitadoNoLlevaUnTrozo(string sitio, bool isPropio)
        {
            // Arrange
            (string secreto, Func<string, SecretosSesion, string> componer) = sitio switch
            {
                "InterpretarSondeo" => ("Tk9wZXJ4Qq==", (Func<string, SecretosSesion, string>)(static (s, p) => ConContexto(p, () => ErrorDe(() => HerramientasSsh.InterpretarSondeo(s + "\nfin=MQ==\n"))))),
                "InterpretarMetadatos" => ("Ab7Q9xW|zecQ5", static (s, p) => ConContexto(p, () => Metadatos($"f|{s}|rw-r--r--|2026-01-01 00:00|u:g:\n"))),
                _ => ("Kq7Wz3Pm9 Lx5v", static (s, p) => (string)Privado(typeof(HerramientasSsh), "MensajeFindFallido").Invoke(null, [s + "\nfind: error", p])!)
            };
            SecretosSesion p = new();
            SecretosSesion otra = new();
            _ = (isPropio ? p : otra).Registrar(Encoding.UTF8.GetBytes(secreto));
            _ = (isPropio ? otra : p).Registrar(Encoding.UTF8.GetBytes(PropioNeutro));
            try
            {
                // Act
                string texto = componer(secreto, p);
                string control = componer(Neutro(secreto), p);

                // Assert
                Comprobar(sitio, secreto, texto, control, isEnteroAdmitido: false);
            }
            finally
            {
                otra.Liberar();
                p.Liberar();
            }
        }

        // Lo mismo con el secreto partido además por una secuencia de escape (el código de un error de find, que se cita por
        // trozos): el trozo se tapa con lo que se encuentra en el texto entero a través de la secuencia (TaparTrozo).
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Partido_PorUnSeparadorYUnaSecuencia_ElCampoCitadoNoLlevaUnTrozo(bool isPropio)
        {
            // Arrange
            const string Secreto = "Kq7Wz3Pm9 Lx5v";
            SecretosSesion p = new();
            SecretosSesion otra = new();
            _ = (isPropio ? p : otra).Registrar(Encoding.UTF8.GetBytes(Secreto));
            _ = (isPropio ? otra : p).Registrar(Encoding.UTF8.GetBytes(PropioNeutro));
            string Componer(string s) => (string)Privado(typeof(HerramientasSsh), "MensajeFindFallido").Invoke(null, [s[..4] + "\u001b[0m" + s[4..] + "\nfind: error", p])!;
            try
            {
                // Act
                string texto = Componer(Secreto);
                string control = Componer(Neutro(Secreto));

                // Assert
                Comprobar("MensajeFindFallido", Secreto, texto, control, isEnteroAdmitido: false);
            }
            finally
            {
                otra.Liberar();
                p.Liberar();
            }
        }

        // El corte con las abiertas es un punto fijo sobre todas ellas: llevar el corte delante del secreto de una puede dejarlo
        // dentro del de otra que estaba antes en la lista (en los dos órdenes de registro).
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void CorteConLasAbiertas_DosSesionesCuyosSecretosSeSolapan_NoDejaElPrincipioDeNinguno(bool isAlReves)
        {
            // Arrange
            SecretosSesion primera = new();
            SecretosSesion segunda = new();
            try
            {
                if (isAlReves)
                    _ = segunda.Registrar(Encoding.UTF8.GetBytes("OPQRSTUV"));
                _ = primera.Registrar(Encoding.UTF8.GetBytes("KLMNOPQR"));
                if (!isAlReves)
                    _ = segunda.Registrar(Encoding.UTF8.GetBytes("OPQRSTUV"));
                string texto = new string('a', 246) + "KLMNOPQRSTUV fin " + new string('z', 300);

                // Act: el corte de 256 cae dentro del de la segunda (250..258) y detrás del final del de la primera (246..254).
                string acotado = HerramientasSsh.AcotarTextoLibre(texto);

                // Assert
                _ = acotado.Should().NotContain("KLMN").And.NotContain("OPQR");
            }
            finally
            {
                primera.Liberar();
                segunda.Liberar();
            }
        }

        // El final de una transferencia que llega después de que ssh_disconnect cerrara su sesión (EstadoTransferencia.TextoTrasCierre)
        // cita su ruta remota, sellada al cerrar (Peticion.Sellar), y la escapa. Con el secreto de otra sesión aún abierta en un
        // directorio de esa ruta, ese secreto no sale, ni escapado (una comilla y un separador de línea, que el escape cambia) ni en
        // parte (uno que lleva dentro el de la sesión que se cierra: sellado solo con ella quedaba «[marca]-prod-2024»), ni en el
        // texto ni en su línea de log. Por el camino de producción: la petición se sella, la sesión se libera y el final llega
        // después (TryFinalizarConTexto).
        public static TheoryData<string, string, string, string> FinalesTrasCierre()
        {
            TheoryData<string, string, string, string> casos = [];
            foreach (string herramienta in new[] { "ssh_upload_file", "ssh_download_file", "ssh_write_file" })
                foreach (string estado in new[] { "Completado", "Cancelado", "TiempoAgotado", "Error" })
                {
                    foreach (string secreto in new[] { "Qx7v\"Wz\u2028n-k9", "DOM\\adm\u2028in9Z", Ascii })
                        casos.Add(herramienta, estado, secreto, PropioNeutro);
                    casos.Add(herramienta, estado, "hunter2-Qx-prod-2024", "hunter2-Qx");
                }

            return casos;
        }

        // La ruta del final tras el cierre con el secreto de la otra sesión partido por un control suelto o por una secuencia de
        // escape: se tapa viéndolo a través antes de escaparla (EstadoTransferencia, TaparSoloConLasAbiertas).
        [Theory]
        [InlineData("ssh_download_file", "\u001b[0m")]
        [InlineData("ssh_download_file", "\u001b")]
        [InlineData("ssh_upload_file", "\u001b[0m")]
        [InlineData("ssh_upload_file", "\u0007")]
        public void FinalTrasElCierre_RutaConElSecretoDeOtraSesionPartido_NoLoEscapaNiLoParte(string herramienta, string partidor)
        {
            // Arrange: la otra sesión registra su secreto después del sello (como un ssh_input suyo mientras esta cerraba): solo el
            // tapado del final puede taparlo.
            SecretosSesion otra = new();
            _ = NativeSsh.Comun.DestinoSsh.TryParse("ana@servidor", "x", out NativeSsh.Comun.DestinoSsh destino);
            string TrasCierre(string s)
            {
                string ruta = $"/srv/{s[..9]}{partidor}{s[9..]}/a.txt";
                bool isBajada = herramienta == "ssh_download_file";
                EstadoTransferencia transferencia = new(herramienta, isBajada ? ruta : "local.txt", isBajada ? "local.txt" : ruta, TimeProvider.System);
                Peticion peticion = new(destino, $"[{herramienta}] /srv/a.txt", TimeSpan.FromMinutes(1), 1 << 20, TimeProvider.System) { Transferencia = transferencia };
                SecretosSesion propia = new();
                _ = propia.Registrar(Encoding.UTF8.GetBytes(PropioNeutro));
                peticion.UsarSecretosSesion(propia, isTaparEnLaSalida: true);
                peticion.Sellar();
                if (!otra.HasRegistrado)
                    _ = otra.Registrar(Encoding.UTF8.GetBytes(Ascii));
                propia.Liberar();
                _ = peticion.TryFinalizarConTexto(EstadoPeticionEnum.Error, 1, "el servidor dijo algo", null).Should().BeTrue();
                return transferencia.Resultado!;
            }

            try
            {
                // Act
                string texto = TrasCierre(Ascii);
                string control = TrasCierre(TrozosSecreto.Neutro(Ascii));

                // Assert
                Comprobar(herramienta, Ascii, texto, control, isEnteroAdmitido: false);
            }
            finally
            {
                otra.Liberar();
            }
        }

        [Theory]
        [MemberData(nameof(FinalesTrasCierre))]
        public void FinalTrasElCierre_RutaConElSecretoDeOtraSesionAbierta_NoLoEscapaNiLoParte(string herramienta, string estado, string secreto, string propio)
        {
            // Arrange: la otra sesión sigue abierta; la propia sella la petición y libera sus secretos antes del final.
            SecretosSesion otra = new();
            _ = otra.Registrar(Encoding.UTF8.GetBytes(secreto));
            EstadoPeticionEnum final = Enum.Parse<EstadoPeticionEnum>(estado);
            _ = NativeSsh.Comun.DestinoSsh.TryParse("ana@servidor", "x", out NativeSsh.Comun.DestinoSsh destino);
            string TrasCierre(string s)
            {
                string ruta = $"/srv/{s}/a.txt";
                bool isBajada = herramienta == "ssh_download_file";
                EstadoTransferencia transferencia = new(herramienta, isBajada ? ruta : "local.txt", isBajada ? "local.txt" : ruta, TimeProvider.System);
                Peticion peticion = new(destino, $"[{herramienta}] {ruta}", TimeSpan.FromMinutes(1), 1 << 20, TimeProvider.System) { Transferencia = transferencia };
                SecretosSesion propia = new();
                _ = propia.Registrar(Encoding.UTF8.GetBytes(propio));
                peticion.UsarSecretosSesion(propia, isTaparEnLaSalida: true);
                peticion.Sellar();
                propia.Liberar();
                _ = peticion.TryFinalizarConTexto(final, 1, "el servidor dijo algo", null).Should().BeTrue();
                return transferencia.Resultado!;
            }

            try
            {
                // Act
                string texto = TrasCierre(secreto);
                string control = TrasCierre(TrozosSecreto.Neutro(secreto));

                // Assert
                Comprobar($"{herramienta} {estado}", secreto, texto, control, isEnteroAdmitido: false);
            }
            finally
            {
                otra.Liberar();
            }
        }

        // El sello busca en las abiertas sin que ninguna se libere a mitad: con la liberación de otra sesión esperando a que termine
        // (el gancho de la búsqueda de la sesión que se cierra la deja esperando dentro), el sello termina bajo el candado de su
        // petición, tapa el secreto de la otra (aún abierta) y deja pasar la liberación después. Ningún ciclo entre el candado de la
        // petición, el de las búsquedas y el del almacén.
        [Fact]
        public async Task Sellar_ConLaLiberacionDeOtraEsperando_TerminaYTapaSuSecreto()
        {
            // Arrange
            const string DeLaOtra = "OtraSello-Kq7Wz3";
            SecretosSesion propia = new();
            SecretosSesion otra = new();
            _ = propia.Registrar(Encoding.UTF8.GetBytes(PropioNeutro));
            _ = otra.Registrar(Encoding.UTF8.GetBytes(DeLaOtra));
            _ = NativeSsh.Comun.DestinoSsh.TryParse("ana@servidor", "x", out NativeSsh.Comun.DestinoSsh destino);
            Peticion peticion = new(destino, $"[ssh_write_file] /srv/{DeLaOtra}/a.txt", TimeSpan.FromMinutes(1), 1 << 20, TimeProvider.System);
            // Sin la salida en la sesión: su sello busca antes, fuera de las abiertas, y el gancho saltaría allí.
            peticion.UsarSecretosSesion(propia, isTaparEnLaSalida: false);
            using ManualResetEventSlim enBusqueda = new();
            int vez = 0;
            bool isLiberacionEsperando = false;
            propia.ConsultaPrueba = consulta =>
            {
                if (consulta != "buscar" || Interlocked.Exchange(ref vez, 1) != 0)
                    return;
                enBusqueda.Set();
                isLiberacionEsperando = SpinWait.SpinUntil(() => SecretosVivos.HayLiberacionEsperandoPrueba, TimeSpan.FromSeconds(30));
            };
            try
            {
                // Act
                Task sellar = Task.Run(peticion.Sellar);
                _ = enBusqueda.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue("el sello llegó a su búsqueda");
                Task liberar = Task.Run(otra.Liberar);
                await sellar.WaitAsync(TimeSpan.FromSeconds(30));
                await liberar.WaitAsync(TimeSpan.FromSeconds(30));

                // Assert
                using AssertionScope condiciones = new();
                _ = isLiberacionEsperando.Should().BeTrue("la liberación esperó al sello en curso");
                _ = peticion.DescripcionParaCitar().Texto.Should().Be($"[ssh_write_file] /srv/{TapadoSecretos.Marca}/a.txt");
                _ = otra.IsLiberado.Should().BeTrue();
            }
            finally
            {
                propia.ConsultaPrueba = null;
                otra.Liberar();
                propia.Liberar();
            }
        }

        // Cada campo que el sello sustituye (Peticion.Sellar, SellarTexto) se tapa con los secretos de las demás sesiones abiertas,
        // no solo con los de la suya: el comando, la descripción, el aviso del final, el aviso reservado (publicado después del
        // sello), las rutas de la transferencia y el informe de guardarSalida (su vista previa). Cada caso pone el secreto de la
        // otra sesión, que sigue abierta, en un solo campo, sella y lee ese campo tal como lo citan después ssh_status y
        // ssh_output. La otra sesión registra su secreto después de que el campo se escriba y antes del sello (como un ssh_input
        // de otra sesión mientras esta terminaba): así solo el sello puede taparlo, no el tapado de cuando se escribió. Antes cada
        // campo se sellaba solo con la sesión propia y, tras liberarla, ya no había con qué taparlo.
        [Theory]
        [InlineData("comando")]
        [InlineData("descripcion")]
        [InlineData("aviso")]
        [InlineData("aviso_reservado")]
        [InlineData("transferencia")]
        [InlineData("informe")]
        public void Sellar_CadaCampoConElSecretoDeOtraSesionAbierta_LoTapa(string campo) => SellarCampo(campo, string.Empty);

        // Lo mismo con el secreto de la otra sesión partido en el campo por un control suelto o por una secuencia de escape: el
        // sello lo tapa viéndolo a través (lo sellado se cita después, también escapado).
        [Theory]
        [InlineData("comando", "\u001b[0m")]
        [InlineData("descripcion", "\u001b")]
        [InlineData("aviso", "\u001b[0m")]
        [InlineData("aviso_reservado", "\u0007")]
        [InlineData("transferencia", "\u001b")]
        [InlineData("informe", "\u001b[0m")]
        public void Sellar_CadaCampoConElSecretoDeOtraSesionPartido_LoTapa(string campo, string partidor) => SellarCampo(campo, partidor);

        private static void SellarCampo(string campo, string partidor)
        {
            // Arrange
            const string DeLaOtra = "OtraCampo-Rv8Kq2Wz";
            string ruta = $"/srv/{DeLaOtra[..5]}{partidor}{DeLaOtra[5..]}/a.txt";
            SecretosSesion propia = new();
            SecretosSesion otra = new();
            _ = propia.Registrar(Encoding.UTF8.GetBytes(PropioNeutro));
            _ = NativeSsh.Comun.DestinoSsh.TryParse("ana@servidor", "x", out NativeSsh.Comun.DestinoSsh destino);
            EstadoTransferencia? transferencia = campo == "transferencia" ? new("ssh_download_file", ruta, "local.txt", TimeProvider.System) : null;
            Peticion peticion = new(destino, campo == "comando" ? $"cat {ruta}" : "true", TimeSpan.FromMinutes(1), 1 << 20, TimeProvider.System, marcaGuardado: campo == "informe" ? Guid.NewGuid() : null)
            {
                Descripcion = campo == "descripcion" ? $"[ssh_write_file] {ruta}" : null,
                Transferencia = transferencia
            };
            peticion.UsarSecretosSesion(propia, isTaparEnLaSalida: false);
            if (campo == "aviso")
                _ = peticion.TryFinalizar(EstadoPeticionEnum.Error, 1, $"falló en {ruta}").Should().BeTrue();
            if (campo == "aviso_reservado")
                _ = peticion.TryReservarFinal(EstadoPeticionEnum.Cancelado, -1, $"cortado en {ruta}").Should().BeTrue();
            if (campo == "informe")
                peticion.FiltroGuardado!.FijarVistaPrevia($"primera línea {ruta}", null);

            _ = otra.Registrar(Encoding.UTF8.GetBytes(DeLaOtra));
            try
            {
                // Act
                peticion.Sellar();
                if (campo == "aviso_reservado")
                    _ = peticion.PublicarFinalReservado().Should().BeTrue();
                string citado = campo switch
                {
                    "comando" => peticion.Comando,
                    "descripcion" => peticion.DescripcionParaCitar().Texto,
                    "aviso" or "aviso_reservado" => peticion.Aviso!,
                    "transferencia" => $"{transferencia!.Origen} {transferencia.Destino}",
                    _ => peticion.InformeParaCitar()!.VistaPrevia!
                };

                // Assert
                using AssertionScope condiciones = new();
                _ = citado.Should().Contain(TapadoSecretos.Marca, "precondición: el campo llevaba el secreto de la otra sesión y se selló");
                _ = CorteSinTrozoFuzzTests.Trozo(citado, [DeLaOtra]).Should().BeNull($"«{citado}»");
            }
            finally
            {
                otra.Liberar();
                propia.Liberar();
            }
        }


        // La salida de un comando (sus páginas) y lo que una respuesta cita tal cual de una petición (Peticion.Citar: su comando, la
        // vista previa de guardarSalida, las rutas de una transferencia en ssh_status) no se transforman: se tapan solo con los
        // secretos de su sesión y no pasan por las demás abiertas (ni por su búsqueda). Un secreto de otra sesión sale en ellas tal
        // cual, como en todo lo que el servidor devuelve a esta sesión. Solo cuenta lo que busca este hilo (otras pruebas buscan a la
        // vez sin ámbito).
        [Fact]
        public void SalidaDeUnComandoYLoCitadoDeUnaPeticion_NoPasanPorLasAbiertas()
        {
            // Arrange
            const string DeLaOtra = "OtraSalida-Kq7Wz3";
            SecretosSesion p = new();
            SecretosSesion otra = new();
            _ = p.Registrar(Encoding.UTF8.GetBytes(PropioNeutro));
            _ = otra.Registrar(Encoding.UTF8.GetBytes(DeLaOtra));
            int hilo = Environment.CurrentManagedThreadId;
            int consultas = 0;
            otra.ConsultaPrueba = consulta =>
            {
                if (Environment.CurrentManagedThreadId == hilo)
                    _ = Interlocked.Increment(ref consultas);
            };
            BufferSalida buffer = new(1024 * 1024, TimeProvider.System);
            buffer.UsarSecretosSesion(p);
            buffer.Escribir(Encoding.UTF8.GetBytes($"salida {DeLaOtra} fin\n"));
            buffer.Cerrar();
            try
            {
                // Act
                string pagina = PaginadorSalida.Leer(buffer, 0, 4096, isFinalizada: true).Texto;
                string citado = Peticion.Citar($"vista previa {DeLaOtra}", p)!;

                // Assert
                using AssertionScope condiciones = new();
                _ = pagina.Should().Contain(DeLaOtra);
                _ = citado.Should().Contain(DeLaOtra);
                _ = consultas.Should().Be(0, "ni la página ni lo citado buscan en las otras sesiones abiertas");
            }
            finally
            {
                otra.ConsultaPrueba = null;
                otra.Liberar();
                p.Liberar();
            }
        }

        // El corte en bytes de un stderr al que pudo faltarle el final (DepurarErrores) es un punto fijo sobre la sesión y todas las
        // abiertas: el principio dudoso del secreto de una, al final, cae dentro del de otra que llegó entero, y el corte sale de los
        // dos.
        [Fact]
        public void DepurarErrores_FinalDudosoDentroDelSecretoDeOtraSesion_NoDejaElPrincipioDeNinguno()
        {
            // Arrange
            SecretosSesion p = new();
            SecretosSesion primera = new();
            SecretosSesion segunda = new();
            _ = p.Registrar(Encoding.UTF8.GetBytes(PropioNeutro));
            _ = primera.Registrar(Encoding.UTF8.GetBytes("KLMNOPQR"));
            _ = segunda.Registrar(Encoding.UTF8.GetBytes("OPQRSTUV"));
            ResultadoCanalExec resultado = new(1, null, ReadOnlyMemory<byte>.Empty, Encoding.UTF8.GetBytes("hola KLMNOPQRSTU"), false) { IsErroresIncompletos = true };
            try
            {
                // Act
                string citado = HerramientasSsh.DepurarErrores(resultado, p).Citado;

                // Assert
                _ = citado.Should().StartWith("hola").And.NotContain("KLMN").And.NotContain("OPQR");
            }
            finally
            {
                segunda.Liberar();
                primera.Liberar();
                p.Liberar();
            }
        }

        // Un secreto de otra sesión que empieza dentro de la marca de uno de la propia ya tapado y cruza el corte de 256: llevar el
        // corte delante de él lo deja dentro de la marca, y el corte vuelve a salir de ella (la marca no se parte).
        [Fact]
        public void CitarTextoCortoServidor_SecretoDeOtraSesionQueEmpiezaEnLaMarca_NoPartaLaMarca()
        {
            // Arrange: el propio, tapado, ocupa 228..256; el de la otra empieza en las 6 últimas letras de la marca.
            const string Propio = "Pr0pio-Xq9Lm";
            const string DeLaOtra = "culto]ZZZQ_Lmn8";
            SecretosSesion p = new();
            SecretosSesion otra = new();
            _ = p.Registrar(Encoding.UTF8.GetBytes(Propio));
            _ = otra.Registrar(Encoding.UTF8.GetBytes(DeLaOtra));
            try
            {
                // Act
                string citado = HerramientasSsh.CitarTextoCortoServidor(new string('m', 228) + Propio + "ZZZQ_Lmn8" + new string('y', 100), p);

                // Assert
                using AssertionScope condiciones = new();
                _ = citado.Replace(TapadoSecretos.Marca, string.Empty, StringComparison.Ordinal).Should().NotContain("[native_ssh", "ninguna marca sale partida");
                _ = citado.Should().NotContain("ZZZQ");
            }
            finally
            {
                otra.Liberar();
                p.Liberar();
            }
        }

        // El tapado con las abiertas busca sin que ninguna se libere a mitad: con la liberación de la otra sesión esperando a que
        // termine (su gancho la deja esperando dentro de la búsqueda), el tapado termina, tapa el secreto de la otra (aún abierta)
        // y deja pasar la liberación después. Y otro tapado anidado en esa búsqueda (como el corte de un texto libre dentro del
        // tapado del log) no se queda esperando a la liberación que espera por él.
        [Fact]
        public async Task TaparCon_ConLaLiberacionDeOtraEsperando_TerminaYTapaSuSecreto()
        {
            // Arrange
            const string DeLaOtra = "OtraLibera-Kq7Wz3";
            SecretosSesion p = new();
            SecretosSesion otra = new();
            _ = p.Registrar(Encoding.UTF8.GetBytes(PropioNeutro));
            _ = otra.Registrar(Encoding.UTF8.GetBytes(DeLaOtra));
            using ManualResetEventSlim enBusqueda = new();
            int vez = 0;
            string? anidado = null;
            bool isLiberacionEsperando = false;
            p.ConsultaPrueba = consulta =>
            {
                if (consulta != "buscar" || Interlocked.Exchange(ref vez, 1) != 0)
                    return;
                enBusqueda.Set();
                isLiberacionEsperando = SpinWait.SpinUntil(() => SecretosVivos.HayLiberacionEsperandoPrueba, TimeSpan.FromSeconds(30));
                anidado = FiltroTapado.TaparCon($"anidado {DeLaOtra}", p);
            };
            try
            {
                // Act
                Task<string> tapar = Task.Run(() => FiltroTapado.TaparCon($"antes {DeLaOtra} después", p));
                _ = enBusqueda.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue("el tapado llegó a su búsqueda");
                Task liberar = Task.Run(otra.Liberar);
                string tapado = await tapar.WaitAsync(TimeSpan.FromSeconds(30));
                await liberar.WaitAsync(TimeSpan.FromSeconds(30));

                // Assert
                using AssertionScope condiciones = new();
                _ = isLiberacionEsperando.Should().BeTrue("la liberación esperó a la búsqueda en curso");
                _ = tapado.Should().Be($"antes {TapadoSecretos.Marca} después");
                _ = anidado.Should().Be($"anidado {TapadoSecretos.Marca}");
                _ = otra.IsLiberado.Should().BeTrue();
            }
            finally
            {
                p.ConsultaPrueba = null;
                otra.Liberar();
                p.Liberar();
            }
        }

        // Ningún trozo de 4 caracteres de 'secreto', en ninguna de las formas en que lo deja una transformación, sale en 'texto'
        // ni en su línea de log más veces que en el control (el mismo sitio con un texto sin el secreto). Con isEnteroAdmitido,
        // el secreto entero, tal cual, sí puede salir en el texto (un sitio que no tapa los de otra sesión), pero no un trozo.
        private static void Comprobar(string que, string secreto, string texto, string control, bool isEnteroAdmitido)
        {
            string log = PorElLog(texto);
            string logControl = PorElLog(control);
            string enElTexto = isEnteroAdmitido ? texto.Replace(secreto, string.Empty, StringComparison.Ordinal) : texto;
            using AssertionScope condiciones = new();
            foreach (string forma in Formas(secreto))
            {
                TrozosSecreto.NingunoDeMasQueEnElControl(enElTexto, control, forma, $"{que}: el texto");
                TrozosSecreto.NingunoDeMasQueEnElControl(log, logControl, forma, $"{que}: el log");
            }
        }

        // El secreto tal cual y como lo dejan el escape del texto del servidor, el de JSON, el saneado y la limpieza.
        private static HashSet<string> Formas(string secreto)
        {
            string json = JsonSerializer.Serialize(secreto, ComoLasRespuestas);
            return
            [
                secreto,
                EscapeControles.Escapar(secreto),
                json[1..^1],
                Sin(secreto, CaracteresQuitados.IsQuitadoAlSanear),
                Sin(secreto, CaracteresQuitados.IsQuitadoAlLimpiar)
            ];
        }

        private static string Sin(string texto, Func<Rune, bool> isQuitado)
        {
            StringBuilder sin = new(texto.Length);
            foreach (Rune runa in texto.EnumerateRunes())
                if (!isQuitado(runa))
                    _ = sin.Append(runa.ToString());
            return sin.ToString();
        }

        // Un texto sin el secreto con sus mismos separadores, para el control de los sitios que parten.
        private static string Neutro(string secreto)
        {
            StringBuilder neutro = new(secreto.Length);
            foreach (char c in secreto)
                _ = neutro.Append(c is '=' or '|' or ' ' ? c : '~');
            return neutro.ToString();
        }

        // Lo que deja en el log el error de una herramienta con ese texto, como lo registra el SDK de MCP (con la excepción entera),
        // por el proveedor que tapa con los secretos de las sesiones abiertas.
        private static string PorElLog(string texto)
        {
            Captura captura = new();
            using ProveedorLogsTapado proveedor = new(captura);
            proveedor.CreateLogger("ModelContextProtocol.Server.McpServer").Log(LogLevel.Error, default, "\"ssh_x\" threw an unhandled exception.", new NativeSshException(texto), static (estado, _) => estado);
            return string.Join("\n", captura.Lineas);
        }

        private static string ConContexto(SecretosSesion p, Func<string> componer)
        {
            ContextoTapado? antes = ContextoTapado.Actual;
            ContextoTapado.Actual = new ContextoTapado();
            try
            {
                ContextoTapado.Anotar(p);
                return componer();
            }
            finally
            {
                ContextoTapado.Actual = antes;
            }
        }

        private static string ErrorDe(Action accion)
        {
            try
            {
                accion();
            }
            catch (NativeSshException ex)
            {
                return ex.Message;
            }

            return "sin error";
        }

        private static MethodInfo Privado(Type tipo, string nombre) =>
            tipo.GetMethod(nombre, BindingFlags.NonPublic | BindingFlags.Static) ?? throw new InvalidOperationException($"{tipo.Name}.{nombre} no existe");

        private static string EscaparNombre(string nombre)
        {
            StringBuilder listado = new();
            _ = Privado(typeof(HerramientasSsh), "EscaparNombre").Invoke(null, [listado, nombre]);
            return listado.ToString();
        }

        // ssh_stat de un enlace con 'destino', como lo lee el modelo: el resultado en JSON, que escapa los controles.
        private static string DestinoEnlaceEnJson(string destino)
        {
            string marca = (string)Privado(typeof(HerramientasSsh), "MarcaDestino").Invoke(null, ["marca"])!;
            object resultado = Privado(typeof(HerramientasSsh), "InterpretarMetadatos").Invoke(null, ["/srv/a", $"enlace simbólico|10|rwxrwxrwx|2026-01-01 00:00|u:g:\n{marca}{destino}\n", "marca"])!;
            return JsonSerializer.Serialize(resultado, resultado.GetType(), ContextoJsonNativeSsh.OpcionesHerramientas);
        }

        // Lo que una petición sin sellar cita para un JSON (Peticion.CitarEnJson): las rutas de su transferencia en ssh_status, el
        // aviso en curso y el motivo sin vista previa de guardarSalida. El JSON escapa los controles, y la frontera ya no reconocía
        // un secreto de la sesión partido por uno o por una secuencia: se tapa antes, viéndolo a través.
        [Theory]
        [InlineData("origen", "\u001b[31m")]
        [InlineData("destino", "\u001b")]
        [InlineData("aviso_en_curso", "\u001b[0m")]
        [InlineData("aviso_en_curso", "\u0007")]
        [InlineData("motivo", "\u001b]0;titulo\u0007")]
        public void CitadoParaUnJson_SecretoDeLaSesionPartido_NoSaleEnParte(string campo, string partidor)
        {
            // Arrange
            SecretosSesion propia = new();
            _ = propia.Registrar(Encoding.UTF8.GetBytes(Ascii));
            _ = NativeSsh.Comun.DestinoSsh.TryParse("ana@servidor", "x", out NativeSsh.Comun.DestinoSsh destino);
            string Citado(string s)
            {
                string ruta = $"/srv/{s[..9]}{partidor}{s[9..]}/a.txt";
                EstadoTransferencia transferencia = new("ssh_upload_file", "local.txt", ruta, TimeProvider.System);
                Peticion peticion = new(destino, "[ssh_upload_file] /srv/a.txt", TimeSpan.FromMinutes(1), 1 << 20, TimeProvider.System, marcaGuardado: campo == "motivo" ? Guid.NewGuid() : null)
                {
                    Transferencia = campo is "origen" or "destino" ? transferencia : null
                };
                peticion.UsarSecretosSesion(propia, isTaparEnLaSalida: true);
                if (campo == "aviso_en_curso")
                {
                    peticion.FijarAvisoEnCurso(() => $"subiendo a {ruta}");
                    return JsonSerializer.Serialize(peticion.AvisoSegun(EstadoPeticionEnum.Ejecutando));
                }

                if (campo == "motivo")
                {
                    peticion.FiltroGuardado!.FijarVistaPrevia(null, $"no se pudo leer {ruta}");
                    return JsonSerializer.Serialize(peticion.InformeParaCitar()!.MotivoSinVistaPrevia);
                }

                object resumen = Privado(typeof(HerramientasSsh), "ResumirTransferencia").Invoke(null, [peticion, transferencia])!;
                return JsonSerializer.Serialize(resumen, resumen.GetType(), ContextoJsonNativeSsh.OpcionesHerramientas);
            }

            try
            {
                // Act
                string texto = Citado(Ascii);
                string control = Citado(TrozosSecreto.Neutro(Ascii));

                // Assert
                Comprobar(campo, Ascii, texto, control, isEnteroAdmitido: false);
            }
            finally
            {
                propia.Liberar();
            }
        }

        private static string Metadatos(string salida)
        {
            object resultado = Privado(typeof(HerramientasSsh), "InterpretarMetadatos").Invoke(null, ["/srv/a", salida, "marca"])!;
            return resultado.GetType().GetProperty("Error")!.GetValue(resultado) as string ?? "sin error";
        }

        // La vista previa del archivo local de guardarLocal con 'linea' (tapada en bytes con los secretos de 'p').
        private static string VistaPreviaLogLocal(string linea, SecretosSesion p)
        {
            string directorio = Directory.CreateTempSubdirectory("ns_abiertas_").FullName;
            string ruta = Path.Combine(directorio, "log");
            byte[] bytes = Encoding.UTF8.GetBytes(linea + "\n");
            File.WriteAllBytes(ruta, bytes);
            try
            {
                return (string)Privado(typeof(HerramientasSsh), "VistaPreviaLogLocal").Invoke(null, [ruta, (long)bytes.Length, p])!;
            }
            finally
            {
                File.Delete(ruta);
                Directory.Delete(directorio);
            }
        }

        private sealed class Captura : ILoggerProvider
        {
            public List<string> Lineas { get; } = [];

            public ILogger CreateLogger(string categoryName) => new Registro(Lineas);

            public void Dispose()
            {
            }

            private sealed class Registro(List<string> lineas) : ILogger
            {
                public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

                public bool IsEnabled(LogLevel logLevel) => true;

                public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                {
                    lock (lineas)
                        lineas.Add(formatter(state, exception) + (exception is null ? string.Empty : "\n" + exception));
                }
            }
        }
    }
}
