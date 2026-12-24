using System.Buffers;
using System.Text;

namespace NativeSsh.Protocolo.Comando
{
    // El script de una herramienta por el shell, separado de lo que el shell evalúa (Peticion.ScriptHerramienta): el script
    // (código, sin valores del usuario), sus argumentos (palabras ya entrecomilladas por C#: rutas, huellas) y sus datos (el
    // base64 del contenido, que el script lee por su entrada), los dos últimos en bytes que Borrar pone a cero en cuanto se
    // escriben al terminal o la petición termina sin enviarse (Peticion.FinalizarBajoCandado). Lo crean las herramientas
    // (Crear) y llega a la petición aparte de su texto (GestorSesiones.Ejecutar): ningún texto del modelo se interpreta como
    // un script de herramienta.
    public sealed class ScriptHerramienta(string script, byte[] argumentos, byte[] datos, bool isSudo)
    {
        // Borrar y la escritura de las líneas (EscribirLineasHerramienta) no se cruzan: la petición puede terminar en otro hilo
        // mientras la sesión compone su envío.
        private readonly Lock _candado = new();

        public string Script { get; } = script;
        public byte[] Argumentos { get; } = argumentos;
        public byte[] Datos { get; } = datos;
        public bool IsSudo { get; } = isSudo;

        // De lo que da una herramienta: el script, sus argumentos (ya entrecomillados) y el contenido que el script lee por su
        // entrada (vacío: nada). El base64 del contenido se escribe directamente en Datos, bytes que Borrar pone a cero: nunca
        // pasa por un string. Antes se codificaba con Convert.ToBase64String y viajaba, con los argumentos, dentro del texto de
        // la petición (marcas U+0001 que la petición separaba de cualquier texto, también del de ssh_exec): strings que nadie
        // podía borrar y que el escáner de memoria encontraba tras la escritura.
        public static ScriptHerramienta Crear(string script, bool isSudo, string argumentos, ReadOnlySpan<byte> contenido = default) =>
            Crear(script, isSudo, new ArgumentosScript().Texto(argumentos), contenido);

        // Con los argumentos compuestos en bytes (ArgumentosScript): los que llevan las huellas del contenido, que tampoco pasan
        // por un string. Los dos arrays nacen fijados: uno suelto, pequeño, lo podía mover el recolector mientras tenía el
        // contenido, y la copia vieja se quedaba sin borrar donde estuvo (PoolFijado).
        public static ScriptHerramienta Crear(string script, bool isSudo, ArgumentosScript argumentos, ReadOnlySpan<byte> contenido = default)
        {
            byte[] datos = GC.AllocateUninitializedArray<byte>(System.Buffers.Text.Base64.GetMaxEncodedToUtf8Length(contenido.Length), pinned: true);
            _ = System.Buffers.Text.Base64.EncodeToUtf8(contenido, datos, out _, out _);
            return new ScriptHerramienta(script, argumentos.Tomar(), datos, isSudo);
        }

        // Ya a cero: sus líneas no se escriben (el lanzador no recibe lo que esperaba y sale con 79 sin ejecutar nada; antes de
        // esto se habrían mandado ceros con las longitudes de lo que había).
        public bool IsBorrado { get; private set; }

        public void Borrar()
        {
            lock (_candado)
            {
                IsBorrado = true;
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(Argumentos);
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(Datos);
            }
        }

        // Escribe las líneas de los argumentos y los datos si aún no se han borrado; false si ya lo estaban.
        internal bool TryEscribir(Action<ScriptHerramienta> escribir)
        {
            lock (_candado)
            {
                if (IsBorrado)
                    return false;

                escribir(this);
                return true;
            }
        }
    }

    // Los argumentos del script de una herramienta, compuestos directamente en los bytes que ScriptHerramienta pone a cero:
    // las palabras ya entrecomilladas por C# (la ruta, el temporal) y las huellas del contenido (su tamaño, su sha256 en
    // hexadecimal y su cksum), que el script compara con lo que le llega (verificar_contenido) o con lo que hay en el archivo.
    // Las huellas se escriben cifra a cifra en el búfer, sin pasar por un string: antes se componían con interpolación
    // (el sha256 en un string, la huella en otro y los argumentos en un tercero) y el escáner de memoria las encontraba tras la
    // llamada, sin que nada pudiera borrarlas. Con el sha256 de un archivo de poca entropía se puede comprobar un contenido
    // candidato sin tener el archivo. El búfer está fijado y se pone a cero al crecer y al tomar los bytes (EscritorBorrable).
    public sealed class ArgumentosScript
    {
        private readonly NativeSsh.Buffers.EscritorBorrable _escritor = new(256);

        public ArgumentosScript Texto(string texto)
        {
            _ = Encoding.UTF8.GetBytes(texto, _escritor);
            return this;
        }

        public ArgumentosScript Numero(long valor)
        {
            if (!valor.TryFormat(_escritor.GetSpan(20), out int escritos, default, System.Globalization.CultureInfo.InvariantCulture))
                throw new InvalidOperationException("El número no cabe en 20 bytes.");

            _escritor.Advance(escritos);
            return this;
        }

        // Lo compuesto en 'otros', detrás de lo de este; 'otros' queda vacío y a cero.
        public ArgumentosScript Anadir(ArgumentosScript otros)
        {
            _escritor.Write(otros._escritor.WrittenSpan);
            otros._escritor.Clear();
            return this;
        }

        // Los bytes en hexadecimal en minúscula, como los escribe sha256sum.
        public ArgumentosScript Hexadecimal(ReadOnlySpan<byte> bytes)
        {
            ReadOnlySpan<byte> cifras = "0123456789abcdef"u8;
            Span<byte> destino = _escritor.GetSpan(2 * bytes.Length);
            for (int i = 0; i < bytes.Length; i++)
            {
                destino[2 * i] = cifras[bytes[i] >> 4];
                destino[(2 * i) + 1] = cifras[bytes[i] & 0xF];
            }

            _escritor.Advance(2 * bytes.Length);
            return this;
        }

        // La huella de un contenido tal como la esperan los scripts: "<sha256> '<cksum> <bytes>'" y, con isConTamano (la de lo
        // que se manda, para verificar_contenido), "<bytes> " delante.
        public ArgumentosScript Huella(long bytes, ReadOnlySpan<byte> sha256, uint cksum, bool isConTamano)
        {
            if (isConTamano)
                _ = Numero(bytes).Texto(" ");

            return Hexadecimal(sha256).Texto(" '").Numero(cksum).Texto(" ").Numero(bytes).Texto("'");
        }

        // La huella de 'contenido', calculada aquí: el sha256 pasa por la pila y queda a cero.
        public ArgumentosScript HuellaDe(ReadOnlySpan<byte> contenido, bool isConTamano)
        {
            Span<byte> sha256 = stackalloc byte[System.Security.Cryptography.SHA256.HashSizeInBytes];
            _ = System.Security.Cryptography.SHA256.HashData(contenido, sha256);
            _ = Huella(contenido.Length, sha256, NativeSsh.Herramientas.Core.CksumPosix.Calcular(contenido), isConTamano);
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(sha256);
            return this;
        }

        // Los bytes compuestos, en un array fijado del tamaño justo; el búfer queda a cero.
        internal byte[] Tomar()
        {
            byte[] justo = GC.AllocateUninitializedArray<byte>(_escritor.WrittenCount, pinned: true);
            _escritor.WrittenSpan.CopyTo(justo);
            _escritor.Clear();
            return justo;
        }
    }

    // Lo que el lanzador pone en el entorno vacío del proceso limpio (env -i): el PATH del login medido al abrir
    // (SesionShell.PathLogin; sin él, uno fijo con los directorios de sistema) y HOME, el directorio de partida medido (sin él,
    // '/'). Nada del shell de la sesión: ni su PATH, ni su TMPDIR, ni sus variables.
    public sealed record EntornoHerramienta(string Path, string Home)
    {
        public const string PathPorDefecto = "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";
    }

    // Los scripts de las herramientas por el shell (ssh_write_file, ssh_replace_file_content, la colocación de ssh_upload_file,
    // la validación de ssh_set_cwd) corren en procesos limpios: lo único que evalúa el shell de la sesión para
    // una herramienta es "<env>" -i 'PATH=…' 'HOME=…' "<bash>" --norc --noprofile -c '<lanzador>' x <nonce> …, por las rutas
    // medidas al abrir. El lanzador lee del terminal, en líneas con el nonce del envío detrás de la carga de E (T no las cuenta
    // como tecleadas), el script ('#<nonce>%'), sus argumentos ('#<nonce>&') y sus datos ('#<nonce>='), hasta '#<nonce>!'.
    // Así ni el script, ni el contenido, ni su base64, ni sus huellas (sha256, cksum) pasan por el argv ni por el entorno de
    // ningún proceso; la ruta y las demás palabras de los argumentos, tampoco por los del shell de la sesión, el lanzador ni el
    // cargador, pero sí por el argv de los programas que lanzan los scripts con ella (mktemp, mv, cp, stat, dirname…). La
    // traza de un 'set -x'/'set -v' del shell de la sesión solo ve esa línea, de tamaño fijo
    // (con el script en argv la traza lo imprimía dos o tres veces y se comía el margen de la salida de la lectura de
    // ssh_replace_file_content). No hereda nada del shell: ni funciones, ni opciones (set -e, set -x), ni atributos
    // de variables, ni builtins desactivados, ni alias; la umask sí, que es del proceso.
    // Con todo leído, y antes de lanzar sudo (que lee la contraseña del terminal: así no se puede comer ninguna línea de datos
    // como intento; medido con sudo real en Debian 13, Rocky 8 y CentOS 7, use_pty sí y no, 320 KiB, contraseña errónea,
    // Ctrl+C), pasa por una tubería al cargador el script, los argumentos y la umask de la sesión, y detrás los datos. Con
    // sudo, por la ruta de sudo medida al abrir (RutasShell.Sudo; nunca la del PATH del shell); sin ella, error sin ejecutar
    // nada; si ya no es un archivo ejecutable (sudo desapareció después de abrir el shell), sale con CodigoSudoYaNoEsta sin
    // ejecutar nada (antes lanzaba la ruta y el error era el de bash, «No such file or directory», o en el reemplazo un 127
    // que culpaba a la contraseña). 'cd /': los scripts usan rutas absolutas y no dependen del directorio del shell (que puede no existir ya).
    // El stderr de la invocación va a /dev/null y el script lo vuelve a abrir sobre su salida ('exec 2>&1', tras el 'cd /'):
    // lo que env y bash escriben al arrancar (el cargador dinámico con un LD_PRELOAD de la sesión que no carga, el
    // 'shell-init' de bash con el shell en un directorio borrado) no es del script y antes encabezaba el error de la
    // herramienta; lo que el script dice por su stderr sí llega, también con el stderr del shell de la sesión cerrado o
    // redirigido por un comando anterior (antes se perdía). No se duplica el descriptor 2 de la sesión ('3>&2' y 'exec
    // 2>&3'): con él cerrado la redirección falla y el lanzador no arranca (medido en bash 5.3).
    public static partial class ConstructorComando
    {
        // El cargador, en el bash que lanza el lanzador (con sudo, el de root): lee las tres primeras líneas de su entrada,
        // pone la umask del usuario (con sudo, la de la sesión, no la unión con la de sudoers), decodifica el script y los
        // argumentos y evalúa el script con pipefail, que lee el resto (los datos). 'read' de una tubería lee byte a byte: los
        // datos quedan intactos detrás.
        // Lo que no se decodifica entero no se ejecuta (79). Con pipefail desde antes, si muere el 'printf' de un $(…) no pasa por
        // bueno lo que diera base64 (nada, o un script truncado); y si no se puede ni crear su tubería (el servidor sin archivos
        // libres), bash sigue con el valor vacío y código 0 (medido de 4.2 a 5.2): el script vacío salía con 0 y la escritura se
        // daba por hecha. Ningún script es vacío; los argumentos, solo si ya lo era su línea.
        // Antes de evaluarlo pone un límite de CPU, por proceso, al script y a lo que lance: el plazo mayor de una petición, que
        // solo puede pasar uno atascado. bash (medido de 4.4 a 5.2; en 5.3 ya no) se atasca si SIGINT le llega justo cuando se
        // pone a esperar a un hijo: se la reenvía a sí mismo sin fin, al 100 % de una CPU
        // (https://lists.gnu.org/archive/html/bug-bash/2023-10/msg00131.html). Con las trampas de los scripts de escritura, ni
        // HUP ni TERM lo acaban, y retiene para siempre el candado del archivo. El que lo acaba es el límite duro, con KILL: la
        // señal del blando, SIGXCPU, bash la atrapa como las otras. Por eso se mira el duro, y se pone aunque ya hubiera un blando
        // más bajo, que se queda como está. Un duro más bajo no se sube (con sudo se podría): es de quien lo puso. Sin ninguno, el
        // duro no puede bajar del blando y se ponen los dos, iguales: así no llega SIGXCPU, que vuelca. Si no se puede poner, no se
        // dice ni cambia ningún código; si lo que falla es el $(…) que lo lee, bash dice por qué, y eso sí sale.
        private static readonly string Cargador = "IFS= read -r s || exit 79; IFS= read -r a || exit 79; IFS= read -r u || exit 79; umask \"$u\" || exit 79; set -o pipefail; "
            + "s=$(printf %s \"$s\" | base64 -d) && [ -n \"$s\" ] || exit 79; [ -z \"$a\" ] || { a=$(printf %s \"$a\" | base64 -d) && [ -n \"$a\" ]; } || exit 79; eval \"set -- $a\" || exit 79; unset a u; "
            + $"[ \"$(ulimit -Ht)\" -le {SegundosCpuScript} ] 2>/dev/null || ulimit -Ht {SegundosCpuScript} 2>/dev/null || ulimit -t {SegundosCpuScript} 2>/dev/null; eval \"$s\"";

        private static int SegundosCpuScript => (int)Sesion.GestorSesiones.TimeoutMaximo.TotalSeconds;

        // El lanzador. $1: el nonce; $2: 1 con sudo; $3: la ruta de sudo (vacía si no hay); $4: la de bash; $5-$7: cuántos
        // caracteres de base64 tienen el script, los argumentos y los datos. Si alguna línea no llegó (otro proceso que lee del
        // terminal se la comió, o el envío se cortó), las longitudes no cuadran y no se ejecuta nada: un script sin verificación
        // propia escribiría si no unos datos truncados.
        private static readonly string Lanzador = "LC_ALL=C; IFS=; n=$1; s=; a=; p=; cd / 2>/dev/null; exec 2>&1; "
            + "while :; do d=; read -r d || exit 79; "
            + "if [[ $d == \"#$n!\" ]]; then break; elif [[ $d == \"#$n%\"* ]]; then s+=${d:34}; elif [[ $d == \"#$n&\"* ]]; then a+=${d:34}; "
            + "elif [[ $d == \"#$n=\"* ]]; then p+=${d:34}; else exit 79; fi; done; (( ${#s} == $5 && ${#a} == $6 && ${#p} == $7 )) || exit 79; u=$(umask); "
            + "if [[ $2 == 1 ]]; then [[ -n $3 ]] || { printf '%s\\n' " + Q(MensajeSinSudo) + " >&2; exit 1; }; "
            + "[[ -f $3 && -x $3 ]] || exit " + CodigoSudoYaNoEsta.ToString(System.Globalization.CultureInfo.InvariantCulture) + "; "
            + "printf '%s\\n%s\\n%s\\n%s' \"$s\" \"$a\" \"$u\" \"$p\" | \"$3\" -- \"$4\" --norc --noprofile -c " + Q(Cargador) + " ns; "
            + "else printf '%s\\n%s\\n%s\\n%s' \"$s\" \"$a\" \"$u\" \"$p\" | \"$4\" --norc --noprofile -c " + Q(Cargador) + " ns; fi";

        // Código con que salen el lanzador o el cargador si el envío no llegó entero o como se mandó: no se ejecutó nada del
        // script.
        public const int CodigoEnvioHerramientaIncompleto = 79;

        // Código con que sale el lanzador de un script con sudo cuya ruta de sudo medida al abrir el shell ya no es un archivo
        // ejecutable: no se ejecutó nada. El mensaje lo compone quien lo recibe (MensajeSudoYaNoEsta): en la línea del
        // terminal el texto entero se comería margen de la de la invocación. Ningún script de las herramientas sale con él.
        public const int CodigoSudoYaNoEsta = 78;

        public const string MensajeSudoYaNoEsta = "Error: sudo=true necesita sudo y ya no está en el servidor (al abrir el shell estaba en la ruta medida, que ya no es un ejecutable). No se ha ejecutado nada. Si se instaló en otra ruta, reinicia el shell con ssh_reset_shell para que lo vuelva a buscar.";

        public const string MensajeSinSudo = "Error: sudo=true necesita sudo y no está en el servidor (se buscó al abrir el shell en /usr/bin, /bin, /usr/local/bin, /usr/sbin y /sbin). No se ha ejecutado nada.";

        // sudo está en 'ruta' pero este usuario no puede ejecutarlo (sin permiso de ejecución para él). Antes se decía que no estaba.
        public static string MensajeSudoSinPermiso(string ruta) => $"Error: sudo=true necesita sudo, y '{ruta}' está en el servidor pero este usuario no puede ejecutarlo (no tiene permiso de ejecución para él; se miró al abrir el shell). No se ha ejecutado nada.";

        // El error de sudo=true sin ningún sudo que se pueda ejecutar, según lo medido al abrir el shell. El lanzador, que no lo
        // sabe, escribe MensajeSinSudo; las herramientas dan este (Peticion.MensajeSinSudoEnElServidor).
        public static string MensajeSinSudoPara(RutasShell rutas) => rutas.SudoSinPermiso.Length > 0 ? MensajeSudoSinPermiso(rutas.SudoSinPermiso) : MensajeSinSudo;

        // Lo primero de todo script que corre en un proceso limpio con su stderr a /dev/null en la invocación: fuera del
        // directorio del shell (puede no existir ya: bash lo diría en cada orden que lance) y, desde ahí, su stderr a su salida.
        private const string InicioProcesoLimpio = "cd / 2>/dev/null; exec 2>&1; ";

        // Un proceso limpio con el script en su argv y su entorno vacío salvo el PATH (para lo que no lleva datos: la
        // preparación y el resumen de guardarSalida). argumentos: ya escapados (pueden llevar "$?"). Su stderr, como el del
        // lanzador: lo de env y bash al arrancar no llega al terminal; lo del script (sus marcas), a su salida. Los scripts
        // usan rutas absolutas.
        public static string ProcesoLimpio(RutasShell rutas, string path, string script, string argumentos) =>
            $"\"{Grafia(rutas.Env)}\" -i {Q("PATH=" + path)} \"{Grafia(rutas.Bash)}\" --norc --noprofile -c {Q(InicioProcesoLimpio + script)} x{(argumentos.Length == 0 ? string.Empty : " " + argumentos)} 2>/dev/null";

        // El script pide sudo y este shell no lo tiene: el lanzador no recibe ni ejecuta nada y sale con MensajeSinSudo.
        internal static bool IsSinSudo(RutasShell rutas, ScriptHerramienta herramienta) => herramienta.IsSudo && rutas.Sudo.Length == 0;

        // Lo que evalúa el shell de la sesión para una herramienta (tras V): el proceso limpio con el lanzador.
        internal static string InvocacionLanzador(RutasShell rutas, string nonce, ScriptHerramienta herramienta, EntornoHerramienta entorno)
        {
            bool isSinSudo = IsSinSudo(rutas, herramienta);
            long script = isSinSudo ? 0 : Base64Longitud(Encoding.UTF8.GetByteCount(herramienta.Script));
            long argumentos = isSinSudo ? 0 : Base64Longitud(herramienta.Argumentos.Length);
            long datos = isSinSudo ? 0 : herramienta.Datos.Length;
            return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"\"{Grafia(rutas.Env)}\" -i {Q("PATH=" + entorno.Path)} {Q("HOME=" + entorno.Home)} \"{Grafia(rutas.Bash)}\" --norc --noprofile -c {Q(Lanzador)} x {nonce} {(herramienta.IsSudo ? 1 : 0)} {Q(rutas.Sudo)} {Q(rutas.Bash)} {script} {argumentos} {datos} 2>/dev/null");
        }

        private static long Base64Longitud(int bytes) => (bytes + 2L) / 3 * 4;

        // Las líneas que lee el lanzador, detrás de las de E y V: el script, los argumentos y los datos, en base64 por líneas
        // de Base64PorLineaCarga, y la de fin. Sin sudo en el servidor, solo la de fin: los datos no se mandan.
        // Con los bytes ya borrados (la petición terminó mientras se componía), solo la de fin: al lanzador no le cuadran las
        // longitudes y sale con 79 sin ejecutar nada.
        internal static void EscribirLineasHerramienta(string nonce, ScriptHerramienta herramienta, bool isSinSudo, IBufferWriter<byte> escritor)
        {
            if (!isSinSudo)
                _ = herramienta.TryEscribir(h =>
                {
                    byte[] script = Encoding.UTF8.GetBytes(h.Script);
                    EscribirLineasBase64(nonce, '%', script, escritor);
                    EscribirLineasBase64(nonce, '&', h.Argumentos, escritor);
                    EscribirLineasTexto(nonce, '=', h.Datos, escritor);
                });

            EscribirUtf8($"#{nonce}!\n", escritor);
        }

        // Bytes en base64, partidos en líneas '#<nonce><tipo><base64>'.
        private static void EscribirLineasBase64(string nonce, char tipo, ReadOnlySpan<byte> datos, IBufferWriter<byte> escritor)
        {
            const int BytesPorLinea = Base64PorLineaCarga / 4 * 3;
            while (!datos.IsEmpty)
            {
                int trozo = Math.Min(datos.Length, BytesPorLinea);
                EscribirUtf8($"#{nonce}{tipo}", escritor);
                Span<byte> destino = escritor.GetSpan(System.Buffers.Text.Base64.GetMaxEncodedToUtf8Length(trozo));
                _ = System.Buffers.Text.Base64.EncodeToUtf8(datos[..trozo], destino, out _, out int escritos);
                escritor.Advance(escritos);
                escritor.Write("\n"u8);
                datos = datos[trozo..];
            }
        }

        // Texto ASCII (ya en base64) partido en líneas '#<nonce><tipo><texto>'.
        private static void EscribirLineasTexto(string nonce, char tipo, ReadOnlySpan<byte> texto, IBufferWriter<byte> escritor)
        {
            while (!texto.IsEmpty)
            {
                int trozo = Math.Min(texto.Length, Base64PorLineaCarga);
                EscribirUtf8($"#{nonce}{tipo}", escritor);
                escritor.Write(texto[..trozo]);
                escritor.Write("\n"u8);
                texto = texto[trozo..];
            }
        }
    }
}
