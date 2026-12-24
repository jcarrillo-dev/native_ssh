using System.Buffers;
using System.Diagnostics;
using System.Linq;
using System.Text;
using FluentAssertions;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Protocolo.Comando
{
    // Los envíos del protocolo (ConstructorComando: E, V y T) ejecutados por un bash real de la máquina abierto como el de la
    // sesión (BashProtocoloPrueba: captura con identidad y rutas, y red), con los envíos y lo «tecleado» entre ellos en el
    // orden en que llegarían al terminal. Comprueba por comportamiento: que lo tecleado no se ejecuta, que la cola lo cuenta
    // en su recuento al llegar el envío siguiente, el tope del recuento, que nada del usuario rompe la cola, que un envío
    // que no llega entero no se ejecuta (sin marca de inicio) y las causas de la marca de inicio. Lo que depende del
    // terminal (Ctrl+D, Ctrl+C, la red del prompt) se prueba con un terminal real en las pruebas de integración.
    [Trait("Categoria", "SoloLinux")]
    public sealed class ColaCentinelaBashTests : IDisposable
    {
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(60);

        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_cola_{Guid.NewGuid():N}")).FullName;
        private readonly ArrayBufferWriter<byte> _entrada = new();
        private readonly List<Guid> _ids = [];
        private BashProtocoloPrueba? _bash;
        private int _codigoSalidaBash;

        public void Dispose()
        {
            _bash?.Dispose();
            Directory.Delete(_directorio, recursive: true);
        }

        private string Testigo(string nombre) => Path.Combine(_directorio, nombre);

        private BashProtocoloPrueba Bash => _bash ?? throw new InvalidOperationException("Falta AbrirAsync.");

        // Abre el bash (captura y red) en el directorio de la prueba, que es su $HOME. entorno: variables de más (el locale).
        private async Task AbrirAsync(IReadOnlyDictionary<string, string>? entorno = null)
        {
            _bash = await BashProtocoloPrueba.AbrirAsync(_directorio, Limite, entorno);
            _ = _bash.CodigoRed.Should().Be(0, "sin terminal, la red queda igual de solo lectura");
        }

        private int Envio(string comando, string? esperado)
        {
            Guid id = Guid.NewGuid();
            ConstructorComando.EscribirComando(comando, id, Bash.Centinela, _entrada, Bash.Identidad, Bash.Rutas, esperado);
            _ids.Add(id);
            return _ids.Count - 1;
        }

        // Un envío de comando que corre en el directorio de la prueba (el $HOME del bash).
        private int Comando(string comando) => Envio(comando, _directorio);

        // Un envío de comando que tiene que correr en 'directorio' (el literal que manda native_ssh).
        private int ComandoEn(string comando, string directorio) => Envio(comando, directorio);

        // Un envío que no exige el directorio de trabajo (las órdenes que no dependen de él).
        private int ComandoLibre(string comando) => Envio(comando, null);

        private void Teclear(string texto) => _entrada.Write(Encoding.UTF8.GetBytes(texto));

        // Un envío de comando que llega cambiado: 'cambio' recibe sus líneas (sin el '\n' final) y devuelve las que llegan al
        // shell, como si otro proceso que lee del terminal se comiera parte de él.
        private int ComandoCambiado(string comando, Func<List<string>, List<string>> cambio)
        {
            Guid id = Guid.NewGuid();
            ArrayBufferWriter<byte> envio = new();
            ConstructorComando.EscribirComando(comando, id, Bash.Centinela, envio, Bash.Identidad, Bash.Rutas, _directorio);
            List<string> lineas = [.. Encoding.UTF8.GetString(envio.WrittenSpan).Split('\n')];
            _entrada.Write(Encoding.UTF8.GetBytes(string.Join('\n', cambio(lineas))));
            _ids.Add(id);
            return _ids.Count - 1;
        }

        // Las líneas de la carga de E ('#<nonce>:…') de un envío, por su índice en él.
        private static List<int> LineasCarga(List<string> lineas) =>
            [.. lineas.Select((l, i) => (l, i)).Where(p => p.l.Length > 34 && p.l[0] == '#' && p.l[33] == ':').Select(p => p.i)];

        // Una línea de recuperación (tras Ctrl+C), como la escribe SesionShell. isComidas: las líneas de su prefijo (el salto,
        // el centinela de la cola y el de la red) se las come otro lector y no llegan: la cola que esperaba lee la línea de la
        // recuperación en su lugar; entonces no da su marcador y no se añade.
        private void Recuperacion(Guid id, bool isComidas = false)
        {
            ArrayBufferWriter<byte> linea = new();
            ConstructorComando.EscribirRecuperacion(id, Bash.Centinela, linea, Bash.Identidad, Bash.Rutas);
            string texto = Encoding.UTF8.GetString(linea.WrittenSpan);
            if (isComidas)
            {
                Teclear(texto[texto.IndexOf("\"trap\"", StringComparison.Ordinal)..]);
                return;
            }

            Teclear(texto);
            _ids.Add(id);
        }

        // Envía todo y devuelve lo que dijo el shell de cada envío. isConCentinela: termina con la línea que acaba la espera
        // de la última cola (si no, la cola lee hasta el EOF).
        private async Task<EnvioBash[]> EjecutarAsync(bool isConCentinela = true)
        {
            (string salida, _codigoSalidaBash) = await Bash.TerminarAsync(_entrada.WrittenMemory, isConCentinela, Limite);
            _ = Bash.Errores.Should().BeEmpty("la cola no escribe nada en stderr");
            return BashProtocoloPrueba.Analizar(salida, _ids);
        }

        // La línea que mediría un múltiplo de 64 lleva un espacio más (ConstructorComando.EscribirLineaDelShell): bash la ejecuta igual, y la de
        // recuperación sigue acabando en el centinela. Aquí la cola no tiene terminal, y el 'stty -g', que mueve la longitud, no se aplica a nada.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task LineaConElEspacioDeMas_SeEjecutaIgual(bool isRecuperacion)
        {
            // Arrange
            await AbrirAsync();
            Guid id = Guid.NewGuid();
            string? envio = null;
            for (int i = 0; i < 64 * 200 && envio is null; i++)
            {
                RutasShell rutas = Bash.Rutas with { SttyG = new string('0', i % 64) + Bash.Rutas.SttyG };
                ArrayBufferWriter<byte> escritor = new();
                if (isRecuperacion)
                    ConstructorComando.EscribirRecuperacion(id, Bash.Centinela, escritor, Bash.Identidad, rutas);
                else
                    ConstructorComando.EscribirComando("echo A", id, Bash.Centinela, escritor, Bash.Identidad, rutas, _directorio);
                string texto = Encoding.UTF8.GetString(escritor.WrittenSpan);
                if (texto.Contains(isRecuperacion ? $"\"$$\"  #{Bash.Centinela:N}\n" : "\"$$\" \n", StringComparison.Ordinal))
                    envio = texto;
            }

            _ = envio.Should().NotBeNull("alguna de esas longitudes es un múltiplo de 64");
            Teclear(envio!);
            _ids.Add(id);
            _ = Comando("echo B");

            // Act
            EnvioBash[] envios = await EjecutarAsync();

            // Assert
            _ = envios.Select(m => m.Final).Should().Equal(isRecuperacion ? 130 : 0, 0);
            _ = envios.Select(m => m.Salida).Should().Equal(isRecuperacion ? string.Empty : "A\n", "B\n");
        }

        [Fact]
        public async Task LineasTecleadas_NoSeEjecutanYCuentanEnElRecuentoDeSuColaUnaVez()
        {
            // Arrange
            await AbrirAsync();
            _ = Comando("echo A");
            Teclear($"respuesta\ntouch {Testigo("uno")}\n\n");
            _ = Comando("echo B");
            _ = Comando("echo C");

            // Act
            EnvioBash[] envios = await EjecutarAsync();

            // Assert
            _ = File.Exists(Testigo("uno")).Should().BeFalse();
            _ = envios.Select(m => m.Recuento).Should().Equal(3, 0, 0);
            _ = envios.Select(m => m.Inicio).Should().Equal(0, 0, 0);
            _ = envios[1].Salida.Should().Be("B\n");
        }

        [Fact]
        public async Task LineaAMedias_SeJuntaConElCentinelaYCuentaComoUna()
        {
            // Arrange
            await AbrirAsync();
            _ = Comando("true");
            Teclear($"l1\ntouch {Testigo("medias")}");
            _ = Comando("echo B");

            // Act
            EnvioBash[] envios = await EjecutarAsync();

            // Assert
            _ = File.Exists(Testigo("medias")).Should().BeFalse();
            _ = envios[0].Recuento.Should().Be(2);
        }

        // Una línea que lleva el centinela en medio (no al final) no termina la espera: se cuenta y se descarta.
        [Fact]
        public async Task CentinelaEnMedioDeUnaLinea_NoTerminaLaEspera()
        {
            // Arrange
            await AbrirAsync();
            _ = Comando("true");
            Teclear($"#{Bash.Centinela:N}; touch {Testigo("medio")}\n");
            _ = Comando("echo B");

            // Act
            EnvioBash[] envios = await EjecutarAsync();

            // Assert
            _ = File.Exists(Testigo("medio")).Should().BeFalse();
            _ = envios[0].Recuento.Should().Be(1);
        }

        // El recuento se queda en MarcadorFin.MaxLineasDescartadas (más cifras romperían la marca) y se descartan todas.
        [Fact]
        public async Task MasLineasQueElTope_ElRecuentoSeQuedaEnElTopeYNoSeEjecutaNinguna()
        {
            // Arrange
            await AbrirAsync();
            _ = Comando("true");
            Teclear(string.Concat(Enumerable.Repeat("x\n", MarcadorFin.MaxLineasDescartadas + 1)));
            Teclear($"touch {Testigo("tope")}\n");
            _ = Comando("echo B");
            _ = Comando("echo C");

            // Act
            EnvioBash[] envios = await EjecutarAsync();

            // Assert
            _ = File.Exists(Testigo("tope")).Should().BeFalse();
            _ = envios.Select(m => m.Recuento).Should().Equal(MarcadorFin.MaxLineasDescartadas, 0, 0);
        }

        // Una función o un alias 'read', 'break' o 'test', 'enable -n read', las opciones del usuario (set -u -e -f -a,
        // pipefail, un IFS raro, opciones de patrones) y alias de palabras reservadas no cambian nada: la cola corre en un
        // proceso limpio, que no hereda nada de eso.
        [Theory]
        [InlineData("read() { return 0; }")]
        [InlineData("shopt -s expand_aliases; alias read=true")]
        [InlineData("enable -n read")]
        [InlineData("break() { :; }; test() { return 0; }; [() { return 0; }")]
        [InlineData("set -u -e -o pipefail -f -a; IFS='0123456789abcdef '; shopt -s nocasematch extglob nullglob failglob dotglob expand_aliases; alias case='echo ALIAS' esac='echo ALIAS' in='echo ALIAS' while='echo ALIAS' do='echo ALIAS' done='echo ALIAS'")]
        public async Task LoQueDejaElUsuario_NoRompeLaEspera(string preparacion)
        {
            // Arrange
            await AbrirAsync();
            _ = Comando(preparacion);
            _ = Comando("echo A");
            Teclear($"touch {Testigo("usuario")}\notra\n");
            _ = Comando("echo B");

            // Act
            EnvioBash[] envios = await EjecutarAsync();

            // Assert
            _ = File.Exists(Testigo("usuario")).Should().BeFalse();
            _ = envios.Select(m => m.Salida).Should().Equal("", "A\n", "B\n");
            _ = envios.Select(m => m.Recuento).Should().Equal(0, 2, 0);
        }

        // Con 'set -x' la traza no lleva lo tecleado (lo lee la cola, un proceso limpio sin traza).
        [Fact]
        public async Task ConTraza_LoTecleadoNoApareceEnLaSalida()
        {
            // Arrange
            await AbrirAsync();
            string canario = $"Canario{Guid.NewGuid():N}";
            _ = Comando("exec 2>&1; set -x");
            Teclear($"{canario}\n");
            _ = Comando("set +x");

            // Act
            (string salida, _codigoSalidaBash) = await Bash.TerminarAsync(_entrada.WrittenMemory, isConCentinela: true, Limite);
            EnvioBash[] envios = BashProtocoloPrueba.Analizar(salida, _ids);

            // Assert
            _ = salida.Should().NotContain(canario);
            _ = envios[0].Recuento.Should().Be(1);
        }

        // La línea vacía que deja el salto delante del centinela (si no había una línea a medias) no se cuenta; las vacías
        // tecleadas, sí: el recuento es exacto.
        [Theory]
        [InlineData("", 0)]
        [InlineData("\n", 1)]
        [InlineData("\n\n", 2)]
        [InlineData("uno\n\n", 2)]
        [InlineData("\nuno\n", 2)]
        [InlineData("uno", 1)]
        [InlineData("uno\ndos", 2)]
        public async Task LineaVaciaDelSalto_NoSeCuenta(string tecleado, int esperado)
        {
            // Arrange
            await AbrirAsync();
            _ = Comando("true");
            Teclear(tecleado);
            _ = Comando("echo B");

            // Act
            EnvioBash[] envios = await EjecutarAsync();

            // Assert
            _ = envios[0].Recuento.Should().Be(esperado);
            _ = envios[1].Salida.Should().Be("B\n");
        }

        // La línea de recuperación termina en el centinela: si otro lector (un programa que atrapa Ctrl+C y lee líneas) se come
        // las de su prefijo, la cola que esperaba la lee en su lugar, termina sin contarla como tecleada y sin ejecutarla, y la
        // ejecuta el reenvío. La recuperación no lleva marca de inicio (no ejecuta ningún comando).
        [Fact]
        public async Task RecuperacionLeidaFueraDeSitio_NoCuentaNiSeEjecuta()
        {
            // Arrange
            await AbrirAsync();
            _ = Comando("true");
            Guid recuperacion = Guid.NewGuid();
            Recuperacion(recuperacion, isComidas: true);
            Recuperacion(recuperacion);
            _ = Comando("echo B");

            // Act
            EnvioBash[] envios = await EjecutarAsync();

            // Assert
            _ = envios.Select(m => m.Recuento).Should().Equal(0, 0, 0);
            _ = envios.Select(m => m.Final).Should().Equal(0, 130, 0);
            _ = envios[1].Inicio.Should().BeNull();
            _ = envios[2].Salida.Should().Be("B\n");
        }

        // Lo tecleado que lee la cola no queda en ninguna variable del shell de la sesión (antes, una cola abortada por Ctrl+C
        // podía dejar la última línea leída, un secreto, en __ns_d): la cola es otro proceso.
        [Fact]
        public async Task LoQueLeeLaCola_NoQuedaEnElShellDeLaSesion()
        {
            // Arrange
            await AbrirAsync();
            string canario = $"Canario{Guid.NewGuid():N}";
            _ = Comando("true");
            Teclear($"{canario}\n");
            Recuperacion(Guid.NewGuid());
            _ = Comando("( set; declare -p ) | grep -c " + canario + " || true");

            // Act
            EnvioBash[] envios = await EjecutarAsync();

            // Assert
            _ = envios[2].Salida.Should().Be("0\n");
        }

        // Si otro lector se come una línea de la carga del comando (la primera, o la única), E no imprime nada: no hay marca de
        // inicio, no se ejecuta nada del comando y el shell sigue con el siguiente (SesionShell lo da por no ejecutado). Con
        // 'set -u' dejado por un comando, igual.
        [Theory]
        [InlineData(1, "true")]
        [InlineData(2, "true")]
        [InlineData(1, "set -u")]
        [InlineData(2, "set -u")]
        public async Task EnvioSinUnaLineaDeLaCarga_NoSeEjecutaNiDaMarcaDeInicio(int trozos, string preparacion)
        {
            // Arrange
            await AbrirAsync();
            string testigo = Testigo("incompleto");
            string relleno = trozos == 1 ? string.Empty : $"; : '{new string('x', ConstructorComando.Base64PorLineaCarga * 3 / 4)}'";
            _ = Comando(preparacion);
            _ = ComandoCambiado($"touch {testigo}; echo NO{relleno}; touch {testigo}", lineas =>
            {
                List<int> carga = LineasCarga(lineas);
                _ = carga.Should().HaveCount(trozos == 1 ? 1 : 2, "la carga va en líneas de Base64PorLineaCarga caracteres (más las de V)");
                lineas.RemoveAt(carga[0]);
                return lineas;
            });
            _ = Comando("echo B");

            // Act
            EnvioBash[] envios = await EjecutarAsync();

            // Assert
            _ = File.Exists(testigo).Should().BeFalse();
            _ = envios.Select(m => m.Inicio).Should().Equal(0, null, 0);
            _ = envios[1].Salida.Should().BeEmpty();
            _ = envios[2].Salida.Should().Be("B\n");
        }

        // Otro lector se come el salto que termina la última línea de la carga: E la lee junto con la de su fin y no la
        // reconoce; no imprime nada, el comando no se ejecuta y el marcador no puede presentarlo como ejecutado.
        [Fact]
        public async Task SaltoDeLaUltimaLineaDeLaCargaComido_NoSeEjecuta()
        {
            // Arrange
            await AbrirAsync();
            string testigo = Testigo("unido");
            _ = Comando("(exit 7)");
            _ = ComandoCambiado($"touch {testigo}; : '{new string('x', ConstructorComando.Base64PorLineaCarga)}'; echo HECHO", lineas =>
            {
                int ultima = LineasCarga(lineas)[^1];
                lineas[ultima] += lineas[ultima + 1];
                lineas.RemoveAt(ultima + 1);
                return lineas;
            });
            _ = Comando("echo B");

            // Act
            EnvioBash[] envios = await EjecutarAsync();

            // Assert
            _ = File.Exists(testigo).Should().BeFalse();
            _ = envios.Select(m => m.Inicio).Should().Equal(0, null, 0);
            _ = envios[0].Final.Should().Be(7);
            _ = envios[1].Salida.Should().NotContain("HECHO");
            _ = envios[2].Salida.Should().Be("B\n");
        }

        // Un terminal que trunca las líneas largas (el de Linux, en modo canónico, tira lo que pasa de 4095 bytes y conserva
        // el salto) no puede cortar un envío: ninguna de sus líneas llega a ese tamaño, por largo que sea el comando.
        [Fact]
        public void EnvioLargo_NingunaLineaLlegaAlLimiteDelTerminal()
        {
            // Arrange
            string comando = string.Concat(Enumerable.Repeat("echo 'línea con € y ñ'; ", 4000));
            ArrayBufferWriter<byte> envio = new();
            RutasShell rutas = new("/usr/bin/bash", "/usr/bin/env", "/usr/bin/base64", "/usr/bin/stty", BashProtocoloPrueba.SttyGPrueba);

            // Act
            ConstructorComando.EscribirComando(comando, Guid.NewGuid(), Guid.NewGuid(), envio, new IdentidadShell(int.MaxValue, int.MaxValue, Guid.NewGuid()), rutas, _directorio);

            // Assert
            int maxima = Encoding.UTF8.GetString(envio.WrittenSpan).Split('\n').Max(Encoding.UTF8.GetByteCount);
            _ = maxima.Should().BeLessThan(4095);
        }

        // Si aun así una línea de la carga llegara cortada (perdiendo su final), no se ejecuta nada del comando: la longitud no
        // cuadra y E no imprime nada.
        [Theory]
        [InlineData(0, 1)]
        [InlineData(0, 2)]
        [InlineData(0, 1000)]
        [InlineData(1, 1)]
        [InlineData(1, 4)]
        [InlineData(1, 1001)]
        [InlineData(2, 1)]
        [InlineData(2, 33)]
        public async Task LineaDeLaCargaTruncada_NoSeEjecutaNadaDelComando(int indiceLinea, int perdidos)
        {
            // Arrange: al menos tres líneas de carga; la primera línea del comando deja el efecto.
            await AbrirAsync();
            string testigo = Testigo("truncada");
            _ = ComandoCambiado($"touch {testigo}\n: '{new string('x', ConstructorComando.Base64PorLineaCarga * 2)}'\necho HECHO", lineas =>
            {
                List<int> carga = LineasCarga(lineas);
                _ = carga.Should().HaveCountGreaterThanOrEqualTo(3);
                string linea = lineas[carga[indiceLinea]];
                lineas[carga[indiceLinea]] = linea[..Math.Max(35, linea.Length - perdidos)];
                return lineas;
            });
            Teclear("echo DESPUES\n");

            // Act
            (string salida, _codigoSalidaBash) = await Bash.TerminarAsync(_entrada.WrittenMemory, isConCentinela: true, Limite);

            // Assert
            _ = File.Exists(testigo).Should().BeFalse(Bash.Errores);
            _ = salida.Should().NotContain("HECHO").And.NotContain("DESPUES", "lo que sigue lo descarta la cola");
            _ = BashProtocoloPrueba.Analizar(salida, _ids)[0].Inicio.Should().BeNull();
            _ = BashProtocoloPrueba.Analizar(salida, _ids)[0].Recuento.Should().Be(1, "solo cuenta lo tecleado: las líneas '#<nonce>' del envío que E no leyó no son entrada del usuario");
        }

        // Una función 'eval' que ejecuta lo que recibe en un subshell: V no es hijo directo del shell de la sesión, da 992 y el
        // comando no corre (en un subshell, su 'cd' o su 'export' no quedarían y se daría por hecho).
        [Fact]
        public async Task EvalEnUnSubshell_NoSeEjecutaYDa992()
        {
            // Arrange
            await AbrirAsync();
            _ = Comando("eval() { ( builtin eval \"$@\" ); }");
            _ = Comando($"touch {Testigo("subshell")}");

            // Act
            EnvioBash[] envios = await EjecutarAsync();

            // Assert
            _ = envios[1].Inicio.Should().Be(MarcadorFin.CodigoEvalNoFiable);
            _ = File.Exists(Testigo("subshell")).Should().BeFalse();
        }

        // La carga llega con la longitud esperada pero su final no es el del envío: otro lector se comió caracteres y llegó
        // otro texto en su lugar. Lo decodificado no termina en el nonce del envío y E no imprime nada: no se ejecuta.
        [Theory]
        [InlineData("__ns_rc=997;")]
        [InlineData("AAAAAAAAAAAA")]
        public async Task CargaConLaLongitudEsperadaYOtroFinal_NoSeEjecuta(string final)
        {
            // Arrange
            await AbrirAsync();
            string testigo = Testigo("cambiado");
            _ = Comando("true");
            _ = ComandoCambiado($"touch {testigo}; : '{new string('x', ConstructorComando.Base64PorLineaCarga + 600)}'; echo HECHO", lineas =>
            {
                int ultima = LineasCarga(lineas)[^1];
                string linea = lineas[ultima];
                lineas[ultima] = string.Concat(linea.AsSpan(0, linea.Length - final.Length), final);
                return lineas;
            });
            _ = Comando("echo B");

            // Act
            EnvioBash[] envios = await EjecutarAsync();

            // Assert
            _ = File.Exists(testigo).Should().BeFalse();
            _ = envios.Select(m => m.Inicio).Should().Equal(0, null, 0);
            _ = envios[1].Salida.Should().BeEmpty();
            _ = envios[2].Salida.Should().Be("B\n");
        }

        // Una función o un alias 'printf', 'base64' o 'unset' del usuario no cambia la carga ni las marcas: E, V y T son
        // procesos limpios y el shell de la sesión no los usa. Una función 'eval' sí lo alcanza ("eval" entre comillas no evita
        // las funciones): no ejecuta lo que imprime E, V no corre y no hay marca de inicio (no se ejecuta: fallo cerrado,
        // medido en la matriz).
        [Theory]
        [InlineData("printf() { builtin printf \"$@\"; builtin printf 'QUJD'; }", true)]
        [InlineData("printf() { :; }", true)]
        [InlineData("alias printf=:", true)]
        [InlineData("base64() { :; }", true)]
        [InlineData("alias base64=:", true)]
        [InlineData("unset() { :; }", true)]
        [InlineData("alias eval=:", true)]
        [InlineData("eval() { :; }", false)]
        public async Task OrdenesDelUsuario_NoCambianLaCargaNiLasMarcas(string redefinicion, bool isEjecutado)
        {
            // Arrange
            await AbrirAsync();
            string testigo = Testigo("printf");
            _ = Comando("shopt -s expand_aliases");
            _ = Comando(redefinicion);
            _ = Comando($"touch {testigo}; (exit 5)");

            // Act (cada envío da su marcador: Analizar lo comprueba)
            EnvioBash[] envios = await EjecutarAsync();

            // Assert
            _ = File.Exists(testigo).Should().Be(isEjecutado);
            _ = envios[2].Inicio.Should().Be(isEjecutado ? 0 : null);
            if (isEjecutado)
                _ = envios[2].Final.Should().Be(5);
        }

        // Con el shell en un locale multibyte heredado (zh_CN.GBK), un comando que acaba en un carácter cuyo último byte UTF-8
        // es byte inicial en GBK ('€' = E2 82 AC) se ejecuta tal cual: E decodifica con LC_ALL=C y el shell de la sesión lo
        // evalúa entre comillas simples (0x27 no es byte de cola en GBK). Con 24 envíos, la probabilidad de que ningún nonce
        // empiece por a–f es (10/16)^24, menos de 1 entre 10 000.
        [FactLocaleGbk]
        public async Task LocaleGbk_ComandoQueAcabaEnUnCaracterMultibyte_SeEjecutaTalCual()
        {
            // Arrange
            const int Envios = 24;
            string locales = Directory.CreateDirectory(Path.Combine(_directorio, "loc")).FullName;
            using (Process localedef = Process.Start(new ProcessStartInfo("localedef", ["-i", "zh_CN", "-f", "GBK", Path.Combine(locales, "zh_CN.GBK")]) { UseShellExecute = false })!)
                await localedef.WaitForExitAsync().WaitAsync(Limite);
            await AbrirAsync(new Dictionary<string, string> { ["LOCPATH"] = locales, ["LC_ALL"] = "zh_CN.GBK" });
            _ = Comando("__ns_l='€'; echo \"${#__ns_l}\"");
            for (int k = 0; k < Envios; k++)
                _ = Comando($"touch {Testigo($"gbk{k}")}; echo x€");

            // Act
            EnvioBash[] envios = await EjecutarAsync();

            // Assert
            _ = envios[0].Salida.Should().Be("2\n", "en GBK '€' (E2 82 AC) son dos caracteres: el locale está activo");
            _ = envios.Should().AllSatisfy(m => (m.Inicio, m.Final).Should().Be((0, 0)));
            _ = envios.Skip(1).Select(m => m.Salida).Should().AllBe("x€\n");
            _ = Enumerable.Range(0, Envios).Should().AllSatisfy(k => File.Exists(Testigo($"gbk{k}")).Should().BeTrue());
        }

        // El directorio de trabajo no vive en el shell: una __NS_CWD de solo lectura o el builtin 'export' desactivado
        // no impiden que el comando corra en el directorio que manda native_ssh (E entra en él, V lo comprueba), también con la
        // vuelta a $HOME. Antes, el prefijo que exportaba __NS_CWD fallaba y el comando no se ejecutaba (996). Con 'set -e' del
        // usuario, un comando que falla cierra el shell después, como siempre.
        [Theory]
        [InlineData("readonly __NS_CWD", true)]
        [InlineData("readonly __NS_CWD", false)]
        [InlineData("enable -n export", true)]
        [InlineData("enable -n export", false)]
        [InlineData("set -e; readonly __NS_CWD", true)]
        [InlineData("set -e; readonly __NS_CWD", false)]
        public async Task NsCwdBloqueadaOExportDesactivado_ElComandoCorreEnElDirectorio(string bloqueo, bool isAOtroDirectorio)
        {
            // Arrange
            await AbrirAsync();
            string anterior = Directory.CreateDirectory(Testigo("anterior")).FullName;
            string nuevo = Directory.CreateDirectory(Testigo("nuevo")).FullName;
            _ = Comando("exec 2>&1");
            _ = Comando($"export __NS_CWD={anterior}; {bloqueo}");
            _ = ComandoEn($"pwd -P > {Testigo("ejecutado")}; (exit 3)", isAOtroDirectorio ? nuevo : _directorio);
            _ = ComandoEn($"pwd > {Testigo("pwd")}", anterior);

            bool isSetE = bloqueo.StartsWith("set -e", StringComparison.Ordinal);

            // Act
            EnvioBash[] envios = await EjecutarAsync();

            // Assert
            _ = envios.Take(3).Select(m => m.Inicio).Should().Equal(0, 0, 0);
            _ = (await File.ReadAllTextAsync(Testigo("ejecutado"))).Should().Be($"{(isAOtroDirectorio ? nuevo : _directorio)}\n");
            if (isSetE)
            {
                // Con 'set -e', '(exit 3)' cierra el shell, como en ssh_exec sin native_ssh de por medio: no se ejecuta nada más.
                _ = File.Exists(Testigo("pwd")).Should().BeFalse();
                _ = _codigoSalidaBash.Should().NotBe(0);
            }
            else
            {
                _ = envios[2].Final.Should().Be(3);
                _ = (await File.ReadAllTextAsync(Testigo("pwd"))).Should().Be($"{anterior}\n", "el comando siguiente corre en el directorio que manda native_ssh");
            }
        }

        // Un comando que tiene que correr en otro directorio que el del shell: E entra en él, el comando corre allí y su
        // código es el suyo, también con una ruta con comillas, espacios y un salto de línea, y con la vuelta a $HOME.
        [Theory]
        [InlineData("nuevo")]
        [InlineData("con 'comillas'\ny salto")]
        [InlineData(null)]
        public async Task OtroDirectorio_ElComandoCorreEnElDirectorio(string? nombre)
        {
            // Arrange
            await AbrirAsync();
            string? nuevo = nombre is null ? null : Directory.CreateDirectory(Testigo(nombre)).FullName;
            _ = Comando($"cd /; export __NS_CWD={_directorio}");
            _ = ComandoEn($"printf '%s' \"$PWD\" > {Testigo("pwd")}; (exit 3)", nuevo ?? _directorio);

            // Act
            EnvioBash[] envios = await EjecutarAsync();

            // Assert
            _ = envios.Select(m => (m.Inicio, m.Final)).Should().Equal((0, 0), (0, 3));
            _ = (await File.ReadAllTextAsync(Testigo("pwd"))).Should().Be(nuevo ?? _directorio);
        }

        // Lo mismo en un locale multibyte heredado (zh_CN.GBK), con un directorio y un comando que acaban en '€'.
        [FactLocaleGbk]
        public async Task LocaleGbk_DirectorioMultibyte_ElComandoCorreEnElDirectorio()
        {
            // Arrange
            const int Envios = 24;
            string locales = Directory.CreateDirectory(Path.Combine(_directorio, "loc")).FullName;
            using (Process localedef = Process.Start(new ProcessStartInfo("localedef", ["-i", "zh_CN", "-f", "GBK", Path.Combine(locales, "zh_CN.GBK")]) { UseShellExecute = false })!)
                await localedef.WaitForExitAsync().WaitAsync(Limite);
            await AbrirAsync(new Dictionary<string, string> { ["LOCPATH"] = locales, ["LC_ALL"] = "zh_CN.GBK" });
            string nuevo = Directory.CreateDirectory(Testigo("d€")).FullName;
            for (int k = 0; k < Envios; k++)
            {
                _ = Comando($"export __NS_CWD={_directorio}");
                _ = ComandoEn($"touch gbk{k}; echo x€", nuevo);
            }

            // Act
            EnvioBash[] envios = await EjecutarAsync();

            // Assert
            _ = envios.Should().AllSatisfy(m => (m.Inicio, m.Final).Should().Be((0, 0)));
            _ = envios.Where((_, i) => i % 2 == 1).Select(m => m.Salida).Should().AllBe("x€\n");
            _ = Enumerable.Range(0, Envios).Should().AllSatisfy(k => File.Exists(Path.Combine(nuevo, $"gbk{k}")).Should().BeTrue());
        }

        // El directorio en que tienen que correr los comandos desaparece, o deja de poder atravesarse, entre un comando y el
        // siguiente: el siguiente no se ejecuta y su marca de inicio dice cuál de las dos (995 o 994); uno libre sí, y con el
        // directorio de nuevo en su sitio todo vuelve a correr allí. Con 'set -e' del usuario, la marca llega igual y después el
        // shell se cierra sin ejecutar nada (fallo cerrado).
        [Theory]
        [InlineData("rmdir", MarcadorFin.CodigoDirectorioInexistente, false)]
        [InlineData("chmod 000", MarcadorFin.CodigoDirectorioSinPaso, false)]
        [InlineData("rmdir", MarcadorFin.CodigoDirectorioInexistente, true)]
        public async Task DirectorioDeTrabajoPerdido_ElComandoNoSeEjecutaYElLibreSi(string quitar, int codigo, bool isSetE)
        {
            // Arrange
            await AbrirAsync();
            string directorio = Directory.CreateDirectory(Testigo("trabajo")).FullName;
            _ = ComandoEn(isSetE ? "set -e" : "true", directorio);
            _ = ComandoEn($"{quitar} {directorio}", directorio);
            _ = ComandoEn($"touch {Testigo("ejecutado")}", directorio);
            _ = ComandoLibre($"touch {Testigo("libre")}");
            _ = ComandoLibre($"{(quitar == "rmdir" ? "mkdir" : "chmod 700")} {directorio}");
            _ = ComandoEn("pwd > pwd", directorio);

            // Act
            EnvioBash[] envios = await EjecutarAsync();

            // Assert
            _ = File.Exists(Testigo("ejecutado")).Should().BeFalse("no se ejecutó, en ningún directorio");
            if (isSetE)
            {
                // Con 'set -e', V sale con 1 tras su marca y bash cierra el shell (fallo cerrado): nada más se ejecuta.
                _ = envios.Select(m => m.Inicio).Should().Equal(0, 0, codigo, null, null, null);
                _ = envios[2].Final.Should().BeNull();
                _ = File.Exists(Testigo("libre")).Should().BeFalse();
                return;
            }

            _ = envios.Select(m => m.Inicio).Should().Equal(0, 0, codigo, 0, 0, 0);
            _ = File.Exists(Testigo("libre")).Should().BeTrue();
            _ = (await File.ReadAllTextAsync(Path.Combine(directorio, "pwd"))).Should().Be($"{directorio}\n");
        }

        // Con el directorio en su sitio, la entrada en él antes de cada comando no cambia OLDPWD: un 'cd -' va adonde terminó el
        // comando anterior, como antes.
        [Fact]
        public async Task DirectorioDeTrabajo_LaEntradaConservaOldpwd()
        {
            // Arrange
            await AbrirAsync();
            string directorio = Directory.CreateDirectory(Testigo("trabajo")).FullName;
            string otro = Directory.CreateDirectory(Testigo("otro")).FullName;
            _ = ComandoEn($"cd {otro}", directorio);
            _ = ComandoEn($"printf '%s' \"$OLDPWD\" > {Testigo("oldpwd")}", directorio);

            // Act
            EnvioBash[] envios = await EjecutarAsync();

            // Assert
            _ = envios.Should().AllSatisfy(m => (m.Inicio, m.Final).Should().Be((0, 0)));
            _ = (await File.ReadAllTextAsync(Testigo("oldpwd"))).Should().Be(otro);
        }

        // 'enable -n eval': "eval" no se encuentra, no se ejecuta nada de lo que imprime E y no hay marca de inicio: el envío
        // siguiente no se ejecuta.
        [Fact]
        public async Task EvalDesactivado_ElSiguienteNoSeEjecutaNiDaMarcaDeInicio()
        {
            // Arrange
            await AbrirAsync();
            // El aviso de bash al no encontrar 'eval' va a /dev/null (la salida de errores del bash de la prueba es la de la
            // cola, que no escribe nada).
            _ = ComandoEn("exec 2>/dev/null; enable -n eval", _directorio);
            _ = ComandoEn($"touch {Testigo("eval")}", _directorio);

            // Act
            EnvioBash[] envios = await EjecutarAsync();

            // Assert
            _ = envios.Select(m => m.Inicio).Should().Equal(0, null);
            _ = File.Exists(Testigo("eval")).Should().BeFalse();
        }

        // 'enable -n cd' con un 'cd' externo (como el /usr/bin/cd de la familia Red Hat: 'builtin cd' en otro proceso, sale con 0
        // sin mover el shell): el comando que tiene que correr en otro directorio no se ejecuta y su marca de inicio lleva
        // CodigoFueraDelDirectorio (993).
        [Fact]
        [System.Runtime.Versioning.SupportedOSPlatform("linux")]
        public async Task CdDesactivadoConExterno_ElComandoDeOtroDirectorioNoSeEjecutaYDa993()
        {
            // Arrange
            await AbrirAsync();
            string externos = Directory.CreateDirectory(Testigo("externos")).FullName;
            File.WriteAllText(Path.Combine(externos, "cd"), "#!/bin/sh\nbuiltin cd \"$@\"\n");
            ArchivoEjecutable.Reinstalar(Path.Combine(externos, "cd"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string otro = Directory.CreateDirectory(Testigo("otro")).FullName;
            _ = ComandoEn($"PATH={externos}:$PATH; enable -n cd", _directorio);
            _ = ComandoEn("touch testigo_993", otro);

            // Act
            EnvioBash[] envios = await EjecutarAsync();

            // Assert
            _ = envios.Select(m => m.Inicio).Should().Equal(0, MarcadorFin.CodigoFueraDelDirectorio);
            _ = File.Exists(Path.Combine(otro, "testigo_993")).Should().BeFalse();
            _ = File.Exists(Path.Combine(_directorio, "testigo_993")).Should().BeFalse();
        }

        // 'enable -n builtin' con un 'builtin' externo (como el /usr/bin/builtin de la familia Red Hat: la orden en otro proceso,
        // que sale con 0 sin mover el shell): "builtin" "cd" no mueve el shell y sale con 0; un proceso limpio comprueba que el
        // shell no está en el directorio y "command" "cd" lo mueve. El comando corre en su directorio.
        [Fact]
        [System.Runtime.Versioning.SupportedOSPlatform("linux")]
        public async Task BuiltinDesactivadoConExterno_ElComandoCorreEnSuDirectorio()
        {
            // Arrange
            await AbrirAsync();
            string externos = Directory.CreateDirectory(Testigo("externos")).FullName;
            File.WriteAllText(Path.Combine(externos, "builtin"), "#!/bin/sh\nbuiltin \"$@\"\n");
            ArchivoEjecutable.Reinstalar(Path.Combine(externos, "builtin"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string otro = Directory.CreateDirectory(Testigo("otro")).FullName;
            _ = ComandoEn($"PATH={externos}:$PATH; enable -n builtin", _directorio);
            _ = ComandoEn("touch testigo_builtin", otro);

            // Act
            EnvioBash[] envios = await EjecutarAsync();

            // Assert
            _ = envios.Select(m => m.Inicio).Should().Equal(0, 0);
            _ = File.Exists(Path.Combine(otro, "testigo_builtin")).Should().BeTrue();
        }

        // Sin centinela (la entrada se acaba: un terminal colgado da EOF sin fin) la cola sale con 98 tras 1000 lecturas
        // fallidas seguidas y mata el shell (SIGKILL): nunca vuelve a leer órdenes. Lo tecleado no se ejecuta.
        [Fact]
        public async Task SinCentinela_LaEsperaTerminaElShellEnElEof()
        {
            // Arrange
            await AbrirAsync();
            _ = Comando("echo A");
            Teclear($"touch {Testigo("eof")}\n");

            // Act
            Stopwatch reloj = Stopwatch.StartNew();
            (string salida, _codigoSalidaBash) = await Bash.TerminarAsync(_entrada.WrittenMemory, isConCentinela: false, Limite);
            EnvioBash[] envios = BashProtocoloPrueba.Analizar(salida, _ids);

            // Assert
            _ = envios[0].Salida.Should().Be("A\n");
            _ = envios[0].Recuento.Should().BeNull("la cola no llegó a ver el centinela");
            _ = reloj.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30));
            _ = _codigoSalidaBash.Should().Be(128 + 9, "lo mata la cola con SIGKILL");
            _ = File.Exists(Testigo("eof")).Should().BeFalse();
        }

        // Lo mismo con 'kill' y 'exit' sustituidos por funciones de un comando anterior: la cola mata el shell con el 'kill' de
        // su propio bash limpio (antes lo hacía otro proceso limpio, K; si la cola solo saliera con 98, el cierre del propio
        // shell no podría nada y el shell seguiría leyendo).
        [Fact]
        public async Task SinCentinela_ConKillYExitSustituidos_LaColaMataElShell()
        {
            // Arrange
            await AbrirAsync();
            _ = Comando("kill() { :; }; exit() { :; }; echo A");
            Teclear($"touch {Testigo("eof")}\n");

            // Act
            (string salida, _codigoSalidaBash) = await Bash.TerminarAsync(_entrada.WrittenMemory, isConCentinela: false, Limite);
            EnvioBash[] envios = BashProtocoloPrueba.Analizar(salida, _ids);

            // Assert
            _ = envios[0].Salida.Should().Be("A\n");
            _ = _codigoSalidaBash.Should().Be(128 + 9, "lo mata la cola con SIGKILL");
            _ = File.Exists(Testigo("eof")).Should().BeFalse();
        }
    }

    // Solo donde se puede compilar el locale zh_CN.GBK (localedef y las fuentes de glibc de zh_CN y GBK).
    public sealed class FactLocaleGbkAttribute : FactAttribute
    {
        private static readonly string? Omision = CalcularOmision();

        public override string? Skip
        {
            get => base.Skip ?? Omision;
            set => base.Skip = value;
        }

        private static string? CalcularOmision()
        {
            bool hasLocaledef = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(':').Any(d => File.Exists(Path.Combine(d, "localedef")));
            bool hasFuentes = File.Exists("/usr/share/i18n/locales/zh_CN") && (File.Exists("/usr/share/i18n/charmaps/GBK.gz") || File.Exists("/usr/share/i18n/charmaps/GBK"));
            return hasLocaledef && hasFuentes ? null : "Sin localedef o sin las fuentes de zh_CN y GBK en /usr/share/i18n: no se puede compilar zh_CN.GBK.";
        }
    }
}
