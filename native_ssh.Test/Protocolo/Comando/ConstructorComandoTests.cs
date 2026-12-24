using FluentAssertions;
using System.Buffers;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using NativeSsh.Protocolo.Comando;

namespace NativeSsh.Test.Protocolo.Comando
{
    // Estructura de las líneas del protocolo. Lo que hacen (esperar el centinela, contar y descartar lo tecleado, la red del
    // prompt, la marca de inicio) se prueba por comportamiento con un bash real en ColaCentinelaBashTests y por un terminal
    // real en las pruebas de integración (MatrizColaTests, EntradaPorAdelantadoTests).
    public partial class ConstructorComandoTests
    {
        private static readonly Guid Id = Guid.Parse("0123456789abcdef0123456789abcdef");
        private static readonly Guid Testigo = Guid.Parse("fedcba9876543210fedcba9876543210");
        private static readonly Guid Centinela = Guid.Parse("00112233445566778899aabbccddeeff");
        private static readonly IdentidadShell Identidad = new(123456, 789, Testigo);
        private static readonly RutasShell Rutas = new("/usr/bin/bash", "/usr/bin/env", "/usr/bin/base64", "/usr/bin/stty", "500:5:bf:8a3b:3:1c:7f:15:4:0:1:0:11:13:1a:0:12:f:17:16:0:0:0");

        [GeneratedRegex("\n#([0-9a-f]{32}):")]
        private static partial Regex LineaCarga();

        [GeneratedRegex("'(?:[^']|'\\\\'')*'")]
        private static partial Regex EntreComillas();

        [GeneratedRegex("\"(/[./]*usr[./]*bin[./]*env)\"")]
        private static partial Regex RutaEnv();

        [GeneratedRegex("/(\\./|/)+")]
        private static partial Regex Grafia();

        [GeneratedRegex("read [^;]*")]
        private static partial Regex Read();

        [GeneratedRegex(@"command base64(?! 2>/dev/null \| command tr -d '\\n' 2>/dev/null;)")]
        private static partial Regex Base64SinCallar();

        [GeneratedRegex(@"command base64 2>/dev/null \| command tr -d '\\n' 2>/dev/null;")]
        private static partial Regex TuberiaCallada();

        [GeneratedRegex(@"command tr(?! -d '\\n' 2>/dev/null;)")]
        private static partial Regex TrSinCallar();

        [GeneratedRegex(" -[a-z]*[ndst]")]
        private static partial Regex OpcionRead();

        private static string LineaCentinela => $"#{Centinela:N}\n";

        // Delante de todo envío tras la apertura (comando y recuperación): un salto, el centinela de la cola y el de la red.
        private static string Prefijo => $"\n{LineaCentinela}##{Centinela:N}\n\"trap\" - DEBUG; ";

        private static string Componer(Action<ArrayBufferWriter<byte>> accion)
        {
            ArrayBufferWriter<byte> escritor = new();
            accion(escritor);
            return Encoding.UTF8.GetString(escritor.WrittenSpan);
        }

        private static string Comando(string comando, string? esperado = "/srv", ScriptHerramienta? herramienta = null) =>
            Componer(w => ConstructorComando.EscribirComando(comando, Id, Centinela, w, Identidad, Rutas, esperado, herramienta, new EntornoHerramienta("/usr/bin:/bin", "/home/ana")));

        // El nonce de un envío: el de su primera línea de carga ('#<nonce>:').
        private static string Nonce(string envio)
        {
            Match linea = LineaCarga().Match(envio);
            _ = linea.Success.Should().BeTrue();
            return linea.Groups[1].Value;
        }

        // La carga de E: las líneas '#<nonce>:<base64>' juntas y decodificadas.
        private static string Carga(string envio)
        {
            string nonce = Nonce(envio);
            string base64 = string.Concat(envio.Split('\n').Where(l => l.StartsWith($"#{nonce}:", StringComparison.Ordinal)).Select(l => l[34..]));
            return Encoding.UTF8.GetString(Convert.FromBase64String(base64));
        }

        [Theory]
        [InlineData("echo hola")]
        [InlineData("cat <<'EOF'\nñandú ✓ \"x\" 'y' $HOME #no\nEOF")]
        [InlineData("a=1; b=2; echo \"$a$b\" | command tr -d '\\n'")]
        public void Comando_LaCargaLlevaElDirectorioYElComandoEntreElNonce(string comando)
        {
            // Act
            string envio = Comando(comando);
            string nonce = Nonce(envio);
            string carga = Carga(envio);

            // Assert: '<directorio>\n<nonce>\n<texto>\n<nonce>', y el comando entre comillas simples detrás de "eval".
            _ = carga.Should().StartWith($"/srv\n{nonce}\n").And.EndWith($"\n{nonce}");
            _ = carga.Should().EndWith($" && \"eval\" '{comando.Replace("'", "'\\''", StringComparison.Ordinal)}'\n{nonce}", "el eval del comando va al final de la lista: con 'set -e' su fallo cierra el shell, como siempre");
            _ = envio.Should().Contain($"\n#{nonce}.\n#{nonce}/{Convert.ToBase64String(Encoding.UTF8.GetBytes("/srv"))}\n", "el directorio llega a V por su entrada, en una línea propia tras la carga, nunca en sus argumentos");
        }

        // Nada del comando va en claro en el envío ni en los argumentos de un proceso: solo en la carga, en base64, que E lee del
        // terminal.
        [Fact]
        public void Comando_ElTextoSoloVaEnLaCargaEnBase64()
        {
            // Act
            string envio = Comando("echo SECRETO_EN_CLARO");

            // Assert
            _ = envio.Should().NotContain("SECRETO_EN_CLARO");
            string principal = envio.Split('\n')[3];
            _ = principal.Should().NotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes("echo SECRETO")), "la carga no va en la línea que lanza E");
        }

        // Con el directorio más largo que admite native_ssh y un comando largo, ninguna línea pasa de 4095 bytes (una línea del
        // terminal en modo canónico): las de la carga son de Base64PorLineaCarga caracteres.
        [Fact]
        public void ComandoLargoConElDirectorioMasLargo_LineasPorDebajoDelLimiteDelTty()
        {
            // Arrange
            string directorio = "/" + new string('ñ', (NativeSsh.Sesion.Shell.SesionShell.MaxBytesDirectorioTrabajo - 1) / 2);
            string comando = string.Concat(Enumerable.Repeat("echo 'línea de prueba con texto'; ", 400));

            // Act
            string envio = Comando(comando, directorio, new ScriptHerramienta(comando, Encoding.UTF8.GetBytes(comando), Encoding.ASCII.GetBytes(Convert.ToBase64String(new byte[20000])), isSudo: false));

            // Assert
            _ = envio.Split('\n').Should().OnlyContain(l => Encoding.UTF8.GetByteCount(l) <= 4095);
            _ = Carga(envio).Should().StartWith(directorio + "\n");
        }

        // El envío: el prefijo (salto, centinela de la cola y de la red, la trampa DEBUG fuera), la línea que evalúa lo que da E
        // (en una herramienta, con '&& (( 1 ))' detrás) y la cola, y la carga y las líneas del lanzador (el script, sin
        // argumentos, y los datos) con el nonce.
        [Fact]
        public void Comando_Estructura()
        {
            // Act
            string envio = Comando("ls", herramienta: new ScriptHerramienta("ls", [], "AQID"u8.ToArray(), isSudo: false));
            string nonce = Nonce(envio);
            string[] lineas = envio.Split('\n');

            // Assert
            _ = envio.Should().StartWith(Prefijo + "\"eval\" \"$(");
            _ = lineas[3].Should().Contain("\"$$\" \"$PPID\" \"${__NS_TESTIGO-}\" >&3 ) 3>&1 >/dev/null )\" && (( 1 )); ( ");
            _ = lineas[4].Should().StartWith($"#{nonce}:");
            _ = lineas.Should().ContainInOrder($"#{nonce}.", $"#{nonce}/L3Nydg==", $"#{nonce}%bHM=", $"#{nonce}=AQID", $"#{nonce}!");
            _ = envio.Should().EndWith($"#{nonce}!\n");
        }

        // El shell del usuario solo ejecuta órdenes entre comillas y rutas absolutas: ninguna variable del protocolo (__ns_*)
        // en el envío ni en la recuperación, ni las órdenes 'command' o 'builtin' (que un alias o una función pueden cambiar).
        [Fact]
        public void ComandoYRecuperacion_SinVariablesNiOrdenesDelShellDelUsuario()
        {
            // Act
            string[] textos = [Comando("ls", "/otro").Split('\n')[3], Componer(w => ConstructorComando.EscribirRecuperacion(Id, Centinela, w, Identidad, Rutas))];

            // Assert: fuera de las comillas simples de los scripts de los procesos limpios.
            foreach (string texto in textos)
            {
                string fuera = EntreComillas().Replace(texto, "''");
                _ = fuera.Should().NotContain("__ns_").And.NotContain("command ").And.NotContain("builtin ");
            }
        }

        // Cada aparición de una ruta del protocolo lleva otra grafía ('/./' y '//' al azar): una función con la ruta exacta
        // ('function /usr/bin/env {…}') no coincide con ninguna. En la línea principal, las justas: la de E y la de T (el 'cd'
        // va en la carga), para que quepa con un bash en una ruta larga (LineaMasLarga).
        [Fact]
        public void Comando_CadaRutaConOtraGrafia()
        {
            // Act
            string envio = Comando("ls");
            string[] env = [.. RutaEnv().Matches(envio).Select(m => m.Groups[1].Value)];

            // Assert
            _ = env.Should().HaveCount(2).And.OnlyHaveUniqueItems();
            _ = env.Should().OnlyContain(r => Grafia().Replace(r, "/") == "/usr/bin/env");
        }

        // Ningún 'read' de la cola (T) ni de la red (G) lleva -n, -d, -s ni -t: cambiarían el modo del terminal o cortarían una
        // línea.
        [Fact]
        public void ColaYRed_ReadSinOpcionesQueCambienElTerminal()
        {
            // Act
            string[] textos = [Componer(w => ConstructorComando.EscribirRecuperacion(Id, Centinela, w, Identidad, Rutas)), ConstructorComando.TextoRed(Centinela, Id, Identidad, Rutas)];

            // Assert
            foreach (string texto in textos)
                _ = Read().Matches(texto).Select(m => m.Value).Should().OnlyContain(r => !OpcionRead().IsMatch(r));
        }

        // Todo envío salvo la inicialización (la lee el shell de login, que puede no ser bash) empieza por la línea centinela
        // del canal. El de comando lleva un salto delante, y el de recuperación, otra línea centinela en su lugar (un programa de la orden
        // que siga vivo no recibe un Enter); los dos, además, el centinela de la red. La sincronización lleva dos (la de la copia de la
        // inicialización que bash pueda tener en su búfer).
        [Fact]
        public void TodoEnvioSalvoLaInicializacion_EmpiezaPorLaLineaCentinela()
        {
            // Act
            string sincronizacion = Componer(w => ConstructorComando.EscribirSincronizacion(Id, Centinela, w));
            string captura = Componer(w => ConstructorComando.EscribirCapturaPath(Id, Testigo, Centinela, w, "/srv"));
            string rutas = Componer(w => ConstructorComando.EscribirRutas(Id, Centinela, w, RutasShell.CandidatasSudo));
            string red = Componer(w => ConstructorComando.EscribirRed(Id, Centinela, w, Identidad, Rutas, ConstructorComando.TextoRed(Centinela, Id, Identidad, Rutas)));
            string comando = Comando("ls");
            string recuperacion = Componer(w => ConstructorComando.EscribirRecuperacion(Id, Centinela, w, Identidad, Rutas));

            // Assert
            _ = sincronizacion.Should().StartWith(LineaCentinela + LineaCentinela);
            _ = captura.Should().StartWith(LineaCentinela);
            _ = rutas.Should().StartWith(LineaCentinela);
            _ = red.Should().StartWith(LineaCentinela);
            _ = comando.Should().StartWith(Prefijo);
            _ = recuperacion.Should().StartWith(LineaCentinela + Prefijo[1..]);
        }

        // La línea de inicialización consume una sola línea tras el marcador (siempre es una línea centinela) y es corta y de
        // longitud fija (sin el directorio de trabajo, que va en la captura): con un login lento con readline, sus dos copias y
        // el centinela del reenvío deben caber en una lectura del búfer de entrada de bash (unos 1024 bytes, medido con bash
        // 5.3 y con un relleno).
        [Fact]
        public void LineaDeInicializacion_ConsumeUnaSolaLineaYEsCorta()
        {
            // Act
            string linea = Componer(w => ConstructorComando.EscribirLineaInicializacion(Id, w));

            // Assert
            _ = linea.Should().EndWith($"stty -echo -onlcr -ixon; command printf '%s_%s_%d%s__\\n' '__NSX' '{Id:N}' \"${{__ns_rc-997}}\" \"${{__ns_n:+_$__ns_n}}\"; unset __ns_rc; command read -r __ns_d; unset __ns_d\n");
            _ = linea.Should().NotContain("__NS_CWD");
            // 602 con el +xv del set; 738 con el modo POSIX y 'unset -f command stty'; 764 con BASHOPTS en la marca de ese modo.
            // Medido con un relleno: el
            // login lento pasa hasta 1076 y se cuelga con 1156; por encima
            // de unos 1024, según dónde caiga el corte (con una línea más larga, ya con 1092).
            _ = ((2 * Encoding.UTF8.GetByteCount(linea)) + LineaCentinela.Length).Should().BeLessThan(800, "deja más de 200 bytes de margen hasta los 1024 medidos");
        }

        // La sincronización, como la inicialización: su marcador y una sola línea leída (la siguiente es siempre el centinela de
        // la captura).
        [Fact]
        public void Sincronizacion_MarcadorYUnaSolaLinea()
        {
            // Act
            string texto = Componer(w => ConstructorComando.EscribirSincronizacion(Id, Centinela, w));

            // Assert
            _ = texto.Should().Be($"{LineaCentinela}{LineaCentinela}command printf '%s_%s_%d__\\n' '__NSX' '{Id:N}' 0; command read -r __ns_d; unset __ns_d\n");
        }

        [Fact]
        public void CtrlC_VaSoloEnSuEscritura()
        {
            // Act
            string texto = Componer(ConstructorComando.EscribirCtrlC);

            // Assert
            _ = texto.Should().Be("\u0003");
        }

        [Fact]
        public void Recuperacion_ColaCon130YTerminaEnElCentinela()
        {
            // Act
            string texto = Componer(w => ConstructorComando.EscribirRecuperacion(Id, Centinela, w, Identidad, Rutas));

            // Assert
            _ = texto.Should().StartWith(LineaCentinela + Prefijo[1..] + "( \"");
            _ = texto.Should().Contain(" 130 \"$$\" \"$PPID\" \"${__NS_TESTIGO-}\" \"${BASHPID-}\" && (( 0 )) || (( $? == 97 )) ) || ( ");
            _ = texto.Should().EndWith($" #{Centinela:N}\n", "termina en el centinela: una cola que la lea fuera de sitio la reconoce y no la cuenta");
            _ = texto.Should().NotContain("\u0003");
            _ = texto.Count(c => c == '\n').Should().Be(4);
        }

        [Fact]
        public void Inicializacion_Estructura()
        {
            // Arrange
            string texto = Componer(w => ConstructorComando.EscribirInicializacion(Id, w));
            string linea = Componer(w => ConstructorComando.EscribirLineaInicializacion(Id, w));

            // Act & Assert
            _ = texto.Should().StartWith("\n unset HISTFILE savehist\n exec env -u ENV bash --noediting --norc --noprofile\nPS1=;", "el salto delante se lo come el asistente de zsh para usuarios nuevos");
            _ = texto.Should().EndWith(linea);
            _ = linea.Should().StartWith("PS1=");
            _ = linea.Should().Contain("stty -echo -onlcr -ixon");
            _ = linea.Should().Contain("set +o history +amxvk", "sin allexport, keyword, xtrace ni verbose aunque lleguen en SHELLOPTS");
            _ = linea.Should().Contain($"'{Id:N}'");
            _ = linea.Split('\n', StringSplitOptions.RemoveEmptyEntries).Should().ContainSingle();
        }

        // El resto de la preparación va en la captura: variables y mesg (o su equivalente sin mesg). Ni __NS_CWD ni un 'cd' del
        // shell: el directorio de trabajo no vive en él, E entra en el de native_ssh antes de cada comando. Los 'cd' de
        // la medida del $HOME van en subshells (no mueven el shell).
        [Fact]
        public void CapturaPath_PreparaElShellSinDirectorioDeTrabajoNiCd()
        {
            // Act
            string captura = Componer(w => ConstructorComando.EscribirCapturaPath(Id, Testigo, Centinela, w, "ana"));

            // Assert
            _ = captura.Should().StartWith($"{LineaCentinela}unset -f builtin declare eval exit kill readonly set trap unset; [[ $POSIXLY_CORRECT == __ns:* ]] && {{ [[ $POSIXLY_CORRECT == *:inherit_errexit* ]] || command shopt -u inherit_errexit 2>/dev/null || (( 1 )); [[ $POSIXLY_CORRECT == *:shift_verbose* ]] && unset POSIXLY_CORRECT && command shopt -s shift_verbose || unset POSIXLY_CORRECT; }}; __ns_rc=0; PS0=; command export TERM=dumb PAGER=cat GIT_PAGER=cat SYSTEMD_PAGER=cat MANPAGER=cat; {{ command mesg n || command chmod -- g-w \"$(command tty)\"; }} 2>/dev/null; command eval \"declare -r -a __NS_TESTIGO=(");
            _ = captura.Should().NotContain("__NS_CWD").And.NotContain("; command cd ").And.NotContain("; cd ");
            _ = captura.Split('\n', StringSplitOptions.RemoveEmptyEntries).Should().HaveCount(2, "el centinela y una sola línea");
        }

        // La captura: el testigo, la identidad, el PATH y el directorio de la cuenta, entre marcadores que no aparecen en el
        // texto; termina en su marcador, sin cola (lo siguiente es la línea de las rutas).
        [Fact]
        public void CapturaPath_CentinelaTestigoYPathEntreMarcadoresYSuMarcador()
        {
            // Act
            string texto = Componer(w => ConstructorComando.EscribirCapturaPath(Id, Testigo, Centinela, w));

            // Assert
            _ = texto.Should().Be($"{LineaCentinela}unset -f builtin declare eval exit kill readonly set trap unset; [[ $POSIXLY_CORRECT == __ns:* ]] && {{ [[ $POSIXLY_CORRECT == *:inherit_errexit* ]] || command shopt -u inherit_errexit 2>/dev/null || (( 1 )); [[ $POSIXLY_CORRECT == *:shift_verbose* ]] && unset POSIXLY_CORRECT && command shopt -s shift_verbose || unset POSIXLY_CORRECT; }}; __ns_rc=0; PS0=; command export TERM=dumb PAGER=cat GIT_PAGER=cat SYSTEMD_PAGER=cat MANPAGER=cat; {{ command mesg n || command chmod -- g-w \"$(command tty)\"; }} 2>/dev/null; command eval \"declare -r -a __NS_TESTIGO=('{Testigo:N}')\"; __ns_t=${{__NS_TESTIGO-x}}; __ns_t=${{__ns_t#'{Testigo:N}'}}; case ${{OSTYPE-}}:$(command uname -s 2>/dev/null) in msys*|cygwin*|*:MINGW*|*:MSYS*|*:CYGWIN*) __ns_t=WINDOWS;; esac; command printf '%s%s_%s_%d_%d__\\n' '__NSI' \"$__ns_t\" '{Id:N}' \"$$\" \"$PPID\"; command printf '%s_%s_\\n' '__NSP' '{Id:N}'; command printf '%s' \"$PATH\" | command base64 2>/dev/null | command tr -d '\\n' 2>/dev/null; command printf '\\n%s_%s_\\n' '__NSQ' '{Id:N}'; {ConstructorComando.ScriptHomeCuenta(Id, null)}command printf '%s_%s_%d__\\n' '__NSX' '{Id:N}' 0\n");
            _ = texto.Should().NotContain($"__NSP_{Id:N}").And.NotContain($"__NSQ_{Id:N}").And.NotContain($"__NSI_{Id:N}").And.NotContain($"__NSH_{Id:N}");
        }

        // Las rutas de los procesos limpios y el estado del terminal, en su propia línea tras la captura (con el centinela
        // delante), entre marcadores que no aparecen en el texto, y su marcador; cada candidata con otra grafía.
        [Fact]
        public void Rutas_EntreMarcadoresConSuMarcadorYGrafia()
        {
            // Act
            string texto = Componer(w => ConstructorComando.EscribirRutas(Id, Centinela, w, RutasShell.CandidatasSudo));

            // Assert
            _ = texto.Should().StartWith($"{LineaCentinela}set +o emacs +o vi; __ns_r=; [[ ${{BASH-}} == /* && ( ${{BASH-}} -ef /proc/$$/exe || ( ! -e /proc/$$/exe && -f ${{BASH-}} && -x ${{BASH-}} ) ) ]] && __ns_r=$BASH; ", "bash es el del propio shell, o sin /proc el ejecutable de $BASH");
            _ = texto.Should().Contain($"command printf '%s_%s_\\n%s\\n%s\\n%s\\n%s\\n%s\\n%s\\n%s\\n%s\\n%s_%s_\\n' '__NSE' '{Id:N}' \"$__ns_r\" \"$__ns_env\" \"$__ns_base64\" \"$__ns_stty\" \"$__ns_g\" \"$__ns_sudo\" \"$__ns_u\" \"$__ns_sudon\" '__NSF' '{Id:N}'; ");
            _ = texto.Should().Contain("__ns_u=$(\"$__ns_id\" -un 2>/dev/null)", "el usuario por la ruta medida de id").And.NotContain("'/usr/bin/sudo'", "sudo también va con grafía");
            _ = texto.Should().EndWith($"command printf '%s_%s_%d__\\n' '__NSX' '{Id:N}' 0\n");
            _ = texto.Should().NotContain($"__NSE_{Id:N}").And.NotContain($"__NSF_{Id:N}").And.NotContain("'/usr/bin/env'", "cada candidata va con grafía");
            _ = texto.Split('\n', StringSplitOptions.RemoveEmptyEntries).Should().HaveCount(2);
        }

        // Las tres tuberías de la captura (el PATH, el directorio de la cuenta y $HOME con '~usuario') escriben su base64 en el
        // terminal, entre sus marcadores, y corren en el bash de la sesión, con el entorno del perfil: un LD_PRELOAD que no
        // carga hace que el cargador dinámico de base64 y de tr escriba su error por el stderr, que es el mismo terminal, en
        // medio del base64 (la conexión se quedaba sin directorio de partida y los canales exec, sin el PATH del login). Los
        // dos programas de cada tubería callan su stderr; nada más de ellas va al terminal.
        [Theory]
        [InlineData(null)]
        [InlineData("usuario")]
        public void CapturaPath_LasTuberiasDeBase64CallanElStderrDeBase64YDeTr(string? usuario)
        {
            // Act
            string texto = Componer(w => ConstructorComando.EscribirCapturaPath(Id, Testigo, Centinela, w, usuario));

            // Assert
            _ = Base64SinCallar().Count(texto).Should().Be(0, texto);
            _ = TuberiaCallada().Count(texto).Should().Be(3, texto);
            _ = TrSinCallar().Count(texto).Should().Be(0, texto);
        }

        // La línea de captura, la de las rutas y la de la red con el directorio de trabajo más largo que admite native_ssh (y un usuario largo)
        // caben en una línea del terminal en modo canónico (4095 bytes): si no, el núcleo la corta y la apertura se cuelga.
        [Fact]
        public void CapturaYRed_ConElDirectorioMasLargo_CabenEnUnaLineaDelTerminal()
        {
            // Arrange
            string directorio = "/" + new string('ñ', (NativeSsh.Sesion.Shell.SesionShell.MaxBytesDirectorioTrabajo - 1) / 2);
            RutasShell larga = Rutas with { Bash = "/" + new string('b', 200) + "/bash" };

            // Act
            string captura = Componer(w => ConstructorComando.EscribirCapturaPath(Id, Testigo, Centinela, w, new string('u', 32))) + Componer(w => ConstructorComando.EscribirRutas(Id, Centinela, w, RutasShell.CandidatasSudo));
            string red = Componer(w => ConstructorComando.EscribirRed(Id, Centinela, w, new IdentidadShell(int.MaxValue, int.MaxValue, Testigo), larga, ConstructorComando.TextoRed(Centinela, Id, new IdentidadShell(int.MaxValue, int.MaxValue, Testigo), larga)));

            // Assert
            _ = captura.Split('\n').Concat(red.Split('\n')).Should().OnlyContain(l => Encoding.UTF8.GetByteCount(l) <= 4095);
        }

        // La red: PROMPT_COMMAND de solo lectura con el texto de G y la comprobación por un hijo limpio con las expansiones del
        // padre, que compara con ese mismo texto.
        [Fact]
        public void Red_PromptCommandDeSoloLecturaYSuComprobacion()
        {
            // Arrange
            string g = ConstructorComando.TextoRed(Centinela, Testigo, Identidad, Rutas);

            // Act
            string red = Componer(w => ConstructorComando.EscribirRed(Id, Centinela, w, Identidad, Rutas, g));

            // Assert
            string comillas = "'" + g.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
            // Un array de un elemento (bash no lo pasa a los hijos), de solo lectura; sin '${…@a}' (bash 4.4) en la
            // comprobación; G con la identidad del shell.
            _ = red.Should().StartWith($"{LineaCentinela}( PROMPT_COMMAND= ) 2>/dev/null && PROMPT_COMMAND=({comillas}); \"readonly\" PROMPT_COMMAND; ( ( __NS_TESTIGO= ) 2>/dev/null || ( PROMPT_COMMAND= ) 2>/dev/null || \"");
            _ = red.Should().Contain("\" NS_RO=1; POSIXLY_CORRECT=y; \"export\" __NS_TESTIGO PROMPT_COMMAND 2>/dev/null; \"", "con 'set -e' del perfil, lo que falla a propósito va en el primer subshell de la tubería");
            _ = red.Should().EndWith(" x \"$$\" \"$PPID\" \"${__NS_TESTIGO-}\" \"${#PROMPT_COMMAND[@]}\" \"${PROMPT_COMMAND-}\"\n").And.NotContain("@a}");
            // Delante de G, lo que vacía el prompt que dejó un comando.
            _ = g.Should().StartWith("( (( ${PS1:+1}${PS0:+1}0 )) && PS1= PS0= ) >/dev/null 2>&1 && PS1= PS0=; ( \"").And.EndWith(" \"$$\" \"$PPID\" \"${__NS_TESTIGO-}\" )").And.Contain($"__NSR '\\''{Testigo:N}'\\''");
        }

        // El script de una herramienta por el shell: el script, sus argumentos y sus datos (el base64 del contenido) van por
        // separado, y los dos últimos nunca en lo que evalúa el shell; Borrar los pone a cero. Que un texto del modelo
        // con las marcas del envoltorio de antes no se interpreta como un script de herramienta lo fija
        // EnvoltorioFueraDeBandaTests.ComandoDeSshExecConLasMarcas_SeEvaluaEnElShellTalCual.
        [Fact]
        public void ScriptHerramienta_SeparaElScriptDeSusArgumentosYSusDatos()
        {
            // Act
            ScriptHerramienta herramienta = ScriptHerramienta.Crear("echo hola", isSudo: true, "'/a b' 0", "hola"u8);

            // Assert
            _ = herramienta.Script.Should().Be("echo hola");
            _ = herramienta.IsSudo.Should().BeTrue();
            _ = Encoding.UTF8.GetString(herramienta.Argumentos).Should().Be("'/a b' 0");
            _ = Encoding.ASCII.GetString(herramienta.Datos).Should().Be("aG9sYQ==");
            herramienta.Borrar();
            _ = herramienta.Datos.Should().OnlyContain(b => b == 0);
            _ = herramienta.Argumentos.Should().OnlyContain(b => b == 0);
        }
    }
}
