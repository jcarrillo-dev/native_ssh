using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // ssh_info en las cuatro distribuciones: lo que dice de cada herramienta es verdad en ese servidor. Cada sección se
    // contrasta con un oráculo independiente: lo que la herramienta hace de verdad (el motor de la última línea de ssh_search,
    // el aviso de candado de ssh_write_file) o una comprobación directa en el contenedor.
    public sealed partial class ContenedorSudoTests
    {
        // Lo guardado por ssh_info va ligado al PATH con que se sondeó. Antes del primer ssh_exec, los canales exec van con el
        // PATH sin login; al abrirse el shell, con el del login, que aquí añade (en ~/.profile) un directorio con un 'rg': la
        // búsqueda de después no usa el motor guardado (grep -P) sino el que da el PATH vigente, y ssh_info lo vuelve a comprobar.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        public async Task Info_LoGuardadoConOtroPath_NoSeUsaYSeVuelveAComprobar(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh herramientas = entorno.Herramientas();
            string perfil = entorno.Servidor.ComoUsuario("for f in .bash_profile .bash_login .profile; do [ -e \"$f\" ] && { echo \"$f\"; exit 0; }; done; echo .profile").Trim();
            _ = entorno.Servidor.ComoUsuario("[ ! -e \"$1\" ] || cp -p \"$1\" ~/.ns_info_perfil; mkdir -p ~/.ns_info_rg && printf '#!/bin/sh\\nexit 1\\n' > ~/.ns_info_rg/rg && chmod +x ~/.ns_info_rg/rg && printf '%s\\n' 'PATH=\"$HOME/.ns_info_rg:$PATH\"' >> \"$1\"", perfil);
            try
            {
                // Act
                string antes = await herramientas.InformarHerramientaAsync(entorno.Destino, herramienta: "ssh_search");
                ResultadoComando exec = await herramientas.EjecutarAsync(entorno.Destino, "command -v rg", esperarSegundos: 30).ComoComando();
                string busqueda = await herramientas.BuscarAsync(entorno.Destino, "root", "/etc/passwd");
                string despues = await herramientas.InformarHerramientaAsync(entorno.Destino);

                // Assert
                salida.WriteLine($"--- antes\n{antes}\n--- exec\n{exec.Salida}\n--- busqueda\n{busqueda}\n--- despues\n{despues}");
                _ = antes.Should().Contain("): grep -P (PCRE");
                _ = exec.Salida.Should().Contain("/.ns_info_rg/rg");
                _ = busqueda.Should().EndWith("[motor: rg]", "con el shell abierto, el rg del login está en el PATH de los canales exec");
                _ = despues.Should().Contain("ssh_search (recién comprobado, ").And.Contain("): rg (vacío): regex de Rust");
            }
            finally
            {
                _ = entorno.Servidor.ComoUsuario("if [ -e ~/.ns_info_perfil ]; then cp -p ~/.ns_info_perfil \"$1\" && rm -f ~/.ns_info_perfil; else rm -f \"$1\"; fi; rm -f ~/.ns_info_rg/rg; rmdir ~/.ns_info_rg", perfil);
            }
        }

        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.Alpine)]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        public async Task Info_CadaSeccionEsVerdadEnLaDistribucion(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh herramientas = entorno.Herramientas();
            string archivo = $"{entorno.DirectorioUsuario}/info.txt";
            bool isFindGnu = entorno.Servidor.ComoUsuario("find . -maxdepth 0 -printf '' >/dev/null 2>&1 && echo si || echo no").Trim() == "si";
            bool isSha256sum = entorno.Servidor.ComoUsuario("command -v sha256sum >/dev/null 2>&1 && echo si || echo no").Trim() == "si";
            bool isTimeout = entorno.Servidor.ComoUsuario("command -v timeout >/dev/null 2>&1 && echo si || echo no").Trim() == "si";
            bool isStatGnu = entorno.Servidor.ComoUsuario("stat --version 2>/dev/null | head -n 1").Contains("GNU", StringComparison.Ordinal);

            // Act
            string info = await herramientas.InformarHerramientaAsync(entorno.Destino, detalle: true);
            string busqueda = await herramientas.BuscarAsync(entorno.Destino, "root", "/etc/passwd");
            ResultadoEscritura escritura = await herramientas.EscribirArchivoAsync(entorno.Destino, archivo, "uno\n");
            ResultadoEscritura sobrescritura = await herramientas.EscribirArchivoAsync(entorno.Destino, archivo, "dos\n", overwrite: true);

            // Assert
            salida.WriteLine(info);
            string motor = busqueda[(busqueda.LastIndexOf("[motor: ", StringComparison.Ordinal) + 8)..].TrimEnd(']', '\n');
            string seccionBusqueda = Seccion(info, "ssh_search (");
            _ = motor switch
            {
                "rg" => seccionBusqueda.Should().Contain("): rg «"),
                "grep -P" => seccionBusqueda.Should().Contain("): grep -P (PCRE"),
                "grep -E" => isFindGnu ? seccionBusqueda.Should().Contain("): grep -E (ERE") : seccionBusqueda.Should().Contain("recorrido con find y grep -E"),
                _ => throw new InvalidOperationException($"motor inesperado: {motor}")
            };
            _ = Seccion(info, "ssh_find, ssh_list_dir (").Should().Contain(isFindGnu ? "find de GNU «" : "find sin -printf");
            _ = Seccion(info, "ssh_read_file, ssh_stat (").Should().Contain(isStatGnu ? "ssh_stat con 'stat -c' (GNU o compatible)" : "ssh_stat con 'stat -c' (de busybox)");
            _ = Seccion(info, "ssh_upload_file, ssh_download_file (").Should().Contain(isSha256sum ? "verificadas con sha256sum" : "verificadas con el sha256sum de busybox");
            _ = escritura.Mensaje.Should().NotContain("sin exclusión", "el oráculo del candado: la escritura lo tomó");
            _ = Seccion(info, "ssh_write_file, ssh_replace_file_content (").Should().Contain("con candado (")
                .And.Contain(sobrescritura.IsAtomica ? "sobrescritura atómica" : "sobrescriben en el sitio (no atómico)", "el oráculo: la sobrescritura de un archivo propio fue atómica o no");
            _ = Seccion(info, "ssh_exec, ssh_input, ssh_output, ssh_cancel, ssh_set_cwd (").Should().Contain(isTimeout ? "acotan su plazo con timeout" : "vigilante en bash");
            _ = Seccion(info, "sistema (").Should().Contain(distro == ContenedorSudo.Alpine ? "busybox «" : "sin busybox").And.Contain("contenedor «podman»").And.Contain("solo lectura: no");
        }

        // Con un ~/.bashrc ruidoso: lo que escribe antes de la orden no entra en ssh_info (el programa de los canales exec lo
        // recorta hasta su marca), y lo que escribe después es un error que nombra la causa, nunca datos del sondeo.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian, "echo ruido-FALSO", false)]
        [InlineData(ContenedorSudo.Ubi, "echo ruido-FALSO", false)]
        [InlineData(ContenedorSudo.Debian, "trap 'echo adios-FALSO' EXIT", true)]
        [InlineData(ContenedorSudo.CentOs, "trap 'echo adios-FALSO' EXIT", true)]
        public async Task Info_ConPerfilRuidoso_NoMezclaElRuido(string distro, string linea, bool isError)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh herramientas = entorno.Herramientas();
            RomperBashrc(entorno, linea);
            try
            {
                // Act
                string resultado = await IntentoAsync(() => herramientas.InformarHerramientaAsync(entorno.Destino, detalle: true));

                // Assert
                salida.WriteLine(resultado);
                _ = resultado.Should().NotContain("FALSO").And.NotContain("__NS_");
                _ = isError
                    ? resultado.Should().StartWith("ERROR: ").And.Contain("escribe en la salida después de la orden")
                    : resultado.Should().Contain("\nssh_search (recién comprobado, ");
            }
            finally
            {
                RestaurarBashrc(entorno);
            }
        }

        // La sección de 'cabecera' (desde su línea hasta la siguiente que no es de detalle).
        private static string Seccion(string info, string cabecera)
        {
            int inicio = info.IndexOf("\n" + cabecera, StringComparison.Ordinal);
            _ = inicio.Should().BeGreaterThanOrEqualTo(0, "falta la sección {0}", cabecera);
            int fin = inicio + 1;
            do
                fin = info.IndexOf('\n', fin + 1);
            while (fin >= 0 && info.AsSpan(fin + 1).StartsWith("  - "));
            return fin < 0 ? info[(inicio + 1)..] : info[(inicio + 1)..fin];
        }
    }
}
