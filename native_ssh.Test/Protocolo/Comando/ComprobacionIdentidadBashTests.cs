using System.Buffers;
using System.Runtime.Versioning;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using FluentAssertions;
using NativeSsh.Protocolo.Comando;

namespace NativeSsh.Test.Protocolo.Comando
{
    // La comprobación de identidad de las líneas (ConstructorComando + IdentidadShell) ejecutada por un bash real de la máquina
    // abierto como el de la sesión (BashProtocoloPrueba): la captura guarda el testigo y da la identidad, E solo imprime
    // lo que el padre evalúa si la ejecuta ese bash, y la cola solo da el código del comando si la ejecuta ese mismo bash con
    // su testigo; cualquier diferencia ($$, $PPID o el testigo) da MarcadorFin.CodigoShellAnidado. Es el comportamiento, no el
    // texto: un shell con el mismo $$ y $PPID pero sin el testigo (un gemelo en otra máquina, o el programa que deja un exec)
    // se detecta.
    [SupportedOSPlatform("linux")]
    [Trait("Categoria", "SoloLinux")]
    public sealed partial class ComprobacionIdentidadBashTests : IAsyncLifetime, IDisposable
    {
        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(15);

        // El $HOME del bash y donde empieza, como el shell de la sesión tras abrirse.
        private readonly string _directorio = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_identidad_{Guid.NewGuid():N}")).FullName;
        private BashProtocoloPrueba _bash = null!;

        public async Task InitializeAsync() => _bash = await BashProtocoloPrueba.AbrirAsync(_directorio, Limite);

        public Task DisposeAsync() => Task.CompletedTask;

        public void Dispose()
        {
            _bash?.Dispose();
            Directory.Delete(_directorio, recursive: true);
        }

        // Un envío con 'identidad' como la del shell que debe ejecutarlo: lo que salió antes de su marcador final (sin las
        // marcas de inicio, de recuento ni de la red), si llegó su marca de inicio, y su código.
        private async Task<(string Salida, bool IsInicio, int Codigo)> EjecutarAsync(string comando, IdentidadShell identidad)
        {
            Guid id = Guid.NewGuid();
            await _bash.EscribirAsync(w => ConstructorComando.EscribirComando(comando, id, _bash.Centinela, w, identidad, _bash.Rutas, _directorio));
            return await LeerAsync(id);
        }

        private async Task<(string Salida, bool IsInicio, int Codigo)> LeerAsync(Guid id)
        {
            (string salida, int codigo) = await _bash.LeerHastaMarcadorAsync(id, Limite);
            string inicio = $"__NSS_{id:N}__";
            int posicion = salida.IndexOf(inicio, StringComparison.Ordinal);
            return (BashProtocoloPrueba.SinMarcas(posicion < 0 ? salida : salida[(posicion + inicio.Length + 1)..]), posicion >= 0, codigo);
        }

        private async Task<int> RecuperarAsync(IdentidadShell identidad)
        {
            Guid id = Guid.NewGuid();
            await _bash.EscribirAsync(w => ConstructorComando.EscribirRecuperacion(id, _bash.Centinela, w, identidad, _bash.Rutas));
            return (await _bash.LeerHastaMarcadorAsync(id, Limite)).Codigo;
        }

        [Fact]
        public async Task Captura_DaElPidYElPadreDelBashYLaRedQueda()
        {
            // Act
            (string esperada, bool isInicio, _) = await EjecutarAsync("echo \"$$ $PPID\"", _bash.Identidad);

            // Assert
            _ = isInicio.Should().BeTrue($"salida: {esperada}; errores: {_bash.Errores}");
            _ = $"{_bash.Identidad.Pid} {_bash.Identidad.PidPadre}".Should().Be(esperada.Trim());
            _ = _bash.Identidad.Testigo.Should().Be(_bash.Testigo);
            _ = _bash.CodigoRed.Should().Be(0);
            _ = _bash.Errores.Should().BeEmpty();
        }

        // Un perfil puede borrar BASHPID (desde bash 5.0): la cola no sabe entonces quién la lanzó, y no por eso es huérfana.
        [Theory]
        [InlineData("unset BASHPID")]
        [InlineData("unset BASHPID; set -u")]
        public async Task Cola_ConBashpidBorrada_DaElCodigoDelComando(string previa)
        {
            // Arrange
            _ = await EjecutarAsync(previa, _bash.Identidad);

            // Act
            (string Salida, bool IsInicio, int Codigo) r = await EjecutarAsync("echo \"[${BASHPID-}]\"; (exit 3)", _bash.Identidad);

            // Assert
            _ = r.Should().Be(("[]\n", true, 3));
        }

        [Fact]
        public async Task Cola_SoloConLaIdentidadExactaDaElCodigoDelComando()
        {
            // Arrange
            IdentidadShell real = _bash.Identidad;
            IdentidadShell[] ajenas =
            [
                // Mismo $$ y $PPID sin el testigo de este canal: un gemelo en otra máquina o el programa que deja un exec.
                real with { Testigo = IdentidadShell.NuevoTestigo() },
                // Solo cambia $PPID (una comprobación que solo mirara $$ no lo vería) y solo cambia $$ (ídem con $PPID).
                real with { PidPadre = real.PidPadre + 1 },
                real with { Pid = real.Pid + 1 },
                // Prefijos del valor real: el literal tiene que coincidir entero.
                real with { Pid = real.Pid / 10 is var corto and > 0 ? corto : real.Pid + 10 }
            ];

            // Act
            (string salida, bool isInicio, int codigo) = await EjecutarAsync("echo hola; exit_code() { return 7; }; exit_code", real);
            int recuperacion = await RecuperarAsync(real);
            List<(bool IsInicio, int Codigo)> ajenos = [];
            List<int> recuperacionesAjenas = [];
            foreach (IdentidadShell ajena in ajenas)
            {
                (_, bool isInicioAjeno, int codigoAjeno) = await EjecutarAsync($"touch {Path.Combine(_directorio, "ajeno")}", ajena);
                ajenos.Add((isInicioAjeno, codigoAjeno));
                recuperacionesAjenas.Add(await RecuperarAsync(ajena));
            }

            // Assert
            _ = (salida, isInicio, codigo).Should().Be(("hola\n", true, 7));
            _ = recuperacion.Should().Be(130);
            _ = ajenos.Should().AllBeEquivalentTo((false, MarcadorFin.CodigoShellAnidado), "E no imprime nada y la cola da 999");
            _ = File.Exists(Path.Combine(_directorio, "ajeno")).Should().BeFalse();
            _ = recuperacionesAjenas.Should().AllBeEquivalentTo(MarcadorFin.CodigoShellAnidado);
            _ = _bash.Errores.Should().BeEmpty();
        }

        // La cola (T) y la red (G) que se quedan huérfanas: un Ctrl+C justo al lanzarlas mata al subshell que las lanzó y ellas siguen. Les
        // pasaron la identidad del shell de la sesión, pero ya no cuelgan de él: salen sin imprimir nada y sin leer del terminal, donde
        // se comían parte de la orden siguiente. padre: 'otro', uno vivo que no es el shell ni un subshell suyo (init, al quedar
        // huérfano); 'muerto', el que tenía al arrancar ya no existe cuando lo mira. Tampoco tocan el modo del terminal ('stty'), que ya puede
        // ser el de la orden siguiente. La cola que lanza otro shell no es una huérfana: le pasan otra identidad, y da el código de
        // siempre y espera el centinela.
        [Theory]
        [InlineData("cola", "otro", true)]
        [InlineData("cola", "muerto", true)]
        [InlineData("cola", "otro", false)]
        [InlineData("cola", "muerto", false)]
        [InlineData("red", "otro", true)]
        [InlineData("red", "muerto", true)]
        public async Task HuerfanaDelShellDeLaSesion_NiImprimeNiLee(string proceso, string padre, bool isDeLaSesion)
        {
            // Arrange: el guion del proceso limpio, tal cual va en su línea. Con el padre muerto, su padre muere cuando ya ha arrancado (y por
            // eso sabe quién era), y el guion espera a eso. Las dos esperas llevan tope (10 s): si la prueba se corta a medias, no queda nadie.
            Guid id = Guid.NewGuid();
            IdentidadShell real = _bash.Identidad;
            string rastro = Path.Combine(_directorio, "stty_llamado");
            string stty = Path.Combine(_directorio, "stty");
            await File.WriteAllTextAsync(stty, $"#!/bin/bash\n: >'{rastro}'\n");
            File.SetUnixFileMode(stty, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            RutasShell rutas = _bash.Rutas with { Stty = stty };
            ArrayBufferWriter<byte> linea = new();
            ConstructorComando.EscribirRecuperacion(id, _bash.Centinela, linea, real, rutas);
            string texto = proceso == "cola" ? Encoding.UTF8.GetString(linea.WrittenSpan) : ConstructorComando.TextoRed(_bash.Centinela, id, real, rutas);
            string guion = GuionLimpio().Match(texto).Groups["g"].Value.Replace("'\\''", "'", StringComparison.Ordinal);
            string testigo = (isDeLaSesion ? real.Testigo : IdentidadShell.NuevoTestigo()).ToString("N");
            string arrancado = Path.Combine(_directorio, "arrancado");
            string[] argumentos = [.. proceso == "cola" ? (string[])["130"] : [], $"{real.Pid}", $"{real.PidPadre}", testigo];
            // La cola recibe además quién la lanzó: con el padre muerto es el que tuvo; con otro, no es su padre.
            string lanzador = padre == "otro" ? $"{real.Pid}" : "$$";
            ProcessStartInfo inicio = new("/bin/bash") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            inicio.Environment.Clear();
            foreach (string argumento in padre == "otro"
                ? (string[])["--norc", "--noprofile", "-c", guion, "x", .. argumentos, .. proceso == "cola" ? (string[])[lanzador] : []]
                : ["--norc", "--noprofile", "-c", $"/bin/bash --norc --noprofile -c \"$1\" x \"${{@:2}}\"{(proceso == "cola" ? $" \"{lanzador}\"" : string.Empty)} <&0 & for (( i = 0; i < 500; i++ )); do [[ -e $0 ]] && break; /usr/bin/sleep 0.02; done", arrancado, $": >'{arrancado}'; for (( i = 0; i < 500; i++ )); do [[ -e /proc/$PPID ]] || break; /usr/bin/sleep 0.02; done; {guion}", .. argumentos])
                inicio.ArgumentList.Add(argumento);

            // Act: con la entrada abierta y sin el centinela, el que lee no termina hasta que llega.
            using Process lanzado = Process.Start(inicio)!;
            Task<string> salida = lanzado.StandardOutput.ReadToEndAsync();
            bool isTerminadoSinCentinela = await Task.WhenAny(salida, Task.Delay(TimeSpan.FromSeconds(3))) == salida;
            if (!isTerminadoSinCentinela)
                await lanzado.StandardInput.WriteAsync($"#{_bash.Centinela:N}\n##{_bash.Centinela:N}\n");
            lanzado.StandardInput.Close();
            string impreso = await salida.WaitAsync(Limite);

            // Assert
            _ = (isTerminadoSinCentinela, impreso).Should().Be(isDeLaSesion ? (true, "") : (false, $"__NSX_{id:N}_{MarcadorFin.CodigoShellAnidado}__\n__NSN_{id:N}_0__\n"));
            _ = File.Exists(rastro).Should().Be(!isDeLaSesion);
        }

        [GeneratedRegex(@" -c '(?<g>(?:[^']|'\\'')*)' x ")]
        private static partial Regex GuionLimpio();

        // Si otro lector se come el salto que termina la última línea de la carga, E no imprime nada: no hay marca de inicio,
        // nada del comando se ejecuta y el siguiente va bien.
        [Fact]
        public async Task Cola_ConLaUltimaLineaDeLaCargaComida_NoEjecutaNada()
        {
            // Arrange
            IdentidadShell real = _bash.Identidad;
            (_, _, int anterior) = await EjecutarAsync("(exit 7)", real);
            Guid id = Guid.NewGuid();
            ArrayBufferWriter<byte> envio = new();
            ConstructorComando.EscribirComando($"echo NO; : '{new string('x', ConstructorComando.Base64PorLineaCarga)}'", id, _bash.Centinela, envio, real, _bash.Rutas, _directorio);
            List<string> lineas = [.. Encoding.UTF8.GetString(envio.WrittenSpan).Split('\n')];
            int ultima = lineas.FindLastIndex(l => l.Length > 34 && l[0] == '#' && l[33] == ':');
            lineas[ultima] += lineas[ultima + 1];
            lineas.RemoveAt(ultima + 1);

            // Act
            await _bash.EscribirAsync(Encoding.UTF8.GetBytes(string.Join('\n', lineas)));
            (string salida, bool isInicio, _) = await LeerAsync(id);
            (string siguiente, _, int codigoSiguiente) = await EjecutarAsync("echo B", real);

            // Assert
            _ = anterior.Should().Be(7);
            _ = isInicio.Should().BeFalse();
            _ = salida.Should().NotContain("NO");
            _ = (siguiente, codigoSiguiente).Should().Be(("B\n", 0));
        }

        // Fallo cerrado: si el bash no puede guardar el testigo del canal (ya hay una variable de solo lectura con ese nombre: la
        // de otra captura), la captura no da la identidad y la apertura falla.
        [Fact]
        public async Task Captura_SinPoderGuardarElTestigo_NoDaLaIdentidad()
        {
            // Arrange
            Guid id = Guid.NewGuid();
            Guid otro = IdentidadShell.NuevoTestigo();

            // Act
            await _bash.EscribirAsync(w => ConstructorComando.EscribirCapturaPath(id, otro, _bash.Centinela, w));
            (string salida, _) = await _bash.LeerHastaMarcadorAsync(id, Limite);

            // Assert
            _ = IdentidadShell.TryLeer(Encoding.UTF8.GetBytes(salida), id, otro, out _).Should().BeFalse(salida);
        }

        // El testigo no pasa a ningún otro proceso, ni exportándolo: un bash hijo o el programa de un exec (mismo $$ y $PPID)
        // no lo tienen. Tampoco se puede cambiar ni borrar.
        [Fact]
        public async Task Testigo_NoLoHeredaNingunProcesoNiSePuedeCambiar()
        {
            // Arrange
            IdentidadShell real = _bash.Identidad;

            // Act
            (string hijo, _, _) = await EjecutarAsync("export __NS_TESTIGO; declare -x __NS_TESTIGO; set -a; bash --norc --noprofile -c 'echo \"hijo=[${__NS_TESTIGO-}] $(env | grep -c __NS_TESTIGO)\"'; set +a", real);
            List<(string Salida, bool IsInicio, int Codigo)> cambios = [];
            foreach (string cambio in (string[])["__NS_TESTIGO=otro", "__NS_TESTIGO[0]=otro", "unset __NS_TESTIGO", "f() { local __NS_TESTIGO=otro; true; }; f", "declare +r __NS_TESTIGO"])
                cambios.Add(await EjecutarAsync(cambio, real));
            (_, _, int codigoTrasCambios) = await EjecutarAsync("true", real);
            // La cola de la línea del exec no llega a ejecutarse (el proceso ya es otro programa): como tras el plazo de
            // ssh_exec, la siguiente línea es la de recuperación, y la ejecuta el bash nuevo. Se envía tras la marca de inicio
            // del exec: el exec va en la misma línea que el shell está ejecutando, antes de leer nada más.
            Guid idExec = Guid.NewGuid();
            await _bash.EscribirAsync(w => ConstructorComando.EscribirComando("exec bash --norc --noprofile", idExec, _bash.Centinela, w, real, _bash.Rutas, _directorio));
            string inicioExec = $"__NSS_{idExec:N}__";
            while (await _bash.LeerLineaAsync(Limite) is { } linea && !linea.Contains(inicioExec, StringComparison.Ordinal))
                _ = linea;
            int codigoExec = await RecuperarAsync(real);

            // Assert: el exec deja otro programa en el mismo proceso, que ya no tiene el testigo.
            _ = hijo.Should().Be("hijo=[] 0\n");
            _ = cambios.Should().OnlyContain(c => c.Salida.Length == 0 && c.IsInicio && c.Codigo != MarcadorFin.CodigoShellAnidado);
            _ = codigoTrasCambios.Should().Be(0, "el testigo sigue siendo el del canal: {0}", _bash.Errores);
            _ = _bash.Errores.Should().Contain("__NS_TESTIGO");
            _ = codigoExec.Should().Be(MarcadorFin.CodigoShellAnidado);
        }

        // Con lo que un usuario puede haber dejado en el shell de la sesión, las líneas ni fallan ni escriben nada: ni con
        // 'set -u' o 'set -e', ni con un IFS raro, ni con alias de las palabras reservadas, ni con funciones con nombre de
        // orden, ni con opciones de patrones.
        [Fact]
        public async Task Cola_ConOpcionesAliasYFuncionesDelUsuario_NiFallaNiEscribeNada()
        {
            // Arrange
            IdentidadShell real = _bash.Identidad;
            string preparacion = "set -u -e -o pipefail -f -a; IFS='0123456789abcdef '; shopt -s nocasematch extglob nullglob failglob dotglob expand_aliases; "
                + "alias case='echo ALIAS' esac='echo ALIAS' in='echo ALIAS' if='echo ALIAS' then='echo ALIAS'; [() { echo FUNCION; }; test() { echo FUNCION; }; env() { echo FUNCION; }";

            // Act
            (string salidaPreparacion, _, int codigoPreparacion) = await EjecutarAsync(preparacion, real);
            (string salida, bool isInicio, int codigo) = await EjecutarAsync("echo uno; false || echo dos", real);
            int recuperacion = await RecuperarAsync(real);
            (_, _, int ajeno) = await EjecutarAsync("true", real with { Testigo = IdentidadShell.NuevoTestigo() });

            // Assert
            _ = salidaPreparacion.Should().BeEmpty();
            _ = codigoPreparacion.Should().Be(0);
            _ = (salida, isInicio, codigo).Should().Be(("uno\ndos\n", true, 0));
            _ = recuperacion.Should().Be(130);
            _ = ajeno.Should().Be(MarcadorFin.CodigoShellAnidado);
            _ = _bash.Errores.Should().BeEmpty();
        }
    }
}
