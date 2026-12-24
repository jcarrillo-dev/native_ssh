using FluentAssertions;
using NativeSsh.Herramientas;

namespace NativeSsh.Test.Herramientas.Antipatron
{
    // Punto 4 de la v2.5 (de la prueba en producción y la de aceptación): el detector no avisa al sacar nombres o
    // recuentos de un archivo con secretos (a), sugiere el recuento de ssh_search al contar y calla al agrupar (b), el aviso
    // de 'cd … &&' nombra la opción de directorio de cada programa (c), grep -q en la condición de una espera no avisa (d) y
    // 'ls' avisa igual filtrado con grep que solo (e).
    public sealed partial class AvisosAntipatronTests
    {
        // (a) Lo que mandan las instructions para un .env: nombres o recuentos filtrados en el servidor. El falso positivo de
        // la prueba en producción fue 'grep … .env | cut -d= -f1'.
        [Theory]
        [InlineData("grep -v '^#' .env | cut -d= -f1")]
        [InlineData("grep -v '^#' /srv/app/.env | cut -d= -f1 | sort")]
        [InlineData("cut -d= -f1 .env")]
        [InlineData("grep -c DB_ .env")]
        [InlineData("grep -l SECRET .env.production")]
        [InlineData("grep -o '^[A-Z_]*' .env")]
        [InlineData("grep -oE '^[A-Z_]+' config/app.env")]
        [InlineData("grep -q TOKEN .env && echo hay")]
        [InlineData("cat .env | cut -d= -f1")]
        [InlineData("sudo grep -c PASS /etc/shadow")]
        [InlineData("grep -L CLAVE .env.local")]
        [InlineData("rg -c KEY .env")]
        [InlineData("awk -F= '{print $1}' .env")]
        [InlineData("cut -f1 -d= .env | sort | uniq -c")]
        [InlineData("grep -v '^#' .env | wc -l")]
        [InlineData("grep -v '^#' .env | cut -d= -f1 | sort | uniq -c")]
        [InlineData("grep -v '^#' .env | cut -d= -f2 > /tmp/valores")]
        // Recuentos de awk y nombres con el separador '=' escrito de otras formas.
        [InlineData("awk 'END{print NR}' .env")]
        [InlineData("awk -F= 'END{print NR}' .env")]
        [InlineData("awk -F= '{print length($2)}' .env")]
        [InlineData("awk -F '=' '{print $1}' .env")]
        [InlineData("awk -v FS== '{print $1}' .env")]
        [InlineData("awk 'BEGIN{FS=\"=\"} {print $1}' .env")]
        [InlineData("cut -d '=' -f 1 .env")]
        [InlineData("cut --delimiter== --fields=1 .env")]
        [InlineData("sed 's/=.*//' .env")]
        [InlineData("sed -n 's/^\\([^=]*\\)=.*/\\1/p' .env")]
        [InlineData("sed -n '$=' .env")]
        [InlineData("sed -n 's/^API_KEY=..*/definida/p' .env")]
        [InlineData("cat .env | sed 's/=.*//'")]
        [InlineData("sort .env | wc -l")]
        [InlineData("grep -c KEY .e*")]
        [InlineData("grep -n KEY .env | cut -d: -f1")]
        // La comprobación de la línea de un secreto en un .env que manda el tema de secretos: no saca nada (-q).
        [InlineData("printf 'CLAVE=%s\\n' \"$PW\" | grep -qxFf - .env && echo está")]
        [InlineData("printf 'CLAVE=%s\\n' \"$PW\" | grep -qxFf - /srv/app/.env.production && echo está || echo no")]
        [InlineData("printf 'CLAVE=%s\\nCLAVE=%s\\r\\n' \"$PW\" \"$PW\" | grep -qxFf - .env && echo está")]
        public void ArchivoConSecretos_NombresORecuentos_NoAvisa(string comando) =>
            _ = HerramientasSsh.DetectarAvisoAntipatron(comando).Should().BeNull();

        // (a) Volcar un archivo con secretos sí avisa, pero no de ssh_read_file ni de ssh_search (también devolverían los
        // valores): de que sus valores han llegado a la respuesta y de cómo sacar nombres o recuentos.
        [Theory]
        [InlineData("cat .env", ".env")]
        [InlineData("grep DB_ .env", ".env")]
        [InlineData("tail -n 5 /srv/app/.env.production", "/srv/app/.env.production")]
        [InlineData("head credentials.json", "credentials.json")]
        [InlineData("sed -n 1,5p secrets.yml", "secrets.yml")]
        [InlineData("cat ~/.ssh/id_ed25519", "~/.ssh/id_ed25519")]
        // Tuberías que sacan valores (un campo distinto del 1, '=.*', líneas enteras agrupadas).
        [InlineData("cut -d= -f2 .env", ".env")]
        [InlineData("cut -d= -f1,2 .env", ".env")]
        [InlineData("grep -v '^#' .env | cut -d= -f2", ".env")]
        [InlineData("cat .env | cut -d= -f2-", ".env")]
        [InlineData("awk -F= '{print $2}' .env", ".env")]
        [InlineData("grep DB .env | awk -F= '{print $NF}'", ".env")]
        [InlineData("grep -o '=.*' .env", ".env")]
        [InlineData("grep -o 'KEY=.*' .env", ".env")]
        [InlineData("grep -oE 'TOKEN=[^ ]+' .env", ".env")]
        [InlineData("grep -v '^#' .env | sort | uniq -c", ".env")]
        [InlineData("cat .env | sort", ".env")]
        // El campo 1 solo es el nombre con el separador '='; líneas enteras con sed, sort, uniq,
        // tac, nl, strings, xxd, paste, column, '< archivo' y un glob que casa con un archivo de secretos.
        [InlineData("awk '{print $1}' .env", ".env")]
        [InlineData("cut -f1 .env", ".env")]
        [InlineData("cut -d' ' -f1 .env", ".env")]
        [InlineData("cut -d: -f1 .env", ".env")]
        [InlineData("grep KEY .env | cut -d: -f1", ".env")]
        [InlineData("cut -d= -f1 --complement .env", ".env")]
        [InlineData("awk -F: '{print $1}' .env", ".env")]
        [InlineData("awk -F= '{print}' .env", ".env")]
        [InlineData("grep -o 'KEY.*' .env", ".env")]
        [InlineData("sed -n '/KEY/p' .env", ".env")]
        [InlineData("sed 's/^/x/' .env", ".env")]
        [InlineData("sed -n 's/^[^=]*=//p' .env", ".env")]
        [InlineData("cat .env | sed 's/^export //'", ".env")]
        [InlineData("sort .env", ".env")]
        [InlineData("uniq .env", ".env")]
        [InlineData("tac .env", ".env")]
        [InlineData("nl .env", ".env")]
        [InlineData("strings .env", ".env")]
        [InlineData("xxd .env", ".env")]
        [InlineData("paste -s .env", ".env")]
        [InlineData("column -t -s= .env", ".env")]
        [InlineData("cat < .env", ".env")]
        [InlineData("< .env cat", ".env")]
        [InlineData("tr -d ' ' < .env", ".env")]
        [InlineData("cat .env | tr a-z A-Z", ".env")]
        [InlineData("cat .e*", ".e*")]
        [InlineData("cat config/*.key", "config/*.key")]
        public void ArchivoConSecretos_Volcado_AvisaDeSusValores(string comando, string archivo) =>
            _ = HerramientasSsh.DetectarAvisoAntipatron(comando).Should().StartWith($"Sugerencia de seguridad: Has volcado vía ssh_exec el contenido de '{archivo}', un archivo con secretos")
                .And.Contain("ssh_search con contar=true").And.NotContain("Utiliza la herramienta especializada 'ssh_read_file'");

        // Un patrón de grep -o anclado al principio cuyo único '=' es su último carácter, precedido
        // solo de clases de nombre, saca «NOMBRE=» y nunca el valor: no avisa (antes, el '=' bastaba para dar por volcados
        // los valores). Sin el ancla, grep -o también casa dentro del valor ('a=b=c' da 'a=' y 'b='): sigue avisando.
        [Theory]
        [InlineData("grep -oE '^[A-Za-z_][A-Za-z0-9_]*=' ~/app/.env | tr -d '='; echo ---; grep -c '' ~/app/.env")]
        [InlineData("grep -o '^[A-Z_]*=' .env")]
        [InlineData("grep -oE '^[A-Z0-9_]+=' .env")]
        [InlineData("grep -oE '^[[:alpha:]_][[:alnum:]_]*=' .env")]
        public void ArchivoConSecretos_GrepODelNombreConSuIgual_NoAvisa(string comando) =>
            _ = HerramientasSsh.DetectarAvisoAntipatron(comando).Should().BeNull();

        [Theory]
        [InlineData("grep -oE '[A-Za-z_]+=' .env")]
        [InlineData("grep -oE '^[A-Z_]+==' .env")]
        [InlineData("grep -oE '^[^=]*=' .env")]
        [InlineData("grep -oE '^.*=' .env")]
        [InlineData("grep -oE '^[A-Z_]+=[a-z]' .env")]
        public void ArchivoConSecretos_GrepOQuePuedeSacarParteDelValor_AvisaDeQuePuedenHaberLlegado(string comando) =>
            _ = HerramientasSsh.DetectarAvisoAntipatron(comando).Should().StartWith("Sugerencia de seguridad: Has volcado vía ssh_exec el contenido de '.env', un archivo con secretos: sus valores pueden haber llegado a la respuesta (compruébalo en la salida).");

        // Lo que vuelca líneas enteras no es una suposición: los valores han llegado.
        [Theory]
        [InlineData("cat .env")]
        [InlineData("grep DB_ .env")]
        [InlineData("cut -d= -f2 .env")]
        public void ArchivoConSecretos_LineasEnteras_AvisaDeQueHanLlegado(string comando) =>
            _ = HerramientasSsh.DetectarAvisoAntipatron(comando).Should().StartWith("Sugerencia de seguridad: Has volcado vía ssh_exec el contenido de '.env', un archivo con secretos: sus valores han llegado a la respuesta.");

        // (a) El patrón no es un archivo: buscar la palabra «password» o «secret» en un log no es volcar un archivo de secretos.
        [Theory]
        [InlineData("grep -i password /var/log/auth.log", "ssh_search")]
        [InlineData("grep secret app.log", "ssh_search")]
        [InlineData("rg credential src/", "ssh_search")]
        [InlineData("grep -m 5 -e password -- auth.log", "ssh_search")]
        public void PatronQueSeLlamaComoUnSecreto_NoEsUnArchivo(string comando, string herramienta) =>
            _ = HerramientasSsh.DetectarAvisoAntipatron(comando).Should().Contain(herramienta).And.NotContain("archivo con secretos");

        // (a) Con el patrón en -e, los operandos son todos archivos.
        [Fact]
        public void PatronEnE_ElArchivoDeSecretosCuenta() =>
            _ = HerramientasSsh.DetectarAvisoAntipatron("grep -e KEY .env").Should().StartWith("Sugerencia de seguridad: Has volcado vía ssh_exec el contenido de '.env'");

        [Theory]
        [InlineData(".env", true)]
        [InlineData("/srv/app/.env.production", true)]
        [InlineData("prod.env", true)]
        [InlineData(".env-local", true)]
        [InlineData("config/secrets.yml", true)]
        [InlineData("aws_credentials", true)]
        [InlineData("/etc/shadow", true)]
        [InlineData("server.key", true)]
        [InlineData("id_rsa", true)]
        [InlineData("id_rsa.pub", false)]
        [InlineData("environment.py", false)]
        [InlineData("app.log", false)]
        [InlineData("/etc/passwd", false)]
        public void IsArchivoConSecretos(string ruta, bool isEsperado) =>
            _ = HerramientasSsh.IsArchivoConSecretos(ruta).Should().Be(isEsperado);

        // (b) Contar: el recuento de ssh_search.
        [Theory]
        [InlineData("grep -c ERROR app.log")]
        [InlineData("grep -rc ERROR /var/log/app")]
        [InlineData("grep --count ERROR app.log")]
        [InlineData("grep ERROR app.log | wc -l")]
        [InlineData("grep -r ERROR logs/ | wc -l")]
        [InlineData("rg -c ERROR logs/")]
        [InlineData("rg ERROR logs/ | wc -l")]
        public void Recuento_SugiereContarDeSshSearch(string comando) =>
            _ = HerramientasSsh.DetectarAvisoAntipatron(comando).Should().StartWith("Sugerencia de rendimiento: Has contado coincidencias con").And.Contain("'ssh_search' con contar=true");

        // (b) Agrupar o contar por categorías no lo hace ssh_search: no avisa.
        [Theory]
        [InlineData("grep -o 'ERROR [A-Za-z]*' app.log | sort | uniq -c")]
        [InlineData("grep ERROR app.log | awk '{print $5}' | sort | uniq -c | sort -rn")]
        [InlineData("grep -h ERROR logs/*.log | cut -d' ' -f3 | sort | uniq -c")]
        [InlineData("rg -o 'Error: \\w+' logs/ | sort | uniq -c")]
        [InlineData("grep ERROR app.log | python3 -c 'import sys; print(len(sys.stdin.readlines()))'")]
        public void Agrupar_NoAvisa(string comando) =>
            _ = HerramientasSsh.DetectarAvisoAntipatron(comando).Should().BeNull();

        // (c) El aviso de 'cd … &&' nombra también la opción de directorio del programa.
        [Fact]
        public void CdEncadenado_NombraGitC() =>
            _ = HerramientasSsh.DetectarAvisoAntipatron("cd /srv/app && git status").Should().Contain("ssh_set_cwd").And.Contain("git -C <dir>").And.Contain("make -C <dir>");

        // (d) La comprobación de una espera, en cualquier orden de la lista de la condición.
        [Theory]
        [InlineData("until grep -q 'listo' logs/app.log; do sleep 2; done")]
        [InlineData("while ! grep -q 'listo' logs/app.log; do sleep 2; done")]
        [InlineData("until [ -f app.pid ] && grep -q 'pid' logs/app.log; do sleep 2; done")]
        [InlineData("until test -s x || grep -qs listo log; do sleep 1; done; echo ok")]
        [InlineData("if [ -f x ] && grep -q listo log; then echo si; fi")]
        [InlineData("while true; do if grep -q fin log; then break; fi; sleep 2; done")]
        public void GrepEnLaCondicion_NoAvisa(string comando) =>
            _ = HerramientasSsh.DetectarAvisoAntipatron(comando).Should().BeNull();

        // (d) Tras la condición, el cuerpo vuelve a avisar como siempre.
        [Fact]
        public void GrepEnElCuerpo_Avisa() =>
            _ = HerramientasSsh.DetectarAvisoAntipatron("if [ -f x ]; then grep -r error logs/; fi").Should().Contain("ssh_search");

        // (e) Un listado filtrado con grep (o head, sort…) sigue siendo un listado: avisa igual que 'ls' solo y que 'ls -d'.
        [Theory]
        [InlineData("ls -la /etc/nginx | grep conf")]
        [InlineData("ls -d /etc/nginx/sites-*")]
        [InlineData("ls /var/log | head -20")]
        [InlineData("ls -lt logs/ | head")]
        [InlineData("tree -L 2 | grep src")]
        public void ListadoFiltrado_Avisa(string comando) =>
            _ = HerramientasSsh.DetectarAvisoAntipatron(comando).Should().Contain("'ssh_list_dir'").And.Contain("'ssh_find'");

        // (e) Contar o actuar sobre lo listado no es un listado: no avisa.
        [Theory]
        [InlineData("ls | wc -l")]
        [InlineData("ls *.log | xargs gzip")]
        [InlineData("ls | while read f; do echo $f; done")]
        [InlineData("ls -la | grep conf > lista.txt")]
        public void ListadoQueNoLlegaAlCliente_NoAvisa(string comando) =>
            _ = HerramientasSsh.DetectarAvisoAntipatron(comando).Should().BeNull();
    }
}
