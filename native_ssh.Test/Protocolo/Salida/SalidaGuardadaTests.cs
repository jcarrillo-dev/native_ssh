using System.Runtime.Versioning;
using System.Text;
using FluentAssertions;
using NativeSsh.Buffers;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Protocolo.Salida
{
    // Las marcas que deja en el terminal un comando con guardarSalida (FiltroMarcasGuardado, SalidaGuardada), la ruta que lee
    // la vista previa y su texto.
    public sealed class SalidaGuardadaTests
    {
        private static readonly Guid Nonce = Guid.Parse("0123456789abcdef0123456789abcdef");

        private static string B64(string texto) => Convert.ToBase64String(Encoding.UTF8.GetBytes(texto));

        private static string Marca(string cuerpo, Guid? nonce = null) => $"__NSG_{nonce ?? Nonce:N}_{cuerpo}__\n";

        private static FiltroMarcasGuardado Filtro(out BufferSalida salida)
        {
            salida = new BufferSalida(1024 * 1024, TimeProvider.System);
            return new FiltroMarcasGuardado(Nonce, salida);
        }

        private static string Texto(BufferSalida salida)
        {
            byte[] datos = new byte[(int)salida.Longitud];
            _ = salida.Leer(0, datos);
            return Encoding.UTF8.GetString(datos);
        }

        // El flujo de un comando: texto, la marca A, más texto (sudo), una marca de otra petición (es texto) y la marca F.
        private static readonly Guid OtroNonce = Guid.Parse("fedcba9876543210fedcba9876543210");
        private static readonly string Ajena = Marca($"F_9_99_0", OtroNonce);
        private static readonly string Flujo = "antes" + Marca($"A_{B64("/tmp/b/s/i.out")}") + "[sudo] contraseña: " + Ajena + "medio __NS sin marca __NSG_ tampoco\n" + Marca("F_3_12_1") + "despues";
        private static readonly string FlujoSinMarcas = "antes[sudo] contraseña: " + Ajena + "medio __NS sin marca __NSG_ tampoco\ndespues";

        private static void ComprobarInforme(InformeGuardado informe)
        {
            _ = informe.Archivo.Should().Be("/tmp/b/s/i.out");
            _ = (informe.Lineas, informe.Bytes, informe.IsSinSaltoFinal, informe.IsTerminado).Should().Be((3, 12, true, true));
            _ = informe.Error.Should().BeNull();
        }

        // Las marcas de la petición no llegan al búfer y se aplican al informe; las de otra petición y lo que solo se parece
        // pasan tal cual. Igual de una vez, partido en dos trozos por cualquier byte y byte a byte.
        [Fact]
        public void Filtro_QuitaSusMarcasEnteras_AunquePartanEnCualquierByte()
        {
            byte[] flujo = Encoding.UTF8.GetBytes(Flujo);
            for (int corte = 0; corte <= flujo.Length; corte++)
            {
                // Arrange
                FiltroMarcasGuardado filtro = Filtro(out BufferSalida salida);

                // Act
                filtro.Escribir(flujo.AsSpan(0, corte));
                filtro.Escribir(flujo.AsSpan(corte));
                filtro.Vaciar();

                // Assert
                _ = Texto(salida).Should().Be(FlujoSinMarcas, $"corte en el byte {corte}");
                ComprobarInforme(filtro.Informe);
            }

            FiltroMarcasGuardado unoAUno = Filtro(out BufferSalida salidaUnoAUno);
            foreach (byte b in flujo)
                unoAUno.Escribir([b]);
            unoAUno.Vaciar();
            _ = Texto(salidaUnoAUno).Should().Be(FlujoSinMarcas);
            ComprobarInforme(unoAUno.Informe);
        }

        // En ningún momento (tras cada trozo) el búfer tiene un trozo de una marca de la petición: lo que puede serlo se
        // retiene hasta saber qué es.
        [Fact]
        public void Filtro_NingunEstadoIntermedioEnsenaUnTrozoDeMarca()
        {
            // Arrange
            FiltroMarcasGuardado filtro = Filtro(out BufferSalida salida);
            byte[] flujo = Encoding.UTF8.GetBytes(Marca($"A_{B64("/tmp/b/s/i.out")}") + Marca("F_3_12_0"));

            // Act y Assert
            foreach (byte b in flujo)
            {
                filtro.Escribir([b]);
                _ = Texto(salida).Should().BeEmpty();
            }
        }

        // Con '\r\n' (terminal con onlcr) también se quita el salto entero.
        [Fact]
        public void Filtro_SaltoCrLf_SeQuitaEntero()
        {
            // Arrange
            FiltroMarcasGuardado filtro = Filtro(out BufferSalida salida);
            string marca = Marca("F_1_2_0").Replace("\n", "\r\n", StringComparison.Ordinal);

            // Act
            filtro.Escribir(Encoding.UTF8.GetBytes(Marca($"A_{B64("/x")}") + "a" + marca[..^1]));
            filtro.Escribir(Encoding.UTF8.GetBytes(marca[^1..] + "b"));

            // Assert
            _ = Texto(salida).Should().Be("ab");
            _ = filtro.Informe.IsTerminado.Should().BeTrue();
        }

        // Sin recuento (-1: el archivo ya no estaba): líneas y bytes null, terminado.
        [Fact]
        public void Filtro_SinRecuento_LineasYBytesNull()
        {
            // Arrange
            FiltroMarcasGuardado filtro = Filtro(out _);

            // Act
            filtro.Escribir(Encoding.UTF8.GetBytes(Marca($"A_{B64("/x")}") + Marca("F_-1_-1_0")));

            // Assert
            _ = (filtro.Informe.Lineas, filtro.Informe.Bytes, filtro.Informe.IsTerminado).Should().Be((null, null, true));
        }

        // Error de la preparación (también con un campo vacío): el mensaje dice que el comando no se ejecutó, con la ruta y, en
        // el cupo, cuántos había.
        [Fact]
        public void Filtro_Error_MensajeConLaRutaYElCupo()
        {
            // Arrange
            FiltroMarcasGuardado cupo = Filtro(out _);
            FiltroMarcasGuardado ajeno = Filtro(out _);
            FiltroMarcasGuardado usuario = Filtro(out BufferSalida salidaUsuario);

            // Act
            cupo.Escribir(Encoding.UTF8.GetBytes(Marca($"E_archivos_{B64("/tmp/native_ssh-ana/abc")}_100_2048")));
            ajeno.Escribir(Encoding.UTF8.GetBytes(Marca($"E_base_{B64("/tmp/native_ssh-ana")}_0_0")));
            usuario.Escribir(Encoding.UTF8.GetBytes(Marca("E_usuario__0_0") + "x"));

            // Assert
            _ = cupo.Informe.Error.Should().StartWith("El comando NO se ejecutó").And.Contain("100 archivo(s)").And.Contain("2048 bytes").And.Contain("/tmp/native_ssh-ana/abc").And.Contain("ssh_reset_shell");
            _ = ajeno.Informe.Error.Should().Contain("'/tmp/native_ssh-ana' ya existe y no es un directorio propio con permisos 700");
            _ = usuario.Informe.Error.Should().Contain("'id -un'");
            _ = Texto(salidaUsuario).Should().Be("x");
            _ = cupo.Informe.IsTerminado.Should().BeFalse();
        }

        // El nombre de la cuenta no vale para la ruta del archivo: el error dice las causas, los caracteres que se admiten (los mismos
        // con que se lee al abrir el shell) y qué hacer. Cita el nombre que dio 'id -un' solo si llega (el script lo manda; el
        // envoltorio que no llega a lanzarlo, no): antes, sin él, unas comillas vacías.
        [Theory]
        [InlineData("", "")]
        [InlineData("otro", " (ha dado 'otro')")]
        [InlineData("a/b", " (ha dado 'a/b')")]
        public void Filtro_ErrorDeUsuario_DiceLasCausasLoQueSeAdmiteYQueHacer(string nombre, string cita)
        {
            // Arrange
            FiltroMarcasGuardado filtro = Filtro(out _);

            // Act
            filtro.Escribir(Encoding.UTF8.GetBytes(Marca($"E_usuario_{Convert.ToBase64String(Encoding.UTF8.GetBytes(nombre))}_0_0")));

            // Assert
            _ = filtro.Informe.Error.Should().Be("El comando NO se ejecutó: con guardarSalida=true su salida va a un archivo del servidor y no se pudo preparar: no se puede usar el nombre de la cuenta en la ruta del archivo: 'id -un' falló, dio un nombre con caracteres que native_ssh no admite ahí (solo letras de la a a la z, mayúsculas o minúsculas, números, '.', '_', '@' y '-') o ya no da el de cuando se abrió el shell" + cita + ". Lanza el comando sin guardarSalida o redirige tú su salida a un archivo.");
        }

        // Al terminar el comando, lo retenido: una marca de la petición cortada (con el nonce entero) se descarta; un principio
        // que no llega al nonce es texto del comando.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Filtro_Vaciar_MarcaCortadaSeDescartaYTextoSeSuelta(bool isConNonce)
        {
            // Arrange
            FiltroMarcasGuardado filtro = Filtro(out BufferSalida salida);
            string resto = isConNonce ? $"__NSG_{Nonce:N}_F_3" : "__NSG_0123";

            // Act
            filtro.Escribir(Encoding.UTF8.GetBytes("texto" + resto));
            string antes = Texto(salida);
            filtro.Vaciar();

            // Assert
            _ = antes.Should().Be("texto");
            _ = Texto(salida).Should().Be(isConNonce ? "texto" : "texto" + resto);
            _ = filtro.Informe.IsTerminado.Should().BeFalse();
        }

        // Una marca que no cuadra (otro número de campos, un carácter que no va, más larga que el tope) es texto.
        [Fact]
        public void Filtro_MarcaQueNoCuadra_EsTexto()
        {
            // Arrange
            FiltroMarcasGuardado filtro = Filtro(out BufferSalida salida);
            string dosCampos = Marca("F_3_12");
            string conEspacio = Marca("A_a b");
            string larga = Marca("A_" + new string('A', FiltroMarcasGuardado.MaxLongitudMarca + 10));

            // Act
            filtro.Escribir(Encoding.UTF8.GetBytes(dosCampos + conEspacio + larga));
            filtro.Vaciar();

            // Assert
            _ = Texto(salida).Should().Be(dosCampos + conEspacio + larga);
            _ = filtro.Informe.Archivo.Should().BeNull();
        }

        // La marca A solo avisa una vez de que el archivo se creó (la sesión lo cuenta).
        [Fact]
        public void Filtro_AlCrearArchivo_UnaVez()
        {
            // Arrange
            FiltroMarcasGuardado filtro = Filtro(out _);
            int veces = 0;
            filtro.AlCrearArchivo = () => veces++;

            // Act
            filtro.Escribir(Encoding.UTF8.GetBytes(Marca($"A_{B64("/x")}") + Marca($"A_{B64("/x")}") + Marca("F_1_1_0")));

            // Assert
            _ = veces.Should().Be(1);
        }

        // Una marca con el nonce de la petición que no es la que toca (una segunda A, una E tras la A, una F antes de la A o una
        // segunda F) la pudo imprimir el propio comando: se quita de la salida igual, pero no cambia el archivo, el recuento ni
        // el estado.
        [Fact]
        public void Filtro_MarcaFueraDeOrden_SeQuitaSinCambiarElInforme()
        {
            // Arrange
            FiltroMarcasGuardado filtro = Filtro(out BufferSalida salida);
            int veces = 0;
            filtro.AlCrearArchivo = () => veces++;
            string flujo = Marca("F_7_77_0") + "a" + Marca($"A_{B64("/tmp/b/s/i.out")}") + "b" + Marca($"A_{B64("/etc/passwd")}")
                + Marca($"E_archivo_{B64("/p")}_0_0") + "c" + Marca("F_3_12_1") + Marca("F_9_99_0") + Marca($"A_{B64("/etc/shadow")}") + "d";

            // Act
            filtro.Escribir(Encoding.UTF8.GetBytes(flujo));
            filtro.Vaciar();

            // Assert
            _ = Texto(salida).Should().Be("abcd");
            ComprobarInforme(filtro.Informe);
            _ = veces.Should().Be(1);
        }

        // Una E antes de la A (la preparación falló) sí se aplica.
        [Fact]
        public void Filtro_ErrorAntesDeLaA_SeAplica()
        {
            // Arrange
            FiltroMarcasGuardado filtro = Filtro(out _);

            // Act
            filtro.Escribir(Encoding.UTF8.GetBytes(Marca($"E_archivo_{B64("/p")}_0_0")));

            // Assert
            _ = filtro.Informe.Error.Should().Contain("'/p'");
        }

        // Solo la primera E cuenta: la del motivo concreto (la preparación), no la genérica que el envoltorio deja después si la
        // preparación no llegó a dar la ruta.
        [Fact]
        public void Filtro_SegundaE_NoCambiaElMotivo()
        {
            // Arrange
            FiltroMarcasGuardado filtro = Filtro(out _);

            // Act
            filtro.Escribir(Encoding.UTF8.GetBytes(Marca($"E_archivo_{B64("/p")}_0_0") + Marca("E_prep__0_0")));

            // Assert
            _ = filtro.Informe.Error.Should().Contain("'/p'");
        }

        [Theory]
        [InlineData("/tmp/native_ssh-ana/S/I.out", true)]
        [InlineData("/tmp/native_ssh-a.b/S/I.out", true)]
        [InlineData("/tmp/native_ssh-ana/otro/S/I.out", false)]
        [InlineData("/tmp/native_ssh-/S/I.out", false)]
        [InlineData("/tmp/native_ssh/S/I.out", false)]
        [InlineData("/etc/native_ssh-ana/S/I.out", false)]
        [InlineData("/tmp/native_ssh-ana/S/otro.out", false)]
        public void IsRutaEsperada_SoloLaDeEsteShellYEstaPeticion(string ruta, bool isEsperado)
        {
            // Arrange
            Guid shell = Guid.Parse("11111111111111111111111111111111");
            string real = ruta.Replace("/S/", $"/{shell:N}/", StringComparison.Ordinal).Replace("/I.out", "/idpeticion.out", StringComparison.Ordinal);

            // Act y Assert
            _ = SalidaGuardada.IsRutaEsperada(real, "/tmp/native_ssh", shell, "idpeticion").Should().Be(isEsperado);
        }

        // Vista previa: como mucho 5 líneas, sin ANSI ni el CR de los CRLF; una línea de más de 512 bytes, cortada con ' […]';
        // sin el salto que añade cut si el archivo entero cabe y no terminaba en salto.
        [Theory]
        [InlineData("uno\r\n\u001b[31mdos\u001b[0m\ntres\n", 3, false, "uno\ndos\ntres\n")]
        [InlineData("a\nb\n", 2, true, "a\nb")]
        [InlineData("1\n2\n3\n4\n5\n", 9, true, "1\n2\n3\n4\n5\n")]
        public void TextoVistaPrevia_LimpiaYRespetaElFinal(string vista, long lineas, bool isSinSalto, string esperado)
        {
            // Arrange
            byte[] leido = Encoding.UTF8.GetBytes(vista);

            // Act y Assert
            _ = SalidaGuardada.ComponerVistaPrevia(leido, lineas, isSinSalto, isCortadaAlFinal: false, null).Should().Be(esperado);
        }

        [Fact]
        public void TextoVistaPrevia_LineaLarga_SeCortaSinPartirUnCaracter()
        {
            // Arrange: 'a' y 'é' (2 bytes): el byte 512 es el primero de una 'é'; cut deja 513.
            byte[] linea = Encoding.UTF8.GetBytes("a" + new string('é', 256));
            byte[] leido = [.. linea, .. "\nsigue\n"u8];

            // Act
            string texto = SalidaGuardada.ComponerVistaPrevia(leido, 2, isSinSaltoFinal: false, isCortadaAlFinal: false, null);

            // Assert
            _ = texto.Should().Be("a" + new string('é', 255) + " […]\nsigue\n");
        }

        private static readonly Guid IdShell = Guid.Parse("abcdefabcdefabcdefabcdefabcdefab");
        private static readonly RutasShell Rutas = new("/usr/bin/bash", "/usr/bin/env", "/usr/bin/base64", "/usr/bin/stty", "500:5", "/usr/bin/sudo", "ana");

        // En el shell de la sesión solo quedan la preparación y el resumen, procesos limpios por las rutas medidas, y el
        // comando como literal en un "eval" con su salida anexada a la ruta literal (las comillas del comando, escapadas), dentro
        // de otro "eval" que empieza con '(( 1 )) &&' (el comando empieza con $? = 0), tras '|| (( $? != CodigoPreparada )) ||'
        // (una preparación que rechaza sale con 0 y no cierra el shell con 'set -e'); ni variables ni 'builtin'. Las marcas, con
        // el nonce partido (printf '%s_%s'): el texto no contiene ninguna entera. Nada del contenido del archivo sale por el
        // terminal: la marca final solo lleva números (no hay base64 ni head del archivo en el resumen), y los permisos se fijan
        // con chmod tras crear. (Antes, el envoltorio guardaba el comando y la ruta en variables del shell y las borraba
        // después.)
        [Fact]
        public void Envolver_ComandoComoLiteralEnElEvalConLaRutaLiteralYProcesosLimpios()
        {
            // Act
            string texto = SalidaGuardada.Envolver("echo 'a' \"b\"", Nonce, IdShell, "id", "/tmp/native_ssh", Rutas, "/usr/bin:/bin");

            // Assert
            string interior = $"(( 1 )) && \"eval\" {Comillas("echo 'a' \"b\"")} >>{Comillas($"/tmp/native_ssh-ana/{IdShell:N}/id.out")} 2>&1";
            _ = texto.Should().Contain($" || (( $? != {SalidaGuardada.CodigoPreparada} )) || \"eval\" {Comillas(interior)}; \"");
            _ = texto.Should().StartWith("\"/").And.NotContain($"__NSG_{Nonce:N}").And.NotContain("__ns_gc").And.NotContain("__ns_gf").And.NotContain("unset __ns_k");
            string resumen = texto[texto.IndexOf("_F_", StringComparison.Ordinal)..];
            _ = resumen.Should().NotContain("base64").And.NotContain("head").And.Contain("_F_%d_%d_%d__");
            _ = texto.Should().Contain("chmod -- 700 \"$b\"").And.Contain("chmod -- 700 \"$d\"").And.Contain("chmod -- 600 \"$f\"");
        }

        private static string Comillas(string texto) => "'" + texto.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

        // El nonce de las marcas solo está en los argumentos de los printf de las marcas (dentro del script de un proceso limpio):
        // ninguna variable del shell lo lleva.
        [Fact]
        public void Envolver_ElNonceSoloEstaEnLasMarcas()
        {
            // Act
            string texto = SalidaGuardada.Envolver("echo x", Nonce, IdShell, "id", "/tmp/native_ssh", Rutas, "/usr/bin:/bin");

            // Assert
            string n = Nonce.ToString("N");
            int apariciones = 0;
            for (int i = texto.IndexOf(n, StringComparison.Ordinal); i >= 0; i = texto.IndexOf(n, i + 1, StringComparison.Ordinal))
            {
                apariciones++;
                _ = texto[..i].Should().EndWith("__NSG'\\'' '\\''");
            }

            _ = apariciones.Should().BeGreaterThan(0);
        }

        // Sin el usuario de la cuenta medido al abrir no hay ruta que componer: solo la marca E con el motivo, en un proceso
        // limpio, y el comando no se evalúa.
        [Fact]
        public void Envolver_SinUsuarioMedido_SoloLaMarcaDelMotivo()
        {
            // Act
            string texto = SalidaGuardada.Envolver("echo x", Nonce, IdShell, "id", "/tmp/native_ssh", Rutas with { Usuario = null }, "/usr/bin:/bin");

            // Assert
            _ = texto.Should().Contain("_E_usuario__0_0__").And.NotContain("eval").And.NotContain("echo x");
        }

        // El barrido de 24 h del primer guardarSalida de un shell solo mira, en el base, los directorios con nombre de shell (los
        // 32 hexadecimales en minúsculas del formato "N" de su id) y sigue con el siguiente en todo lo demás: en el base puede
        // haber lo que no es de ningún shell, como la bandeja local de native_ssh contra la propia máquina. La cláusula del bucle
        // del script y su patrón, con el 'case' de un bash; por el binario lo fija BarridoGuardadosBinarioTests.
        [SupportedOSPlatform("linux")]
        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public void Envolver_ElBarridoDe24hSoloMiraLosDirectoriosConNombreDeShell()
        {
            // Arrange
            const string Inicio = "case ${x##*/} in ";
            const string Fin = ") ;; *) continue ;; esac";
            string[] nombres = ["0123456789abcdef0123456789abcdef", "0123456789ABCDEF0123456789ABCDEF", "0123456789abcdef0123456789abcde", "0123456789abcdef0123456789abcdef0", "send", "recv", "logs", "ns_prueba_ajeno_0123456789abcdef0123456789abcdef"];

            // Act
            string texto = SalidaGuardada.Envolver("echo x", Nonce, IdShell, "id", "/tmp/native_ssh", Rutas, "/usr/bin:/bin");

            // Assert
            int inicio = texto.IndexOf(Inicio, StringComparison.Ordinal);
            int fin = inicio < 0 ? -1 : texto.IndexOf(Fin, inicio, StringComparison.Ordinal);
            string patron = inicio < 0 || fin < 0 ? string.Empty : texto[(inicio + Inicio.Length)..fin];
            _ = patron.Should().NotBeEmpty("el bucle del barrido sigue con el siguiente directorio si el nombre no casa con el de un shell").And.NotContainAny("\n", ")");
            string casan = BashLocal.Ejecutar($"for x in {string.Join(' ', nombres)}; do case $x in {patron}) echo si ;; *) echo no ;; esac; done");
            _ = casan.Split('\n').Should().Equal("si", "no", "no", "no", "no", "no", "no", "no");
        }

        // Lo que cuenta ScriptLimpieza: antes de borrar, lo que queda, los shells cuyo directorio sigue y lo demás que hay en
        // ellos; null si la última línea no cuadra. Si algún directorio que sigue no se pudo listar (-1), no se sabe lo que
        // queda.
        [Theory]
        [InlineData("x\n__ns_archivos=3_0__0\n", 3, 0, 0, 0)]
        [InlineData("rm: no\n__ns_archivos=4_1_0123456789abcdef0123456789abcdef,fedcba9876543210fedcba9876543210_2\n", 4, 1, 2, 2)]
        [InlineData("\n__ns_archivos=2_2_0123456789abcdef0123456789abcdef_0", 2, 2, 1, 0)]
        [InlineData("\n__ns_archivos=0_0_0123456789abcdef0123456789abcdef_-1\n", 0, null, 1, null)]
        public void LeerRecuentoLimpieza_AntesQuedanShellsYOtros(string salida, int contados, int? quedan, int shells, int? otros)
        {
            // Act
            RecuentoLimpieza? recuento = SalidaGuardada.LeerRecuentoLimpieza(Encoding.ASCII.GetBytes(salida));

            // Assert
            _ = recuento.Should().NotBeNull();
            _ = (recuento!.Contados, recuento.Quedan, recuento.ShellsQueSiguen.Length, recuento.Otros).Should().Be((contados, quedan, shells, otros));
            if (shells > 0)
                _ = recuento.ShellsQueSiguen[0].Should().Be(Nonce);
        }

        [Theory]
        [InlineData("")]
        [InlineData("\n__ns_archivos=3\n")]
        [InlineData("\n__ns_archivos=3_x_\n")]
        [InlineData("\n__ns_archivos=3_0_noesunguid_0\n")]
        [InlineData("\n__ns_archivos=3_0_\n")]
        [InlineData("\n__ns_archivos=3_0__x\n")]
        [InlineData("\n__ns_archivos=-1_0__0\n")]
        [InlineData("\n__ns_archivos=3_0__-2\n")]
        [InlineData("\n__ns_archivos=3000000000_0__0\n")]
        [InlineData("\n__ns_archivos=99999999999999999999_0__0\n")]
        public void LeerRecuentoLimpieza_SinLineaQueCuadre_Null(string salida)
        {
            // Act
            RecuentoLimpieza? recuento = SalidaGuardada.LeerRecuentoLimpieza(Encoding.ASCII.GetBytes(salida));

            // Assert
            _ = recuento.Should().BeNull();
        }
    }
}
