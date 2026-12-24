using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.Versioning;
using FluentAssertions;
using ModelContextProtocol.Server;
using NativeSsh.Herramientas;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Herramientas.Transferencia
{
    // Los scripts y los contratos de la transferencia.
    public sealed class TransferenciaScriptsTests
    {
        // El nombre del temporal de una subida sale solo de la sesión (destino y claves) y de la ruta absoluta: otro proceso
        // de native_ssh (tras reiniciarlo) da el mismo y la subida cortada se reanuda. Valores fijos, calculados aparte (sha256
        // de «clave\0ruta», los 32 primeros hexadecimales).
        [Theory]
        [InlineData("/srv/a", "d51ad0fc797cc4eff9d2c65804afe249.parcial")]
        [InlineData("/srv/ñ", "56fb4a994e130057c04c6e4e196b12fe.parcial")]
        public void NombreParcialRemoto_EsElMismoEnCualquierProceso(string ruta, string esperado)
        {
            // Act
            string nombre = HerramientasSsh.NombreParcialRemoto("ana@10.0.0.7:22|/home/ana/.ssh/id_ed25519", ruta);

            // Assert
            _ = nombre.Should().Be(esperado);
        }

        // Observación 3: 'dd count=' cuenta lecturas, no bytes: el trozo de la bajada por exec se acota en bytes (head -c).
        [Fact]
        public void LeerTrozo_AcotaLosBytesNoLasLecturas()
        {
            // Act
            string script = HerramientasSsh.ConstruirScriptLeerTrozo("/srv/a.bin", 3 * 65536, 100_000);

            // Assert
            _ = script.Should().Contain("skip=$(( $2 / 65536 ))").And.Contain("head -c \"$3\"").And.Contain("leer_tramo '/srv/a.bin' 196608 100000");
            foreach (string linea in script.Split('\n'))
                if (linea.Contains("count=", StringComparison.Ordinal))
                    _ = linea.Should().Contain("iflag=fullblock");
        }

        // Observación 2: una línea W que no es un sha256 (64 hexadecimales) no cuenta como sha256 del servidor.
        [Theory]
        [InlineData("W \n")]
        [InlineData("W -\n")]
        [InlineData("W abc\n")]
        public void InterpretarScript_UnaLineaWQueNoEsUnSha256_NoDaSha256(string linea)
        {
            // Act
            HerramientasSsh.InformeScript informe = HerramientasSsh.InterpretarScript("H sha256sum\nS 10\n" + linea);

            // Assert
            _ = informe.HasSuma.Should().BeTrue();
            _ = informe.Sha256.Should().BeNull();
        }

        // Observación 4: el directorio de temporales remoto ajeno no se puede borrar en /var/tmp (sticky): el mensaje no dice
        // «Bórralo».
        [Fact]
        public void PrepararSubida_ElMensajeDelDirectorioAjeno_NoPideBorrarlo()
        {
            // Act
            string script = HerramientasSsh.ConstruirScriptPrepararSubida("/srv/a", "/var/tmp/native_ssh", "x.parcial", 10, 65536, isSobrescribir: false, isBarrer: false, minutos: 1440);

            // Assert
            _ = script.Should().NotContain("Bórralo").And.Contain("Pide a quien administra el servidor que lo quite");
        }

        // Observación 5: con overwrite=true, ssh_download_file sustituye un archivo de la bandeja de recepción.
        [Fact]
        public void BajarArchivo_SeAnunciaDestructiva()
        {
            // Act
            McpServerToolAttribute atributo = typeof(HerramientasSsh).GetMethod(nameof(HerramientasSsh.BajarArchivoAsync))!.GetCustomAttribute<McpServerToolAttribute>()!;

            // Assert
            _ = atributo.Destructive.Should().BeTrue();
            _ = atributo.ReadOnly.Should().BeFalse();
        }

        // Reanudar tras un corte: la descripción de cada transferencia pide repetirla con la ruta absoluta que da su error (una
        // relativa, tras ssh_disconnect o ssh_set_cwd, podría ser otro archivo), no «la misma llamada».
        [Theory]
        [InlineData(nameof(HerramientasSsh.SubirArchivoAsync), "lo subido se conserva en el servidor (/var/tmp/native_ssh-<usuario>/subidas, solo de tu usuario): repetir la llamada con la ruta absoluta que da su error reanuda y envía solo los trozos que faltan o cambiaron")]
        [InlineData(nameof(HerramientasSsh.BajarArchivoAsync), "lo bajado se conserva en la bandeja (temporal oculto en recv.parcial, junto a recv en la bandeja): repetir la llamada con la ruta absoluta que da su error reanuda y baja solo los trozos que faltan o cambiaron")]
        public void Transferencia_ReanudarPideLaRutaAbsolutaDelError(string metodo, string esperado)
        {
            // Act
            string descripcion = typeof(HerramientasSsh).GetMethod(metodo)!.GetCustomAttribute<System.ComponentModel.DescriptionAttribute>()!.Description;

            // Assert
            _ = descripcion.Should().Contain(esperado).And.NotContain("repetir la misma llamada");
        }

        // Lo que borra cada herramienta no se borra si la conexión va ya a un destino de solo lectura (o no se puede comprobar si
        // va): lo dicen sus descripciones.
        [Theory]
        [InlineData(nameof(HerramientasSsh.ReiniciarShell), "BORRA del servidor todos los archivos de salida guardados con guardarSalida en esta sesión (el directorio de cada uno de sus shells entero, también lo que un comando dejara dentro): léelos antes. Si la conexión de la sesión va a un destino de solo lectura (o no se puede comprobar si va), no borra nada: lo dicen el siguiente ssh_reset_shell y ssh_disconnect.")]
        [InlineData(nameof(HerramientasSsh.DesconectarAsync), "BORRA del servidor todos los archivos de salida guardados con guardarSalida en las sesiones que cierra (el directorio de cada shell entero, también lo que un comando dejara dentro), salvo si la conexión va a un destino de solo lectura o no se puede comprobar si va (entonces no borra nada y la respuesta lo dice): léelos antes.")]
        [InlineData(nameof(HerramientasSsh.SubirArchivoAsync), "ssh_cancel la corta y borra lo subido (no si la conexión ya cayó o va ya a un destino de solo lectura: el error dice qué queda).")]
        public void Borrados_LaDescripcionDiceQueNoSeBorraEnSoloLectura(string metodo, string esperado)
        {
            // Act
            string descripcion = typeof(HerramientasSsh).GetMethod(metodo)!.GetCustomAttribute<System.ComponentModel.DescriptionAttribute>()!.Description;

            // Assert
            _ = descripcion.Should().Contain(esperado);
        }

        // Un archivo ilegible o que desaparece da su propio error (se abre antes de dd) y el
        // código de dd se comprueba aparte (PIPESTATUS). Con iflag=fullblock lo que queda
        // tras head se vacía, para que dd no escriba en una tubería cerrada (con SIGPIPE ignorado saldría con 1 por EPIPE).
        [Fact]
        public void LeerTrozo_UnDdQueFallaDaSuPropioError()
        {
            // Act
            string script = HerramientasSsh.ConstruirScriptLeerTrozo("/srv/a.bin", 0, 100);

            // Assert
            _ = script.Should().Contain("PIPESTATUS").And.Contain("no se pudo leer el archivo de origen").And.Contain(": < \"$1\"").And.Contain("&& command cat > /dev/null )");
            foreach (string linea in script.Split('\n'))
                if (linea.Contains("iflag=fullblock 2>/dev/null |", StringComparison.Ordinal))
                    _ = linea.Should().EndWith("| ( command head -c \"$3\" && command cat > /dev/null )");
        }

        // Los sha256 de los trozos tampoco leen con un count= que cuente lecturas.
        [Fact]
        public void SumasTrozos_NoCuentaLecturas()
        {
            // Act
            string script = HerramientasSsh.ConstruirScriptComprobar("/srv/a.bin", 65536, isConTrozos: true, isOrigenBajada: true);

            // Assert
            foreach (string linea in script.Split('\n'))
                if (linea.Contains("count=", StringComparison.Ordinal))
                    _ = linea.Should().Contain("iflag=fullblock");
        }

        // El consejo para el directorio de temporales propio con ACL incluye quitarla.
        [Fact]
        public void PrepararSubida_ElConsejoDelDirectorioPropioConAcl_IncluyeQuitarla()
        {
            // Act
            string script = HerramientasSsh.ConstruirScriptPrepararSubida("/srv/a", "/var/tmp/native_ssh", "x.parcial", 10, 65536, isSobrescribir: false, isBarrer: false, minutos: 1440);

            // Assert
            _ = script.Should().Contain("setfacl -b");
        }

        // Con POSIXLY_CORRECT exportado, 'chmod 600 -- f' toma '--' por un archivo: el modo va detrás de '--'.
        [Fact]
        public void PrepararSubida_ElChmodFuncionaConPosixlyCorrect()
        {
            // Act
            string script = HerramientasSsh.ConstruirScriptPrepararSubida("/srv/a", "/var/tmp/native_ssh", "x.parcial", 10, 65536, isSobrescribir: false, isBarrer: false, minutos: 1440);

            // Assert
            _ = script.Should().NotContain("chmod 700 --").And.NotContain("chmod 600 --").And.Contain("chmod -- 700 ").And.Contain("chmod -- 600 ");
        }

        // Un chmod que falla no pasa en silencio: el temporal de subida podría quedar con una máscara heredada.
        [Theory]
        [InlineData("700", "no se pudo dejar en 0700")]
        [InlineData("600", "no se pudo dejar en 0600")]
        [Trait("Categoria", "SoloLinux")]
        [SupportedOSPlatform("linux")]
        public async Task PrepararSubida_ChmodQueFalla_DaErrorYNoSubeNada(string modo, string esperado)
        {
            // Arrange
            string directorio = Directory.CreateTempSubdirectory("ns_chmod_").FullName;
            try
            {
                string bin = Path.Combine(directorio, "bin");
                _ = Directory.CreateDirectory(bin);
                File.WriteAllText(Path.Combine(bin, "chmod"), $"#!/bin/bash\n[ \"$2\" = {modo} ] && exit 1\nexec /usr/bin/chmod \"$@\"\n");
                ArchivoEjecutable.Reinstalar(Path.Combine(bin, "chmod"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                string script = HerramientasSsh.ConstruirScriptPrepararSubida("/srv/a", Path.Combine(directorio, "ns"), "x.parcial", 10, 65536, isSobrescribir: true, isBarrer: false, minutos: 1440);
                string guion = Path.Combine(directorio, "guion.sh");
                File.WriteAllText(guion, script);
                ProcessStartInfo inicio = new("/usr/bin/bash", [guion]) { RedirectStandardOutput = true, RedirectStandardError = true };
                inicio.Environment["PATH"] = $"{bin}:/usr/bin:/bin";

                // Act
                using Process proceso = Process.Start(inicio)!;
                Task<string> salida = proceso.StandardOutput.ReadToEndAsync();
                string errores = proceso.StandardError.ReadToEnd();
                await proceso.WaitForExitAsync();

                // Assert
                _ = errores.Should().Contain(esperado);
                _ = proceso.ExitCode.Should().Be(modo == "700" ? 5 : 6);
                _ = (await salida).Should().NotContain("S 0");
            }
            finally
            {
                Directory.Delete(directorio, recursive: true);
            }
        }

        // Por el shell (MaxSessions 1) un trabajo de fondo del perfil puede escribir en la salida de
        // la orden; una línea 'D …' suya no puede pasar por el directorio de temporales. El script lo da con el nonce de la
        // petición y solo cuenta la línea con él, aunque haya otras delante o detrás.
        [Fact]
        public void PrepararSubida_ElDirectorioLlevaElNonceYSoloCuentaEsaLinea()
        {
            // Arrange
            const string Id = "0123456789abcdef0123456789abcdef";
            string script = HerramientasSsh.ConstruirScriptPrepararSubida("/srv/a", "/var/tmp/native_ssh", "x.parcial", 10, 65536, isSobrescribir: true, isBarrer: false, 60, idMarca: Id);
            string salida = $"D /tmp/falso_antes\nD {Id} /var/tmp/native_ssh-u/subidas\nD /tmp/falso_despues\nD 00000000000000000000000000000000 /tmp/otro\n";

            // Act
            HerramientasSsh.InformeScript informe = HerramientasSsh.InterpretarScript(salida, Id);

            // Assert
            _ = script.Should().Contain($"printf 'D %s %s\\n' '{Id}' \"$dir\"");
            _ = informe.Directorio.Should().Be("/var/tmp/native_ssh-u/subidas");
        }

        // Una línea S con un tamaño que no es un número no se pierde: los mensajes dicen lo que llegó, no «-1 bytes».
        [Theory]
        [InlineData("S 12x\n", "un tamaño ilegible ('12x')")]
        [InlineData("H sha256sum\n", "ningún tamaño")]
        [InlineData("S 12\n", "12 bytes")]
        public void InterpretarScript_ElTamano_SeDescribeTalComoLlego(string salida, string esperado)
        {
            // Act
            HerramientasSsh.InformeScript informe = HerramientasSsh.InterpretarScript(salida);

            // Assert
            _ = informe.DescribirTamano().Should().Be(esperado);
        }

        // La escritura volcada prepara su temporal sin mirar el destino (isComprobarDestino: false): la ruta, relativa o no,
        // solo la resuelve la colocación por el shell, así que no se resuelve contra dos directorios de trabajo distintos.
        [Fact]
        public void PrepararSubidaSinComprobarDestino_NoUsaLaRuta()
        {
            // Act
            string[] lineas = HerramientasSsh.ConstruirScriptPrepararSubida("rel/a.txt", "/var/tmp/native_ssh", "x.parcial", 10, 65536, isSobrescribir: true, isBarrer: false, minutos: 1440, isComprobarDestino: false).Split('\n');
            string[] otra = HerramientasSsh.ConstruirScriptPrepararSubida("otro/b.txt", "/var/tmp/native_ssh", "x.parcial", 10, 65536, isSobrescribir: true, isBarrer: false, minutos: 1440, isComprobarDestino: false).Split('\n');

            // Assert
            _ = lineas.Where(l => l.Contains("$destino", StringComparison.Ordinal) && l.TrimStart().StartsWith("if ", StringComparison.Ordinal)).Should().HaveCount(2)
                .And.OnlyContain(l => l.TrimStart().StartsWith("if [ 0 = 1 ] && ", StringComparison.Ordinal), "las únicas comprobaciones del destino están desactivadas");
            _ = lineas.Where(l => l.Contains("$destino", StringComparison.Ordinal) && !l.TrimStart().StartsWith("if ", StringComparison.Ordinal)).Should().OnlyContain(l => l.TrimStart().StartsWith("printf 'Error: ", StringComparison.Ordinal), "solo lo citan los errores de esas comprobaciones");
            _ = lineas.Where(l => !l.Contains("rel/a.txt", StringComparison.Ordinal)).Should().Equal(otra.Where(l => !l.Contains("otro/b.txt", StringComparison.Ordinal)), "fuera de su asignación, la ruta no cambia el script");
        }
    }
}
