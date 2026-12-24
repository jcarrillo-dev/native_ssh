using FluentAssertions;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Herramientas.Antipatron
{
    // Avisos de antipatrón de ssh_exec ampliados: cada uso que tiene herramienta especializada avisa de ella, y cada
    // falso positivo conocido (tuberías, tail -f, redirecciones a /dev/null y 2>&1, --help, transformaciones en el
    // servidor, heredocs y sustituciones) no avisa de nada.
    public sealed partial class AvisosAntipatronTests
    {
        [Theory]
        [InlineData("cat /etc/nginx/nginx.conf", "'cat'")]
        [InlineData("sudo cat /var/log/syslog", "'cat'")]
        [InlineData("cat app.log 2>&1", "'cat'")]
        [InlineData("cat app.log >&2", "'cat'")]
        [InlineData("cat app.log 1>&2", "'cat'")]
        [InlineData("cat -n src/main.py 2>/dev/null", "'cat'")]
        [InlineData("timeout 10 cat datos.txt", "'cat'")]
        [InlineData("env LANG=C cat datos.txt", "'cat'")]
        [InlineData("head -n 50 app.py", "'head'")]
        [InlineData("tail -n 100 /var/log/nginx/error.log", "'tail'")]
        [InlineData("tail -200 app.log", "'tail'")]
        [InlineData("nice -n 5 tail -n 5 app.log", "'tail'")]
        [InlineData("sed -n '10,20p' app.py", "'sed -n'")]
        [InlineData("sed -n 5p config.ini", "'sed -n'")]
        [InlineData("sed -n '1p;$p' config.ini", "'sed -n'")]
        [InlineData("less README.md", "'less'")]
        [InlineData("more notas.txt", "'more'")]
        [InlineData("sudo -u www-data cat /var/www/app.conf", "'cat'")]
        [InlineData("sudo -g adm tail -n 5 /var/log/syslog", "'tail'")]
        [InlineData("cat /etc/hosts # | grep localhost", "'cat'")]
        [InlineData("cat /proc/cpuinfo", "'cat'")]
        [InlineData("cat /sys/class/net/eth0/address", "'cat'")]
        [InlineData("tail -n 5 /proc/meminfo", "'tail'")]
        public void Lectura_AvisaDeSshReadFile(string comando, string programa)
        {
            // Act
            string? aviso = HerramientasSsh.DetectarAvisoAntipatron(comando);

            // Assert
            _ = aviso.Should().StartWith($"Sugerencia de rendimiento: Has leído un archivo con {programa} vía ssh_exec. Utiliza la herramienta especializada 'ssh_read_file'");
        }

        [Theory]
        [InlineData("rg 'TODO' src/", "rg")]
        [InlineData("ag patron .", "ag")]
        [InlineData("ack foo lib/", "ack")]
        [InlineData("sudo rg -n clave /etc", "rg")]
        public void BusquedaConRgAgAck_AvisaDeSshSearch(string comando, string programa) =>
            _ = HerramientasSsh.DetectarAvisoAntipatron(comando).Should().StartWith($"Sugerencia de rendimiento: Has ejecutado '{programa}' sobre el sistema de archivos vía ssh_exec. Utiliza la herramienta especializada 'ssh_search'");

        [Theory]
        [InlineData("ls -la /etc/nginx", "ls")]
        [InlineData("ls", "ls")]
        [InlineData("tree -L 2", "tree")]
        [InlineData("(cd /srv; ls -R)", "ls")]
        public void Listado_AvisaDeSshListDir(string comando, string programa) =>
            _ = HerramientasSsh.DetectarAvisoAntipatron(comando).Should().Contain($"Sugerencia de rendimiento: Has ejecutado '{programa}' vía ssh_exec. Utiliza la herramienta especializada 'ssh_list_dir'");

        [Theory]
        [InlineData("stat /etc/passwd")]
        [InlineData("stat -c '%s %U' app.db")]
        public void Stat_AvisaDeSshStat(string comando) =>
            _ = HerramientasSsh.DetectarAvisoAntipatron(comando).Should().StartWith("Sugerencia de rendimiento: Has ejecutado 'stat' vía ssh_exec. Utiliza la herramienta especializada 'ssh_stat'");

        [Theory]
        [InlineData("sed -i 's/a/b/' app.conf", "sed -i")]
        [InlineData("sed -Ei 's/a/b/' app.conf", "sed -i")]
        [InlineData("sed -i.bak 's/a/b/' app.conf", "sed -i")]
        [InlineData("sed -e 's/x/y/' -i app.conf", "sed -i")]
        [InlineData("sed --in-place 's/x/y/' app.conf", "sed -i")]
        [InlineData("sudo sed -i 's/x/y/' /etc/app.conf", "sed -i")]
        [InlineData("perl -pi -e 's/a/b/' app.conf", "perl -i")]
        [InlineData("perl -i -pe 's/a/b/' app.conf", "perl -i")]
        [InlineData("perl -i.bak -pe 's/a/b/' app.conf", "perl -i")]
        [InlineData("perl -Mstrict -pi -e 's/a/b/' app.conf", "perl -i")]
        [InlineData("perl -lpi -e 's/a/b/' app.conf", "perl -i")]
        public void EdicionEnElSitio_AvisaDeSshReplaceFileContent(string comando, string orden) =>
            _ = HerramientasSsh.DetectarAvisoAntipatron(comando).Should().StartWith($"Sugerencia de seguridad: Has editado un archivo en el sitio con '{orden}' vía ssh_exec. Utiliza la herramienta especializada 'ssh_replace_file_content'");

        [Theory]
        [InlineData("echo 'x=1' | tee config.env", "tee")]
        [InlineData("printf 'a\\n' | sudo tee /etc/app.conf > /dev/null", "tee")]
        [InlineData("echo 'linea' | tee -a notas.txt", "tee")]
        [InlineData("cat <<EOF | sudo tee /etc/x.conf\nA=1\nEOF", "tee")]
        [InlineData("cat > /etc/app.conf <<EOF\nclave=1\nEOF", "cat > archivo <<")]
        [InlineData("cat <<'EOF' >> notas.txt\nhola\nEOF", "cat > archivo <<")]
        [InlineData("cat > app.env <<< 'A=1'", "cat > archivo <<")]
        public void Escritura_AvisaDeSshWriteFile(string comando, string orden) =>
            _ = HerramientasSsh.DetectarAvisoAntipatron(comando).Should().Be($"Sugerencia de seguridad: Has escrito un archivo con '{orden}' vía ssh_exec. Utiliza la herramienta especializada 'ssh_write_file' (contenido sin problemas de comillas ni de expansión de variables, escritura atómica con candado, append=true para anexar y sudo=true para archivos de root).");

        // Lo que se deja con 'nohup … &' sigue en el grupo del terminal: el Ctrl+C de otra orden le llega (ServidorEnSegundoPlanoTests). El
        // aviso da la misma receta que la descripción de ssh_exec.
        [Theory]
        [InlineData("nohup ./servidor > servidor.log 2>&1 &")]
        [InlineData("nohup ./servidor > servidor.log 2>&1 & echo $! > servidor.pid")]
        [InlineData("PORT=3000 nohup node app.js > app.log 2>&1 &")]
        [InlineData("nohup sudo -n ./servidor > servidor.log 2>&1 &")]
        [InlineData("sudo -n nohup ./servidor &")]
        [InlineData("(nohup ./servidor > servidor.log 2>&1 &)")]
        [InlineData("mkdir -p logs; nohup ./servidor > logs/s 2>&1 & disown")]
        [InlineData("if [ -x s ]; then nohup ./s > l 2>&1 & fi")]
        public void NohupEnSegundoPlano_AvisaConLaRecetaDeSetsid(string comando) =>
            _ = HerramientasSsh.DetectarAvisoAntipatron(comando).Should().StartWith("Sugerencia de seguridad: Has dejado algo en segundo plano con 'nohup … &' vía ssh_exec.").And.EndWith("se lanza con 'setsid cmd > archivo.log 2>&1 < /dev/null &' (con sudo, 'sudo -n -b cmd > archivo.log 2>&1').");

        // Los avisos de una misma orden no se tapan: ni el de los secretos que ha leído ni el de la búsqueda por el de nohup. Repetido, uno solo.
        [Theory]
        [InlineData("nohup cat .env &", "archivo con secretos: sus valores pueden haber llegado a la respuesta")]
        [InlineData("nohup grep -rn clave /srv > r.txt 2>&1 &", "'ssh_search'")]
        [InlineData("nohup ./a > a.log & nohup ./b > b.log &", "Has dejado algo en segundo plano")]
        [InlineData("systemctl start web || nohup cat .env &", "archivo con secretos")]
        public void NohupEnSegundoPlano_NoTapaElAvisoDeLoQueHaceLaOrden(string comando, string otro)
        {
            // Act
            string? aviso = HerramientasSsh.DetectarAvisoAntipatron(comando);

            // Assert
            _ = aviso.Should().Contain(otro);
            _ = aviso!.Split("Has dejado algo en segundo plano").Should().HaveCount(2, "el de nohup se da, y una sola vez");
        }

        // Sin '&' no queda nada detrás; con setsid ya no le llega, ni con el 'timeout' de GNU, que saca a su orden del grupo del terminal; un '&'
        // sin nohup puede ser trabajo en paralelo; y lo que va entre comillas no se analiza.
        [Theory]
        [InlineData("nohup ./tarea > tarea.log 2>&1")]
        [InlineData("setsid ./servidor > servidor.log 2>&1 < /dev/null &")]
        [InlineData("nohup setsid ./servidor > servidor.log 2>&1 < /dev/null &")]
        [InlineData("setsid nohup ./servidor > servidor.log 2>&1 < /dev/null &")]
        [InlineData("timeout 100 nohup ./tarea > tarea.log 2>&1 &")]
        [InlineData("nohup timeout 100 ./tarea > tarea.log 2>&1 &")]
        [InlineData("./servidor > servidor.log 2>&1 &")]
        [InlineData("cmd1 & p1=$!; cmd2 & p2=$!; wait $p1 $p2")]
        [InlineData("echo 'nohup ./servidor &'")]
        [InlineData("nohup --help &")]
        [InlineData("nohup ./servidor --help &")]
        public void SinNohupOSinSegundoPlano_NoAvisa(string comando) =>
            _ = HerramientasSsh.DetectarAvisoAntipatron(comando).Should().BeNull();

        // RC6 (b): find con predicados que ssh_find no tiene (fechas, dueño, permisos, acciones, operadores lógicos, otro
        // tipo...) no avisa: no hay herramienta que lo sustituya; tampoco el tamaño de directorios (-size con -type d), que
        // ssh_find rechaza (tamanoMin y tamanoMax solo con tipo='file'). Con solo lo que ssh_find hace (nombre, tipo f/d,
        // profundidad, -xdev y, desde RC9, -size), sí, y el aviso nombra tamanoMin/tamanoMax.
        [Theory]
        [InlineData("find / -xdev -newer /etc/passwd")]
        [InlineData("find /var/log -mtime -1")]
        [InlineData("find . -mmin -5 -name '*.log'")]
        [InlineData("find /srv -user www-data")]
        [InlineData("find . -group adm")]
        [InlineData("find . -perm -4000 -type f")]
        [InlineData("find . -name '*.log' -exec rm {} +")]
        [InlineData("find /tmp -name '*.tmp' -delete")]
        [InlineData("find . -empty")]
        [InlineData("find . -iname readme.md")]
        [InlineData("find . -path '*/src/*.c'")]
        [InlineData("find . -regex '.*[0-9]'")]
        [InlineData("find . -name a -o -name b")]
        [InlineData("find . \\( -name a -o -name b \\)")]
        [InlineData("find . ! -name '*.o'")]
        [InlineData("find . -not -name '*.o'")]
        [InlineData("find . -type l")]
        [InlineData("find . -printf '%s %p\\n'")]
        [InlineData("find . -ls")]
        [InlineData("find . -mindepth 2 -name x")]
        [InlineData("find / -xdev -size +50M -mtime +30")]
        [InlineData("find /var -size +100M -type d")]
        [InlineData("find /var -type d -size +100M")]
        [InlineData("find /var -type f -type d -size +1M")]
        public void FindConPredicadosQueSshFindNoTiene_NoAvisa(string comando) =>
            _ = HerramientasSsh.DetectarAvisoAntipatron(comando).Should().BeNull();

        [Theory]
        [InlineData("find / -xdev -size +50M")]
        [InlineData("find . -name '*.py'")]
        [InlineData("find /etc -maxdepth 2 -type d -name 'nginx*'")]
        [InlineData("sudo find /var -type f -size +100M -print")]
        [InlineData("find -L . -mindepth 1 -name '*.service'")]
        public void FindConLoQueHaceSshFind_AvisaConElTamano(string comando) =>
            _ = HerramientasSsh.DetectarAvisoAntipatron(comando).Should().StartWith("Sugerencia de rendimiento: Has ejecutado 'find' vía ssh_exec. Utiliza la herramienta especializada 'ssh_find'").And.Contain("tamanoMin");

        // RC6 (a): una orden en una rama de respaldo ('a || cat log') solo se ejecuta si falla lo anterior, y desde aquí no se
        // sabe si falló: el aviso no afirma que se ejecutara, lo condiciona. Lo que va detrás de un '&&' o un ';' que sigue
        // a la rama ya no es de respaldo.
        [Theory]
        [InlineData("test -s app.log || cat /var/log/app.log", "ssh_read_file")]
        [InlineData("test -f x || find . -name x", "ssh_find")]
        [InlineData("systemctl status app || ls /etc/app", "ssh_list_dir")]
        [InlineData("false || grep 'error' app.log", "ssh_search")]
        [InlineData("a || b | cat x", "ssh_read_file")]
        [InlineData("systemctl start web || nohup ./servidor > servidor.log 2>&1 &", "Has dejado algo en segundo plano")]
        public void OrdenEnRamaDeRespaldo_AvisoCondicionado(string comando, string herramienta) =>
            _ = HerramientasSsh.DetectarAvisoAntipatron(comando).Should().StartWith("Solo si llegó a ejecutarse la rama de respaldo tras '||' (desde aquí no se sabe): ").And.Contain(herramienta).And.NotStartWith("Sugerencia");

        [Theory]
        [InlineData("a || b && cat x")]
        [InlineData("a || b; cat x")]
        public void TrasLaRamaDeRespaldo_AvisaComoSiempre(string comando) =>
            _ = HerramientasSsh.DetectarAvisoAntipatron(comando).Should().StartWith("Sugerencia de rendimiento: Has leído un archivo con 'cat'");

        // El cuerpo de un heredoc no son órdenes: solo cuenta la escritura, no el 'ls' ni el 'cat' de dentro.
        [Fact]
        public void HeredocConOrdenesDentro_SoloAvisaDeLaEscritura() =>
            _ = HerramientasSsh.DetectarAvisoAntipatron("cat > script.sh <<'FIN'\nls -la\ncat secreto.txt\nrg x\nFIN\nchmod +x script.sh").Should().StartWith("Sugerencia de seguridad: Has escrito un archivo con 'cat > archivo <<'").And.NotContain("ssh_list_dir").And.NotContain("ssh_read_file").And.NotContain("ssh_search");

        // Varios avisos: primero los de antes de ampliarlos (grep, find, cd) y después los demás, sin repetir.
        [Fact]
        public void VariasOrdenes_JuntaLosAvisosSinRepetir()
        {
            // Act
            string? aviso = HerramientasSsh.DetectarAvisoAntipatron("cd /srv && cat a.txt && cat b.txt; ls");

            // Assert
            _ = aviso.Should().StartWith("Sugerencia de rendimiento: Has encadenado 'cd <ruta> &&'");
            _ = aviso.Should().Contain("'ssh_read_file'").And.Contain("'ssh_list_dir'");
            _ = aviso!.Split("ssh_read_file").Should().HaveCount(2, "un solo aviso de lectura");
        }

        [Theory]
        [InlineData("journalctl -u nginx | tail -n 50")]
        [InlineData("journalctl -u nginx | tail")]
        [InlineData("docker logs app 2>&1 | tail -n 20")]
        [InlineData("git log | head -20")]
        [InlineData("head -c 16 /dev/urandom | base64")]
        [InlineData("tail -f /var/log/syslog")]
        [InlineData("tail -F app.log")]
        [InlineData("tail -fn 20 app.log")]
        [InlineData("tail --follow=name app.log")]
        [InlineData("cat app.log | grep error")]
        [InlineData("cat archivo > /dev/null")]
        [InlineData("cat a.txt b.txt > c.txt")]
        [InlineData("cat")]
        [InlineData("ls | wc -l")]
        [InlineData("ls > lista.txt")]
        [InlineData("ls -la >/dev/null 2>&1")]
        [InlineData("stat --help")]
        [InlineData("cat --help")]
        [InlineData("rg --help")]
        [InlineData("ls --version")]
        [InlineData("sed -n -E 's/^([A-Z_]+)=.*/\\1/p' .env")]
        [InlineData("sed -n 's/^\\([A-Z_]*\\)=.*/\\1/p' .env")]
        [InlineData("sed -n '/^\\[/p' config.ini")]
        [InlineData("sed 's/a/b/' archivo")]
        [InlineData("sed -n 5p app.log | wc -c")]
        [InlineData("npm run build | tee build.log")]
        [InlineData("echo 1 | sudo tee /proc/sys/vm/drop_caches")]
        [InlineData("echo hola | tee /dev/null")]
        [InlineData("systemctl status nginx 2>&1")]
        [InlineData("make > /dev/null 2>&1")]
        [InlineData("command -v rg")]
        [InlineData("echo $(cat VERSION)")]
        [InlineData("x=$(ls | wc -l); echo $x")]
        [InlineData("echo `cat VERSION`")]
        [InlineData("diff <(ls a) <(ls b)")]
        [InlineData("cat <<EOF\nls\ncat secreto\nrg x\nEOF")]
        [InlineData("python3 - <<'EOF'\nimport os\nprint(open('x').read())\nEOF")]
        [InlineData("bash -c 'cat /etc/hosts'")]
        [InlineData("# cat archivo\necho hola")]
        [InlineData("echo 'cat file; ls'")]
        [InlineData("echo \"tail -n 5 x\"")]
        [InlineData("sudo -u postgres psql -c 'select 1'")]
        [InlineData("perl -ne 'print if /-i/' app.log")]
        [InlineData("tail -100f /var/log/nginx/access.log")]
        [InlineData("tail -5F app.log")]
        [InlineData("timeout 10 tail -100f /var/log/syslog")]
        [InlineData("sudo tail -200f /var/log/auth.log")]
        [InlineData("tail -n 20 -f app.log")]
        [InlineData("perl -Mstrict -e 'print 1'")]
        [InlineData("perl -Mstrict -Mwarnings -le 'print for 1..3'")]
        [InlineData("perl -MList::Util=sum -le 'print sum(1,2,3)'")]
        [InlineData("perl -MDigest::SHA=sha256_hex -le 'print sha256_hex(q(x))'")]
        [InlineData("perl -Ilib t/basico.t")]
        [InlineData("perl -mstrict -e 'print 1'")]
        // El valor pegado de -x (directorio) y de -F (patrón) puede llevar una 'i' sin ser -i.
        [InlineData("perl -xlib instalar.sh")]
        [InlineData("perl -Fsplit -lane 'print $F[0]' datos.csv")]
        [InlineData("tail -n 20 <(docker logs web 2>&1)")]
        [InlineData("head -n 5 <(journalctl -u nginx --no-pager)")]
        [InlineData("cat <(echo hola)")]
        [InlineData("sed -n 5p <(dmesg)")]
        [InlineData("echo hola | tee >(wc -c)")]
        [InlineData("uptime # ; cat /etc/passwd")]
        [InlineData("uptime # && sed -i s/a/b/ f")]
        public void FalsoPositivo_NoAvisa(string comando) =>
            _ = HerramientasSsh.DetectarAvisoAntipatron(comando).Should().BeNull();

        // El análisis corre en cada respuesta de ssh_exec, ssh_output y ssh_input: con una entrada malformada no lanza (si
        // lanzara, la salida de ese comando quedaría ilegible) y no inventa avisos.
        [Theory]
        [InlineData("\\")]
        [InlineData("cat 2>")]
        [InlineData("&>")]
        [InlineData("cat <<")]
        [InlineData("cat <<-")]
        [InlineData("echo $(cat x")]
        [InlineData("echo `cat x")]
        [InlineData("echo \"abierta")]
        [InlineData("echo 'abierta")]
        [InlineData("|||")]
        [InlineData("&&&")]
        [InlineData(";;;")]
        [InlineData("\r")]
        [InlineData("cat <<EOF")]
        [InlineData("echo $((1+(2)")]
        [InlineData("diff <(ls")]
        [InlineData("{ ; }")]
        [InlineData("( ) ) (")]
        [InlineData("sudo -u")]
        [InlineData("env -u")]
        [InlineData("nice -n")]
        [InlineData("tail -n")]
        [InlineData("sed -e")]
        [InlineData("x=1 y=2")]
        [InlineData("!")]
        [InlineData("2>&1")]
        [InlineData(">")]
        [InlineData("<<<")]
        public void EntradaMalformada_NoLanzaNiAvisa(string comando) =>
            _ = HerramientasSsh.DetectarAvisoAntipatron(comando).Should().BeNull();

        // Opciones recursivas de grep (-r, -R, -rn, --recursive) en el texto de los argumentos: la misma respuesta que la regex
        // de antes, (?:^|\s)(?:--recursive|-[a-zA-Z]*[rR][a-zA-Z]*)\b, en textos al azar cortos (la regex es cuadrática y aquí
        // solo sirve de oráculo).
        [System.Text.RegularExpressions.GeneratedRegex(@"(?:^|\s)(?:--recursive|-[a-zA-Z]*[rR][a-zA-Z]*)\b", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
        private static partial System.Text.RegularExpressions.Regex RegexAnterior();

        [Fact]
        public void FlagRecursivoGrep_IgualQueLaRegexDeAntes()
        {
            // Arrange
            // Con los bordes de \s y \b: no separables, separador de línea, U+200D, marcas con y sin espacio, cifra árabe y '‿'.
            const string Alfabeto = "-rRnxi_5 \t=ñé.\u00A0\u2028\u200D\u0903\u0301\u0663\u203F";
            Random azar = new(20261016);
            int distintas = 0;

            // Act
            for (int n = 0; n < 200_000; n++)
            {
                char[] texto = new char[azar.Next(0, 16)];
                for (int i = 0; i < texto.Length; i++)
                    texto[i] = Alfabeto[azar.Next(Alfabeto.Length)];
                string candidato = azar.Next(10) == 0 ? " --recursive" + new string(texto) : new string(texto);
                if (HerramientasSsh.HasFlagRecursivoGrep(candidato) != RegexAnterior().IsMatch(candidato))
                    distintas++;
            }

            // Assert
            _ = distintas.Should().Be(0);
        }

        // La comprobación corre en cada respuesta de ssh_exec y ssh_output: con una opción enorme (la regex de antes tardaba 12 s
        // con 25 000 caracteres y crecía con el cuadrado), tiempo acotado. El límite es de reloj: va con las de tiempos medidos,
        // aparte y sin traza.
        [Trait("Categoria", "Tiempos")]
        [Theory]
        [InlineData(25_000)]
        [InlineData(1_000_000)]
        public void GrepConOpcionEnorme_TiempoAcotado(int letras)
        {
            // Arrange
            string comando = "cat f | grep -" + new string('r', letras) + "_ x";
            System.Diagnostics.Stopwatch reloj = System.Diagnostics.Stopwatch.StartNew();

            // Act
            string? aviso = HerramientasSsh.DetectarAvisoAntipatron(comando);

            // Assert
            reloj.Stop();
            _ = aviso.Should().BeNull();
            _ = reloj.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1));
        }
    }
}
