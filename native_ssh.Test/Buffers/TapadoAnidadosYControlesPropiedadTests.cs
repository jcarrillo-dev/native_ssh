using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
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
using NativeSsh.Test.Configuracion;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Buffers
{
    // M-A y tope de CorteDelTexto: todo camino que transforma texto del servidor (bytes a texto, limpieza ANSI, saneado,
    // limpieza sin bash, cortes y JSON estructurado de ssh_stat) ve en una sola pasada los secretos anidados y los partidos
    // por controles, secuencias de escape, separadores o caracteres quitados al sanear, tanto de la propia sesión como de las
    // demás sesiones abiertas; DepurarErrores tapa en bytes sin crear strings UTF-16 del secreto partido; CorteDelTexto avanza
    // de forma monótona hacia el lado seguro y termina en pasos acotados.
    [Collection(ColeccionSecretosVivos.Nombre)]
    public sealed class TapadoAnidadosYControlesPropiedadTests
    {
        private const string Relleno = ".~#=%+,/";

        private static readonly string[] PartidoresControl = ["\t", "\u0001", "\u0007", "\u007f", "\u0085", "\u001b"];
        private static readonly string[] PartidoresSecuencia = ["\u001b[0m", "\u001b[1;31m", "\u001b]0;t\u0007", "\u001b(B"];
        private static readonly string[] PartidoresLimpiar = [.. PartidoresControl, .. PartidoresSecuencia, "\u2028", "\u2029"];
        private static readonly string[] PartidoresSanear = [.. PartidoresLimpiar, "\u200b", "«", "»"];

        public static TheoryData<string, string, string, bool> CasosAnidadosYPartidos()
        {
            TheoryData<string, string, string, bool> datos = [];
            (string Corto, string Largo, int Corte)[] pares =
            [
                ("Clave", "ClaveAdmin99", 5),
                ("hunter2-Qx", "hunter2-Qx-prod-2024", 10),
                ("XYZW", "LONGPREFIX_XYZW_tail", 11),
                ("ClaveAdmin", "AdminRoot99", 5),
                ("Secre", "SecreTo\"Con\u2028Salto", 5)
            ];
            string[] partidores = ["\u001b[0m", "\t", "\u0001", "\u001b", "\u001b]0;t\u0007", "\u2028"];
            foreach ((string corto, string largo, int corte) in pares)
                foreach (string partidor in partidores)
                {
                    string partido = largo[..corte] + partidor + largo[corte..];
                    datos.Add(corto, largo, partido, false);
                    datos.Add(corto, largo, partido, true);
                }

            return datos;
        }

        // DepurarErrores -> Citado: dos secretos anidados (en la misma sesión o en dos sesiones abiertas) con el largo partido
        // por un control, una secuencia CSI/OSC, un ESC suelto o un separador. El tapado ocurre ya en bytes (ErroresCanal.Texto
        // no conserva ni el secreto partido ni el resto) y Citado no deja salir ningún trozo.
        [Theory]
        [MemberData(nameof(CasosAnidadosYPartidos))]
        public void DepurarErrores_SecretoAnidadoOPartidoPorControles_TapaEnBytesYSinTrozoEnCitado(string corto, string largo, string partido, bool isDosSesiones)
        {
            // Arrange
            SecretosSesion propia = new();
            SecretosSesion? otra = isDosSesiones ? new SecretosSesion() : null;
            _ = propia.Registrar(Encoding.UTF8.GetBytes(corto));
            _ = (otra ?? propia).Registrar(Encoding.UTF8.GetBytes(largo));
            try
            {
                string entrada = $"error: {partido} fin";
                string control = $"error: {TrozosSecreto.Neutro(largo)} fin";
                ResultadoCanalExec resultado = new(1, null, ReadOnlyMemory<byte>.Empty, Encoding.UTF8.GetBytes(entrada), false);
                ResultadoCanalExec resultadoControl = new(1, null, ReadOnlyMemory<byte>.Empty, Encoding.UTF8.GetBytes(control), false);

                // Act
                HerramientasSsh.ErroresCanal depurado = HerramientasSsh.DepurarErrores(resultado, propia);
                string citado = ConContexto(propia, () => depurado.Citado);
                string citadoControl = ConContexto(propia, () => HerramientasSsh.DepurarErrores(resultadoControl, propia).Citado);

                // Assert
                using AssertionScope condiciones = new();
                ComprobarSinTrozo("DepurarErrores.Texto (en bytes)", largo, depurado.Texto, control);
                ComprobarSinTrozo("DepurarErrores.Citado", largo, citado, citadoControl);
                _ = depurado.Texto.Should().Contain(TapadoSecretos.Marca, "debe taparse ya en bytes antes de pasar a UTF-16");
                _ = CorteSinTrozoFuzzTests.IsMarcaPartida(citado).Should().BeFalse();
            }
            finally
            {
                otra?.Liberar();
                propia.Liberar();
            }
        }

        // DepurarErrores con IsErroresIncompletos=true: un stderr truncado a mitad de un secreto partido por CSI/control no deja
        // salir su prefijo (ni siquiera cuando empieza por un secreto corto entero).
        [Theory]
        [InlineData("Clave", "ClaveAdmin99", "error: Clave\u001b[0mAdmi")]
        [InlineData("Clave", "ClaveAdmin99", "error: Clave\tAdmi")]
        [InlineData("XYZW", "LONGPREFIX_XYZW_tail", "error: LONGPREFIX_\u001b[0mXYZW_ta")]
        [InlineData("PropioNeutro1", "SecretoLargo99", "error: Secre\u001b[1;31mtoLar")]
        [InlineData("PropioNeutro1", "SecretoLargo99", "error: Secre\u0001toLar")]
        [InlineData("PropioNeutro1", "Clave«Muy»Otra99", "error: Clave«\tMuy»Ot")]
        public void DepurarErrores_IncompletoConPrefijoPartidoPorControlOSecuencia_NoDejaTrozo(string corto, string largo, string stderrIncompleto)
        {
            // Arrange
            SecretosSesion propia = new();
            SecretosSesion otra = new();
            _ = propia.Registrar(Encoding.UTF8.GetBytes(corto));
            _ = otra.Registrar(Encoding.UTF8.GetBytes(largo));
            try
            {
                ResultadoCanalExec resultado = new(1, null, ReadOnlyMemory<byte>.Empty, Encoding.UTF8.GetBytes(stderrIncompleto), false) { IsErroresIncompletos = true };
                ResultadoCanalExec control = new(1, null, ReadOnlyMemory<byte>.Empty, Encoding.UTF8.GetBytes("error: ~~~~~"), false) { IsErroresIncompletos = true };

                // Act
                HerramientasSsh.ErroresCanal depurado = HerramientasSsh.DepurarErrores(resultado, propia);
                string citado = ConContexto(propia, () => depurado.Citado);
                string citadoControl = ConContexto(propia, () => HerramientasSsh.DepurarErrores(control, propia).Citado);

                // Assert
                using AssertionScope condiciones = new();
                ComprobarSinTrozo("DepurarErrores(incompleto).Texto", largo, depurado.Texto, "error: ~~~~~");
                ComprobarSinTrozo("DepurarErrores(incompleto).Citado", largo, citado, citadoControl);
                _ = CorteSinTrozoFuzzTests.IsMarcaPartida(citado).Should().BeFalse();
            }
            finally
            {
                otra.Liberar();
                propia.Liberar();
            }
        }

        // DepurarErrores -> Sanear (DescribirFalloCuerpoLogs / AvisoErroresLogs / CitaSaneada) con secretos anidados partidos por
        // caracteres que quita Sanear (invisibles, guillemets, controles, CSI).
        [Theory]
        [InlineData("Clave", "ClaveAdmin99", "Clave\u200bAdmin99")]
        [InlineData("Clave", "ClaveAdmin99", "Clave«Admin99")]
        [InlineData("Clave", "ClaveAdmin99", "Clave\u001b[0mAdmin99")]
        [InlineData("Clave", "ClaveAdmin99", "Clave\tAdmin99")]
        public void DepurarErroresYSanear_SecretoAnidadoPartidoPorQuitadosDeSanear_NoDejaTrozo(string corto, string largo, string partido)
        {
            // Arrange
            SecretosSesion propia = new();
            SecretosSesion otra = new();
            _ = propia.Registrar(Encoding.UTF8.GetBytes(corto));
            _ = otra.Registrar(Encoding.UTF8.GetBytes(largo));
            try
            {
                ResultadoCanalExec resultado = new(1, null, ReadOnlyMemory<byte>.Empty, Encoding.UTF8.GetBytes($"aviso: {partido} fin"), false);

                // Act
                HerramientasSsh.ErroresCanal depurado = HerramientasSsh.DepurarErrores(resultado, propia);
                string saneado = ConContexto(propia, () => HerramientasSsh.Sanear(depurado.Texto));

                // Assert
                using AssertionScope condiciones = new();
                ComprobarSinTrozo("DepurarErrores->Sanear", largo, saneado, "aviso: ~~~~~~~~~~~~ fin");
                _ = saneado.Should().Contain(TapadoSecretos.Marca);
            }
            finally
            {
                otra.Liberar();
                propia.Liberar();
            }
        }

        // ATextoSinTrozo -> RespuestaSinBash.Limpiar (CANALESEXEC.cs:403 y CANALSHELL.cs:384) y DescribirShellSinPrograma
        // (CANALESEXEC.cs:495): secretos anidados y partidos por controles/CSI/separadores, completos o truncados.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void RespuestaSinBashYDescribirShellSinPrograma_SecretoPartidoOIncompleto_NoDejaTrozo(bool isIncompleto)
        {
            // Arrange
            SecretosSesion propia = new();
            SecretosSesion otra = new();
            _ = propia.Registrar(Encoding.UTF8.GetBytes("Clave"));
            _ = otra.Registrar(Encoding.UTF8.GetBytes("ClaveAdmin99"));
            try
            {
                string crudo = isIncompleto ? "sh: bash: Clave\u001b[0mAdmi" : "sh: bash: Clave\u001b[0mAdmin99 y Clave\u2028Admin99";
                byte[] bytes = Encoding.UTF8.GetBytes(crudo);

                // Act
                string enBytes = TapadoSecretos.ATextoSinTrozo(bytes, bytes.Length, isFinalIncompleto: isIncompleto, propia);
                string limpia = RespuestaSinBash.Limpiar(enBytes, propia);
                string escapada = EscapeControles.Escapar(enBytes);

                // Assert
                using AssertionScope condiciones = new();
                ComprobarSinTrozo("RespuestaSinBash.Limpiar", "ClaveAdmin99", limpia, "sh: bash: ~~~~~~~~~~~~");
                ComprobarSinTrozo("DescribirShellSinPrograma", "ClaveAdmin99", escapada, "sh: bash: ~~~~~~~~~~~~");
            }
            finally
            {
                otra.Liberar();
                propia.Liberar();
            }
        }

        // ConversorTexto.ATextoTapado y HerramientasSsh.ReconstruirSalida:
        // 1) Secreto largo anidado con uno corto y partido por \t, \u0001 o \u2028 en crudo (no solo CSI).
        // 2) Sesión propia sin secretos con otra sesión abierta cuyo secreto va precedido de un ESC suelto (\u001b): sin pasar
        //    por ReconstruirTapada, LimpiarAnsi se comía el ESC y la primera letra del secreto.
        [Theory]
        [InlineData("Clave", "ClaveAdmin99", "salida Clave\tAdmin99 fin\n")]
        [InlineData("Clave", "ClaveAdmin99", "salida Clave\u0001Admin99 fin\n")]
        [InlineData("Clave", "ClaveAdmin99", "salida Clave\u2028Admin99 fin\n")]
        [InlineData("Clave", "ClaveAdmin99", "salida Clave\u001b[0mAdmin99 fin\n")]
        [InlineData("", "ClaveAdmin99", "salida \u001bClaveAdmin99 fin\n")]
        public async Task ATextoTapadoYReconstruirSalida_ControlesOSecuenciasYOtraSesionAbierta_NoDejaTrozo(string corto, string largo, string crudo)
        {
            // Arrange
            SecretosSesion propia = new();
            SecretosSesion otra = new();
            if (corto.Length > 0)
                _ = propia.Registrar(Encoding.UTF8.GetBytes(corto));
            _ = otra.Registrar(Encoding.UTF8.GetBytes(largo));
            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(crudo);
                string tapado = ConversorTexto.ATextoTapado(bytes, propia, isComoTerminal: false);
                string escapado = ConContexto(propia, () => HerramientasSsh.EscaparTextoServidor(tapado, propia));

                // También por ReconstruirSalida sobre una petición interna (Salida.SecretosDeSesion == null).
                OpcionesNativeSsh opciones = new();
                await using GestorSesiones gestor = new(new NativeSsh.Test.Sesion.Falsos.FabricaFalsa(_ => new NativeSsh.Test.Sesion.Falsos.RespuestaFalsa(string.Empty, 0)), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);
                HerramientasSsh herramientas = new(gestor, opciones);
                DestinoSsh destino = DestinoSsh.Resuelto("ana", "127.0.0.1", 22, null, null);
                Peticion peticion = new(destino, "cmd", TimeSpan.FromSeconds(10), 4096, TimeProvider.System) { Herramienta = "ssh_set_cwd" };
                peticion.UsarSecretosSesion(propia, isTaparEnLaSalida: false);
                peticion.Salida.Escribir(bytes);
                _ = peticion.TryFinalizar(EstadoPeticionEnum.Completado, 0, aviso: null);
                string reconstruida = herramientas.ReconstruirSalida(peticion, out _);

                // Assert
                using AssertionScope condiciones = new();
                ComprobarSinTrozo("ATextoTapado", largo, tapado, "salida ~~~~~~~~~~~~ fin\n");
                ComprobarSinTrozo("ATextoTapado->Escapar", largo, escapado, "salida ~~~~~~~~~~~~ fin\\n");
                ComprobarSinTrozo("ReconstruirSalida", largo, reconstruida, "salida ~~~~~~~~~~~~ fin\n");
                peticion.Salida.Liberar();
            }
            finally
            {
                otra.Liberar();
                propia.Liberar();
            }
        }

        // CorteDelTexto (isAlFinal false y true): un secreto registrado en otra sesión después del tapado inicial y partido por
        // CSI o control justo cruzando el punto de corte (AcotarErrores / InformeEscritura.AcotarSalidaDelScript) no deja trozo.
        [Theory]
        [InlineData(false, "\u001b[0m")]
        [InlineData(false, "\t")]
        [InlineData(true, "\u001b[0m")]
        [InlineData(true, "\t")]
        public void CorteDelTexto_SecretoDeOtraSesionPartidoPorControlCruzandoElCorte_NoDejaTrozo(bool isAlFinal, string partidor)
        {
            // Arrange
            const string Secreto = "OtraSesion_Kq7Wz3Pm9Rt";
            SecretosSesion otra = new();
            _ = otra.Registrar(Encoding.UTF8.GetBytes(Secreto));
            try
            {
                string partido = Secreto[..10] + partidor + Secreto[10..];
                string prefijo = new('X', 40);
                string sufijo = new('Z', 40);
                string texto = prefijo + partido + sufijo;
                int corteEnMedio = prefijo.Length + 10 + partidor.Length + 3;

                // Act
                int posicion = TapadoSecretos.CorteDelTexto(texto, corteEnMedio, isAlFinal);
                string quedado = isAlFinal ? texto[posicion..] : texto[..posicion];
                string escapado = HerramientasSsh.EscaparTextoServidor(quedado);

                // Assert
                using AssertionScope condiciones = new();
                ComprobarSinTrozo($"CorteDelTexto(isAlFinal={isAlFinal})", Secreto, quedado, isAlFinal ? sufijo : prefijo);
                ComprobarSinTrozo($"CorteDelTexto->Escapar(isAlFinal={isAlFinal})", Secreto, escapado, isAlFinal ? sufijo : prefijo);
            }
            finally
            {
                otra.Liberar();
            }
        }

        // ssh_stat (InterpretarMetadatos -> JSON): propietario, grupo, destinoEnlace, tipo, permisos y ultimaModificacion con un
        // secreto partido por un control o una secuencia (de la propia sesión o de otra abierta) salen tapados antes de serializar
        // a JSON (si no, JSON escaparía el control como \u001B/\t y la frontera ya no lo reconocería).
        [Theory]
        [InlineData("propietario", false)]
        [InlineData("propietario", true)]
        [InlineData("grupo", false)]
        [InlineData("grupo", true)]
        [InlineData("destinoEnlace", true)]
        [InlineData("tipo", true)]
        [InlineData("permisos", true)]
        [InlineData("ultimaModificacion", true)]
        public void Stat_CamposConSecretoPartidoPorControlOSecuencia_NoSalenEnJsonNiLog(string campo, bool isOtraSesion)
        {
            // Arrange
            const string Corto = "Clave";
            const string Largo = "ClaveAdmin99";
            const string Partido = "Clave\u001b[0mAdmin99";
            const string IdMarca = "0123456789abcdef0123456789abcdef";
            SecretosSesion propia = new();
            SecretosSesion? otra = isOtraSesion ? new SecretosSesion() : null;
            _ = propia.Registrar(Encoding.UTF8.GetBytes(Corto));
            _ = (otra ?? propia).Registrar(Encoding.UTF8.GetBytes(Largo));
            MethodInfo interpretar = typeof(HerramientasSsh).GetMethod("InterpretarMetadatos", BindingFlags.NonPublic | BindingFlags.Static)!;
            try
            {
                string tipo = campo == "tipo" ? Partido : campo == "destinoEnlace" ? "enlace simbólico" : "archivo regular";
                string permisos = campo == "permisos" ? Partido : "644";
                string fecha = campo == "ultimaModificacion" ? Partido : "2026-10-05 01:00:00";
                string dueno = campo == "propietario" ? Partido : "ana";
                string grupo = campo == "grupo" ? Partido : "devs";
                string linea = $"{tipo}|12|{permisos}|{fecha}|{dueno}:{grupo}:\n";
                if (campo == "destinoEnlace")
                    linea += $"__NS_STAT_{IdMarca}_DESTINO__/srv/{Partido}\n";

                // Act
                ResultadoMetadatos res = ConContexto(propia, () => (ResultadoMetadatos)interpretar.Invoke(null, ["/srv/a.txt", linea, IdMarca])!);
                string json = JsonSerializer.Serialize(res, ContextoJsonNativeSsh.OpcionesHerramientas);

                // Assert
                using AssertionScope condiciones = new();
                ComprobarSinTrozo($"ssh_stat.{campo}", Largo, json, "{\"ruta\":\"/srv/a.txt\",\"existe\":true}");
                _ = json.Should().Contain(TapadoSecretos.Marca);
            }
            finally
            {
                otra?.Liberar();
                propia.Liberar();
            }
        }

        // Fuzz determinista de M-A: secretos anidados y partidos por controles/CSI/OSC/separadores/saneado en DepurarErrores
        // (completo e incompleto), DepurarErrores->Sanear, RespuestaSinBash y ATextoTapado con dos sesiones abiertas.
        [Fact]
        public void Fuzz_SecretosAnidadosYPartidosConDosSesiones_SinTrozoNiExcepcion()
        {
            Random azar = new(27001);
            (string Corto, string Largo)[] pares =
            [
                ("Clave", "ClaveAdmin99"),
                ("hunter2", "hunter2-prod-2024"),
                ("XYZW", "LONGPREFIX_XYZW_tail"),
                ("ClaveAdmin", "AdminRoot99"),
                ("abab", "abababab")
            ];
            List<string> fallos = [];
            const int Iteraciones = 600;
            for (int it = 0; it < Iteraciones; it++)
            {
                (string corto, string largo) = pares[azar.Next(pares.Length)];
                SecretosSesion propia = new();
                SecretosSesion otra = new();
                _ = propia.Registrar(Encoding.UTF8.GetBytes(corto));
                _ = otra.Registrar(Encoding.UTF8.GetBytes(largo));
                try
                {
                    int corte = 1 + azar.Next(largo.Length - 1);
                    string partidor = PartidoresSanear[azar.Next(PartidoresSanear.Length)];
                    string rellenoAntes = new(Relleno[azar.Next(Relleno.Length)], azar.Next(1, 20));
                    string rellenoDespues = new(Relleno[azar.Next(Relleno.Length)], azar.Next(1, 20));
                    string texto = $"{rellenoAntes}{largo[..corte]}{partidor}{largo[corte..]}{rellenoDespues}";
                    byte[] bytes = Encoding.UTF8.GetBytes(texto);
                    bool isIncompleto = azar.Next(2) == 0;
                    int largoRecorte = isIncompleto ? azar.Next(1, bytes.Length + 1) : bytes.Length;
                    byte[] trozoBytes = bytes[..largoRecorte];

                    ResultadoCanalExec res = new(1, null, ReadOnlyMemory<byte>.Empty, trozoBytes, false) { IsErroresIncompletos = isIncompleto };
                    HerramientasSsh.ErroresCanal depurado = HerramientasSsh.DepurarErrores(res, propia);
                    string citado = ConContexto(propia, () => depurado.Citado);
                    string saneado = ConContexto(propia, () => HerramientasSsh.Sanear(depurado.Texto));
                    string limpia = RespuestaSinBash.Limpiar(TapadoSecretos.ATextoSinTrozo(trozoBytes, trozoBytes.Length, isIncompleto, propia), propia);
                    string tapado = ConversorTexto.ATextoTapado(bytes, propia, isComoTerminal: false);

                    string[] secretos = [corto, largo];
                    foreach ((string nombre, string salida) in new[] { ("Citado", citado), ("Sanear", saneado), ("Limpiar", limpia), ("ATextoTapado", tapado) })
                    {
                        if (CorteSinTrozoFuzzTests.Trozo(salida, secretos) is { } fuga)
                            fallos.Add($"it={it} {nombre} fuga «{fuga}» en «{salida}»");
                        else if (CorteSinTrozoFuzzTests.IsMarcaPartida(salida))
                            fallos.Add($"it={it} {nombre} marca partida en «{salida}»");
                    }
                }
                finally
                {
                    otra.Liberar();
                    propia.Liberar();
                }
            }

            _ = fallos.Should().BeEmpty($"fallos encontrados:\n{string.Join("\n", fallos.Take(6))}");
        }

        // Tope y monotonía de CorteDelTexto:
        // 1) Ante una oscilación (un subpaso retrocede hacia el lado inseguro), la cota monótona impide el
        //    bucle infinito y termina en <= 2 pasos conservando el corte seguro.
        // 2) Si los pasos no convergen dentro del tope (MaxPasosCorte), termina acotado y falla del lado seguro (0 o Length).
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void CorteDelTexto_OscilacionYAgotamientoDelTope_TerminaEnPasosAcotadosYDelLadoSeguro(bool isAlFinal)
        {
            // Arrange
            MethodInfo? sobrecarga = typeof(TapadoSecretos).GetMethod(
                "CorteDelTexto",
                BindingFlags.NonPublic | BindingFlags.Static,
                [typeof(string), typeof(int), typeof(bool), typeof(Func<string, int, bool, int>), typeof(Func<string, int, bool, int>), typeof(int)]);
            _ = sobrecarga.Should().NotBeNull("CorteDelTexto debe exponer su bucle acotado y monótono verificable");

            string texto = new('a', 200);
            int llamadasOscilacion = 0;
            Func<string, int, bool, int> fueraOscilante = (t, pos, alFinal) =>
            {
                llamadasOscilacion++;
                // Intenta retroceder hacia el lado inseguro.
                return alFinal ? Math.Max(0, pos - 5) : Math.Min(t.Length, pos + 5);
            };
            Func<string, int, bool, int> abiertasSeguro = (t, pos, alFinal) =>
                alFinal ? Math.Min(t.Length, pos == 100 ? 110 : pos) : Math.Max(0, pos == 100 ? 90 : pos);

            int llamadasTope = 0;
            Func<string, int, bool, int> pasoUnitario = (t, pos, alFinal) =>
            {
                llamadasTope++;
                return alFinal ? Math.Min(t.Length, pos + 1) : Math.Max(0, pos - 1);
            };
            Func<string, int, bool, int> identidad = (_, pos, _) => pos;

            // La misma oscilación en el segundo paso (el de las sesiones abiertas), con el primero seguro: los dos pasos llevan la
            // cota monótona.
            int llamadasOscilacionAbiertas = 0;
            Func<string, int, bool, int> abiertasOscilante = (t, pos, alFinal) =>
            {
                llamadasOscilacionAbiertas++;
                return alFinal ? Math.Max(0, pos - 5) : Math.Min(t.Length, pos + 5);
            };

            // Act
            int resOscilacion = (int)sobrecarga!.Invoke(null, [texto, 100, isAlFinal, fueraOscilante, abiertasSeguro, 64])!;
            int resOscilacionAbiertas = (int)sobrecarga.Invoke(null, [texto, 100, isAlFinal, abiertasSeguro, abiertasOscilante, 64])!;
            int resTope = (int)sobrecarga.Invoke(null, [texto, 100, isAlFinal, pasoUnitario, identidad, 10])!;

            // Assert
            using AssertionScope condiciones = new();
            _ = resOscilacion.Should().Be(isAlFinal ? 110 : 90, "el retroceso al lado inseguro se bloquea y el paso seguro se conserva");
            _ = llamadasOscilacion.Should().BeLessThanOrEqualTo(3, "converge de inmediato sin oscilar");
            _ = resOscilacionAbiertas.Should().Be(isAlFinal ? 110 : 90, "el retroceso del segundo paso al lado inseguro también se bloquea");
            _ = llamadasOscilacionAbiertas.Should().BeLessThanOrEqualTo(3, "el segundo paso tampoco oscila");
            _ = llamadasTope.Should().Be(10, "corta exactamente al agotar maxPasos");
            _ = resTope.Should().Be(isAlFinal ? texto.Length : 0, "al agotar el tope falla del lado seguro (recorta todo)");
        }

        // Por la entrada de producción, con sus dos pasos y su tope (MaxPasosCorte): un corte que hay que mover una vez (cae dentro de
        // una marca o parte el secreto de otra sesión abierta) se queda junto a lo que lo movió. Con un tope que no deje ver que ya no
        // se mueve, acabaría en el lado seguro y se iría el texto entero.
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void CorteDelTexto_CorteQueSeMueveUnaVez_SoloQuitaLoQueLoMovio(bool isMarca, bool isAlFinal)
        {
            // Arrange
            const string Secreto = "OtraSesion_Kq7Wz3Pm9Rt";
            SecretosSesion otra = new();
            _ = otra.Registrar(Encoding.UTF8.GetBytes(Secreto));
            try
            {
                string enMedio = isMarca ? TapadoSecretos.Marca : Secreto;

                // Act
                int posicion = TapadoSecretos.CorteDelTexto($"delante {enMedio} detrás", "delante ".Length + 5, isAlFinal);

                // Assert
                _ = posicion.Should().Be("delante ".Length + (isAlFinal ? enMedio.Length : 0));
            }
            finally
            {
                otra.Liberar();
            }
        }

        // Prueba de arquitectura sobre el IL de NativeSsh.dll: todos los llamadores de ATextoSinTrozo, ATextoTapado y CorteDelTexto,
        // y todos los tipos [JsonSerializable] de ContextoJsonNativeSsh, deben estar inventariados y auditados por las pruebas de
        // propiedad. Si se añade un nuevo camino sin cubrirlo, esta prueba falla. Límite: no recorre los que escapan sin cortar
        // (EscaparTextoServidor y EscapeControles.Escapar tienen decenas de llamadores, con y sin texto del servidor); esos los
        // cubren las pruebas de propiedad de cada sitio.
        [Fact]
        public void Arquitectura_CaminosDeTransformacionYTiposJson_TodosInventariados()
        {
            // Arrange
            string[] tiposJsonEsperados =
            [
                nameof(ControlComando),
                nameof(ResultadoEstado),
                nameof(ResumenTransferencia),
                nameof(ResultadoAccion),
                nameof(ResultadoMetadatos),
                nameof(ResultadoMetadatosVarios),
                nameof(ResultadoEscritura),
                nameof(ResultadoDirectorioTrabajo),
                "EdicionTexto[]"
            ];

            string[] llamadoresATextoSinTrozoEsperados =
            [
                "HerramientasSsh.DepurarErrores",
                "SesionShell.DescribirShellSinPrograma",
                "SesionShell.ExigirProgramaArrancado",
                "SesionShell.TextoSinTrozos"
            ];

            string[] llamadoresATextoTapadoEsperados =
            [
                "HerramientasSsh.ReconstruirTapada"
            ];

            string[] llamadoresCorteDelTextoEsperados =
            [
                "HerramientasSsh.AcotarErrores",
                "HerramientasSsh.AcotarTextoLibre",
                "HerramientasSsh.FinalDeLinea",
                "HerramientasSsh.PrincipioDeLinea",
                "HerramientasSsh.Recortar",
                "HerramientasSsh.Sanear",
                "InformeEscritura.DescribirSalidaDelScript",
                "RespuestaSinBash.Limpiar",
                "SesionShell.DescribirShellSinPrograma"
            ];

            // Act
            string[] tiposJsonReales = [.. typeof(ContextoJsonNativeSsh).GetCustomAttributesData()
                .Where(static a => a.AttributeType == typeof(JsonSerializableAttribute))
                .Select(static a => ((Type)a.ConstructorArguments[0].Value!).Name)
                .OrderBy(static n => n, StringComparer.Ordinal)];

            Dictionary<string, HashSet<string>> llamadores = BuscarLlamadoresEnIl(
                typeof(TapadoSecretos).Assembly.Location,
                [
                    ("TapadoSecretos", "ATextoSinTrozo"),
                    ("ConversorTexto", "ATextoTapado"),
                    ("TapadoSecretos", "CorteDelTexto")
                ]);

            // Assert
            using AssertionScope condiciones = new();
            _ = tiposJsonReales.Should().BeEquivalentTo(tiposJsonEsperados.OrderBy(static n => n, StringComparer.Ordinal), "cualquier nuevo DTO JSON de respuesta requiere auditoría de tapado M-A/M-B");
            _ = llamadores["TapadoSecretos.ATextoSinTrozo"].OrderBy(static n => n, StringComparer.Ordinal).Should().Equal(llamadoresATextoSinTrozoEsperados);
            _ = llamadores["ConversorTexto.ATextoTapado"].OrderBy(static n => n, StringComparer.Ordinal).Should().Equal(llamadoresATextoTapadoEsperados);
            _ = llamadores["TapadoSecretos.CorteDelTexto"].OrderBy(static n => n, StringComparer.Ordinal).Should().Equal(llamadoresCorteDelTextoEsperados);
        }

        private static Dictionary<string, HashSet<string>> BuscarLlamadoresEnIl(string rutaEnsamblado, (string Tipo, string Metodo)[] objetivos)
        {
            Dictionary<string, HashSet<string>> encontrados = objetivos.ToDictionary(static o => $"{o.Tipo}.{o.Metodo}", static _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
            using FileStream flujo = File.OpenRead(rutaEnsamblado);
            using PEReader pe = new(flujo);
            MetadataReader lector = pe.GetMetadataReader();

            foreach (TypeDefinitionHandle tipoHandle in lector.TypeDefinitions)
            {
                TypeDefinition tipo = lector.GetTypeDefinition(tipoHandle);
                string nombreTipo = NombreContenedorRaiz(lector, tipoHandle);
                string nombreTipoPropio = lector.GetString(tipo.Name);
                foreach (MethodDefinitionHandle metodoHandle in tipo.GetMethods())
                {
                    MethodDefinition metodo = lector.GetMethodDefinition(metodoHandle);
                    if (metodo.RelativeVirtualAddress == 0)
                        continue;

                    string nombreMetodo = NormalizarMetodo(lector.GetString(metodo.Name), nombreTipoPropio);
                    MethodBodyBlock cuerpo = pe.GetMethodBody(metodo.RelativeVirtualAddress);
                    ReadOnlySpan<byte> il = cuerpo.GetILContent().AsSpan();
                    foreach (int token in TokensLlamados(il))
                    {
                        (string destinoTipo, string destinoMetodo)? destino = ResolverDestino(lector, token);
                        if (destino is null)
                            continue;

                        string clave = $"{destino.Value.destinoTipo}.{destino.Value.destinoMetodo}";
                        if (!encontrados.TryGetValue(clave, out HashSet<string>? conjunto))
                            continue;

                        // Excluir llamadas recursivas / sobrecargas del mismo método en la misma clase.
                        if (nombreTipo == destino.Value.destinoTipo && nombreMetodo == destino.Value.destinoMetodo)
                            continue;

                        _ = conjunto.Add($"{nombreTipo}.{nombreMetodo}");
                    }
                }
            }

            return encontrados;
        }

        private static (string Tipo, string Metodo)? ResolverDestino(MetadataReader lector, int token)
        {
            uint tabla = (uint)token >> 24;
            if (tabla is not (0x06 or 0x0A))
                return null;

            EntityHandle handle = System.Reflection.Metadata.Ecma335.MetadataTokens.EntityHandle(token);
            if (handle.Kind == HandleKind.MethodDefinition)
            {
                MethodDefinition m = lector.GetMethodDefinition((MethodDefinitionHandle)handle);
                TypeDefinition t = lector.GetTypeDefinition(m.GetDeclaringType());
                return (lector.GetString(t.Name), lector.GetString(m.Name));
            }

            if (handle.Kind == HandleKind.MemberReference)
            {
                MemberReference r = lector.GetMemberReference((MemberReferenceHandle)handle);
                string tipo = r.Parent.Kind == HandleKind.TypeDefinition
                    ? lector.GetString(lector.GetTypeDefinition((TypeDefinitionHandle)r.Parent).Name)
                    : r.Parent.Kind == HandleKind.TypeReference
                    ? lector.GetString(lector.GetTypeReference((TypeReferenceHandle)r.Parent).Name)
                    : string.Empty;
                return (tipo, lector.GetString(r.Name));
            }

            return null;
        }

        // Las instrucciones de IL por su código, con el tamaño de su operando. De la tabla de .NET: con una hecha a mano, equivocada en
        // seis ('throw', 'initobj'…), el recorrido se descuadraba, dejaba de ver llamadas y podía salirse del método.
        private static readonly Dictionary<short, OpCode> InstruccionesIl = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(static f => (OpCode)f.GetValue(null)!).ToDictionary(static o => o.Value);

        private static List<int> TokensLlamados(ReadOnlySpan<byte> il)
        {
            List<int> tokens = [];
            for (int i = 0; i < il.Length;)
            {
                int codigo = il[i++];
                if (codigo == 0xFE)
                    codigo = 0xFE00 | il[i++];
                OpCode instruccion = InstruccionesIl[unchecked((short)codigo)];
                if (instruccion == OpCodes.Call || instruccion == OpCodes.Callvirt || instruccion == OpCodes.Ldftn)
                    tokens.Add(BitConverter.ToInt32(il.Slice(i, 4)));
                OperandType operando = instruccion.OperandType;
                i += operando == OperandType.InlineNone ? 0
                    : operando is OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar ? 1
                    : operando == OperandType.InlineVar ? 2
                    : operando is OperandType.InlineI8 or OperandType.InlineR ? 8
                    : operando == OperandType.InlineSwitch ? 4 + (4 * BitConverter.ToInt32(il.Slice(i, 4)))
                    : 4;
            }

            return tokens;
        }

        private static string NombreContenedorRaiz(MetadataReader lector, TypeDefinitionHandle handle)
        {
            TypeDefinition actual = lector.GetTypeDefinition(handle);
            while (actual.IsNested)
                actual = lector.GetTypeDefinition(actual.GetDeclaringType());
            return lector.GetString(actual.Name);
        }

        private static string NormalizarMetodo(string nombreMetodo, string nombreTipo)
        {
            if (nombreMetodo == "MoveNext" && nombreTipo.StartsWith('<'))
            {
                int cierre = nombreTipo.IndexOf('>', StringComparison.Ordinal);
                if (cierre > 1)
                    return nombreTipo[1..cierre];
            }

            if (nombreMetodo.StartsWith('<'))
            {
                int cierre = nombreMetodo.IndexOf('>', StringComparison.Ordinal);
                if (cierre > 1)
                    return nombreMetodo[1..cierre];
            }

            return nombreMetodo;
        }

        private static void ComprobarSinTrozo(string que, string secreto, string texto, string control)
        {
            string textoSinMarcas = texto.Replace(TapadoSecretos.Marca, "\u0001", StringComparison.Ordinal);
            string logSinMarcas = PorElLog(texto).Replace(TapadoSecretos.Marca, "\u0001", StringComparison.Ordinal);
            string logControl = PorElLog(control);
            string sinControl = SinControles(secreto);
            foreach (string forma in new[] { secreto, EscapeControles.Escapar(secreto), sinControl })
            {
                if (forma.Length < 4)
                    continue;
                TrozosSecreto.NingunoDeMasQueEnElControl(textoSinMarcas, control, forma, $"{que}: texto");
                TrozosSecreto.NingunoDeMasQueEnElControl(logSinMarcas, logControl, forma, $"{que}: log");
            }
        }

        private static string SinControles(string texto)
        {
            StringBuilder sb = new(texto.Length);
            foreach (Rune r in texto.EnumerateRunes())
                if (!CaracteresQuitados.IsQuitadoAlSanear(r))
                    _ = sb.Append(r.ToString());
            return sb.ToString();
        }

        private static string PorElLog(string texto)
        {
            Captura captura = new();
            using ProveedorLogsTapado proveedor = new(captura);
            proveedor.CreateLogger("ModelContextProtocol.Server.McpServer").Log(LogLevel.Error, default, "\"ssh_x\" threw an unhandled exception.", new NativeSsh.Comun.NativeSshException(texto), static (estado, _) => estado);
            return string.Join("\n", captura.Lineas);
        }

        private static T ConContexto<T>(SecretosSesion sesion, Func<T> accion)
        {
            ContextoTapado? antes = ContextoTapado.Actual;
            ContextoTapado.Actual = new ContextoTapado();
            try
            {
                ContextoTapado.Anotar(sesion);
                return accion();
            }
            finally
            {
                ContextoTapado.Actual = antes;
            }
        }

        private sealed class Captura : ILoggerProvider
        {
            public List<string> Lineas { get; } = [];
            public ILogger CreateLogger(string categoryName) => new Registrador(Lineas);
            public void Dispose() { }

            private sealed class Registrador(List<string> lineas) : ILogger
            {
                public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
                public bool IsEnabled(LogLevel logLevel) => true;
                public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                {
                    lineas.Add(formatter(state, exception));
                    if (exception is not null)
                        lineas.Add(exception.ToString());
                }
            }
        }
    }
}
