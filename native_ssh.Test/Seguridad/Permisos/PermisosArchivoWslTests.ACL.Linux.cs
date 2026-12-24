using FluentAssertions;
using NativeSsh.Seguridad.Permisos;

namespace NativeSsh.Test.Seguridad.Permisos
{
    // Cómo se lee la salida del script de PowerShell que da la ACL de Windows (AclWindows.Interpretar): formato exacto,
    // SID, derechos, líneas repetidas o vacías y la salida real capturada en Windows.
    public sealed partial class PermisosArchivoWslTests
    {
        [Fact]
        public void AclWindows_Interpretar_LeeLasLineasDePowerShell()
        {
            // Act
            PermisosArchivo.AclWindows acl = PermisosArchivo.AclWindows.Interpretar($"U {Usuario}\r\nO S-1-5-32-544\r\nR 0 {Usuario} 2032127\r\nR 1 {Usuarios} 1\r\n", @"C:\k");
            PermisosArchivo.AclWindows incompleta = PermisosArchivo.AclWindows.Interpretar("R 0 S-1-1-0 1\n", @"C:\k");

            // Assert
            _ = acl.Error.Should().BeNull();
            _ = acl.Dueno.Should().Be("S-1-5-32-544");
            _ = acl.Reglas.Should().Equal(new PermisosArchivo.ReglaAclWindows(true, Usuario, 2032127), new PermisosArchivo.ReglaAclWindows(false, Usuarios, 1));
            _ = acl.DescribirAjeno(null).Should().BeNull();
            _ = incompleta.Error.Should().NotBeNull();
        }

        // Una línea 'R' de la ACL que no se entiende (derechos que no son un
        // número, o que no caben en int, un tipo que no es 0 ni 1, o con otro número de campos) ya no se descarta en silencio
        // (sería una regla que da permisos a otro y no se miraría: fallo abierto): la ACL da error con la línea.
        [Theory]
        [InlineData("R 0 S-1-1-0 x2032127")]
        [InlineData("R 0 S-1-1-0 4294967296")]
        [InlineData("R 0 S-1-1-0 2147483648")]
        [InlineData("R 2 S-1-1-0 1")]
        [InlineData("R 0 S-1-1-0")]
        [InlineData("R 0 S-1-1-0 1 extra")]
        public void AclWindows_Interpretar_UnaReglaQueNoSeEntiende_DaErrorConLaLinea(string regla)
        {
            // Act
            PermisosArchivo.AclWindows acl = PermisosArchivo.AclWindows.Interpretar($"U {Usuario}\r\nO S-1-5-32-544\r\nR 0 {Usuario} 2032127\r\n{regla}\r\n", @"C:\k");

            // Assert
            _ = acl.Error.Should().NotBeNull().And.Contain(regla);
        }

        [Fact]
        public void AclWindows_Interpretar_DerechosNegativos_SeLeen()
        {
            // Act: [int] de PowerShell da GENERIC_READ (0x80000000) como -2147483648.
            PermisosArchivo.AclWindows acl = PermisosArchivo.AclWindows.Interpretar($"U {Usuario}\nO S-1-5-32-544\nR 0 S-1-1-0 -2147483648\n", @"C:\k");

            // Assert
            _ = acl.Error.Should().BeNull();
            _ = acl.Reglas.Should().Equal(new PermisosArchivo.ReglaAclWindows(true, "S-1-1-0", int.MinValue));
        }

        // Una regla «R» cuyos derechos no son un entero (o con otro número de campos) no se puede saltar: se perdería un
        // acceso ajeno y la clave se usaría (fallo abierto). La ACL entera es un error (la clave no se usa), con la línea cruda.
        [Theory]
        [InlineData("R 0 S-1-1-0 FullControl")]
        [InlineData("R 0 S-1-1-0 99999999999")]
        [InlineData("R 0 S-1-1-0")]
        [InlineData("R 0 S-1-1-0 1 extra")]
        public void AclWindows_Interpretar_ReglaQueNoSeEntiende_EsUnError(string regla)
        {
            // Act
            PermisosArchivo.AclWindows acl = PermisosArchivo.AclWindows.Interpretar($"U {Usuario}\nO {Usuario}\n{regla}\n", @"C:\k");

            // Assert
            _ = acl.Error.Should().NotBeNull().And.Contain(regla);
            _ = acl.DescribirAjeno(null).Should().BeNull("con error no hay reglas que mirar: quien llama no usa la clave");
        }

        // Una línea cuyo primer campo no es exactamente 'U', 'O' o 'R' (en minúscula, con tabuladores,
        // un espacio duro o un BOM delante, o de otro tipo) se ignoraba: si era una regla que da acceso a otro, la clave se
        // daba por propia (fallo abierto). Ahora toda línea que no es exactamente una de las tres es un error con la línea.
        [Theory]
        [InlineData("r 0 S-1-1-0 2032127")]
        [InlineData("R\t0\tS-1-1-0\t2032127")]
        [InlineData("R\u00a00 S-1-1-0 2032127")]
        [InlineData("\uFEFFR 0 S-1-1-0 2032127")]
        [InlineData("D 0 S-1-1-0 2032127")]
        [InlineData("aviso de PowerShell")]
        [InlineData("U S-1-1-0 extra")]
        [InlineData("O")]
        public void AclWindows_Interpretar_LineaQueNoEsExactamenteUOR_EsUnError(string linea)
        {
            // Act
            PermisosArchivo.AclWindows acl = PermisosArchivo.AclWindows.Interpretar($"U {Usuario}\nO {Usuario}\n{linea}\n", @"C:\k");

            // Assert
            _ = acl.Error.Should().NotBeNull().And.Contain(linea);
        }

        // Tampoco con blancos en los extremos: se recortaban (también los de Unicode: espacio duro, U+3000, U+2028) y la línea
        // se leía como si fuera exacta. Solo se quita el '\r' del CRLF; una línea vacía (también solo con ese '\r') se salta.
        // Un SID es exactamente 'S-1-' y números separados por '-' (como SecurityIdentifier.Value): un blanco o un '\r' pegado
        // a él, otra cosa pegada ('x'), un 'S-1-' sin números o un número vacío ('--') tampoco pasan.
        [Theory]
        [InlineData("U {0}\nO {0}\n R 0 S-1-1-0 2032127\n")]
        [InlineData("U {0}\nO {0}\nR 0 S-1-1-0 2032127 \n")]
        [InlineData("U {0}\nO {0}\nR 0 S-1-1-0 2032127\t\n")]
        [InlineData("U {0}\nO {0}\n\u00a0R 0 S-1-1-0 2032127\n")]
        [InlineData("U {0}\nO {0}\n\u3000R 0 S-1-1-0 2032127\n")]
        [InlineData("U {0}\nO {0}\nR 0 S-1-1-0 2032127\u2028\n")]
        [InlineData("U {0}\nO {0}\nR 0 S-1-1-0 2032127\r\r\n")]
        [InlineData("U {0}\nO {0}\n\vR 0 S-1-1-0 2032127\n")]
        [InlineData("\tU {0}\nO {0}\n")]
        [InlineData("U {0}\nO {0}\u00a0\n")]
        [InlineData("U {0}\r\nO {0}\r\n \r\n")]
        [InlineData("U {0}\nO {0}\nR 0 S-1-1-0\r 2032127\n")]
        [InlineData("U {0}\nO {0}\nR 0 S-1-1-0\u00a0 2032127\n")]
        [InlineData("U {0}\nO {0}x\n")]
        [InlineData("U S-1-\nO {0}\n")]
        [InlineData("U {0}\nO {0}\nR 0 S-1-1--0 2032127\n")]
        public void AclWindows_Interpretar_LineaConBlancosOFormatoNoExacto_EsUnError(string plantilla)
        {
            // Arrange
            string salida = string.Format(System.Globalization.CultureInfo.InvariantCulture, plantilla, Usuario);

            // Act
            PermisosArchivo.AclWindows acl = PermisosArchivo.AclWindows.Interpretar(salida, @"C:\k");

            // Assert
            _ = acl.Error.Should().NotBeNull(salida.Replace("\u00a0", "<NBSP>", StringComparison.Ordinal));
            _ = acl.DescribirAjeno(null).Should().BeNull("con error no hay reglas que mirar: quien llama no usa la clave");
        }

        // Un número del SID con ceros a la izquierda no es la forma que da SecurityIdentifier.Value (Windows no lo emite): se
        // rechaza en vez de leerlo como otro SID distinto del que se compara. Un '0' solo sí es un número.
        [Theory]
        [InlineData("U S-1-05-21-1-2-3-1001\nO {0}\n")]
        [InlineData("U {0}\nO S-1-5-32-0544\n")]
        [InlineData("U {0}\nO {0}\nR 0 S-1-01-0 2032127\n")]
        [InlineData("U {0}\nO {0}\nR 0 S-1-5-18-00 2032127\n")]
        [InlineData("U {0}\nO {0}\nR 1 S-1-005-18 2032127\n")]
        public void AclWindows_Interpretar_SidConCerosALaIzquierda_EsUnError(string plantilla)
        {
            // Arrange
            string salida = string.Format(System.Globalization.CultureInfo.InvariantCulture, plantilla, Usuario);

            // Act
            PermisosArchivo.AclWindows acl = PermisosArchivo.AclWindows.Interpretar(salida, @"C:\k");

            // Assert
            _ = acl.Error.Should().NotBeNull(salida);
            _ = acl.DescribirAjeno(null).Should().BeNull("con error no hay reglas que mirar: quien llama no usa la clave");
        }

        [Fact]
        public void AclWindows_Interpretar_SidConCeroSolo_SeLee()
        {
            // Act: S-1-0-0 (Nadie) y S-1-5-0: un '0' solo es un número, no un cero a la izquierda.
            PermisosArchivo.AclWindows acl = PermisosArchivo.AclWindows.Interpretar($"U {Usuario}\nO {Usuario}\nR 1 S-1-0-0 1\nR 1 S-1-5-0 1\n", @"C:\k");

            // Assert
            _ = acl.Error.Should().BeNull();
            _ = acl.Reglas.Should().HaveCount(2);
        }

        [Fact]
        public void AclWindows_Interpretar_LineasVaciasConLfOCrlf_SeSaltan()
        {
            // Act
            PermisosArchivo.AclWindows acl = PermisosArchivo.AclWindows.Interpretar($"\r\nU {Usuario}\r\n\r\nO {Usuario}\n\nR 0 {Usuario} 2032127\r\n\r\n", @"C:\k");

            // Assert
            _ = acl.Error.Should().BeNull();
            _ = acl.Reglas.Should().ContainSingle();
            _ = acl.DescribirAjeno(null).Should().BeNull();
        }

        // Una línea 'U' u 'O' repetida es un error: el script escribe una de cada, y quedarse con la última dejaría decidir el
        // dueño (o el usuario con el que se compara todo) a una línea que no se esperaba.
        [Theory]
        [InlineData("U {0}\nO {0}\nO S-1-1-0\n")]
        [InlineData("U {0}\nO S-1-1-0\nO {0}\n")]
        [InlineData("U S-1-1-0\nU {0}\nO {0}\n")]
        [InlineData("U {0}\nU {0}\nO {0}\n")]
        public void AclWindows_Interpretar_UOConMasDeUnaLinea_EsUnError(string plantilla)
        {
            // Arrange
            string salida = string.Format(System.Globalization.CultureInfo.InvariantCulture, plantilla, Usuario);

            // Act
            PermisosArchivo.AclWindows acl = PermisosArchivo.AclWindows.Interpretar(salida, @"C:\k");

            // Assert
            _ = acl.Error.Should().NotBeNull(salida);
            _ = acl.DescribirAjeno(null).Should().BeNull("con error no hay reglas que mirar: quien llama no usa la clave");
        }

        // Salida real del script de la ACL (powershell.exe -EncodedCommand desde WSL, Windows 11 Pro 26300, PowerShell 5.1),
        // capturada byte a byte en una VM de pruebas el 2026-10-28, con la ACL de cada caso puesta con Set-Acl, icacls, SDDL o
        // ssh-keygen. Formato medido: ASCII sin BOM, líneas con CRLF, un espacio de separador, tipo 0/1 y derechos positivos
        // (Windows guarda los genéricos traducidos: no apareció ningún [int] negativo). De extremo a extremo, dentro de WSL,
        // native_ssh decidió lo mismo en los 20 casos.
        // denegar_todos: Interpretar acepta (solo hay una regla de denegar), pero la clave no se puede cargar: la denegación a
        // Todos alcanza también al usuario («Access to the path … is denied»).
        [Theory]
        [InlineData("heredada", "U S-1-5-21-2427020868-2960404695-1156007612-1000\r\nO S-1-5-32-544\r\nR 0 S-1-5-32-544 2032127\r\nR 0 S-1-5-18 2032127\r\nR 0 S-1-5-32-545 1179817\r\nR 0 S-1-5-11 1245631\r\n", false)] // hereda de C:\ Usuarios autenticados (modificar) y Usuarios (leer): otros usuarios la leen
        [InlineData("solo_usuario", "U S-1-5-21-2427020868-2960404695-1156007612-1000\r\nO S-1-5-32-544\r\nR 0 S-1-5-21-2427020868-2960404695-1156007612-1000 2032127\r\n", true)] // herencia quitada, solo el usuario
        [InlineData("usuario_sistema_admins", "U S-1-5-21-2427020868-2960404695-1156007612-1000\r\nO S-1-5-32-544\r\nR 0 S-1-5-18 2032127\r\nR 0 S-1-5-32-544 2032127\r\nR 0 S-1-5-21-2427020868-2960404695-1156007612-1000 2032127\r\n", true)] // usuario, SYSTEM y Administradores (la ACL que recomienda OpenSSH para Windows)
        [InlineData("todos_lectura", "U S-1-5-21-2427020868-2960404695-1156007612-1000\r\nO S-1-5-32-544\r\nR 0 S-1-1-0 1179785\r\nR 0 S-1-5-21-2427020868-2960404695-1156007612-1000 2032127\r\n", false)] // lectura para Todos (S-1-1-0)
        [InlineData("autenticados_lectura", "U S-1-5-21-2427020868-2960404695-1156007612-1000\r\nO S-1-5-32-544\r\nR 0 S-1-5-11 1179785\r\nR 0 S-1-5-21-2427020868-2960404695-1156007612-1000 2032127\r\n", false)] // lectura para Usuarios autenticados (S-1-5-11)
        [InlineData("usuarios_lectura", "U S-1-5-21-2427020868-2960404695-1156007612-1000\r\nO S-1-5-32-544\r\nR 0 S-1-5-32-545 1179785\r\nR 0 S-1-5-21-2427020868-2960404695-1156007612-1000 2032127\r\n", false)] // lectura para Usuarios (S-1-5-32-545)
        [InlineData("denegar_todos", "U S-1-5-21-2427020868-2960404695-1156007612-1000\r\nO S-1-5-32-544\r\nR 1 S-1-1-0 1179785\r\nR 0 S-1-5-21-2427020868-2960404695-1156007612-1000 2032127\r\n", true)] // denegar lectura a Todos: alcanza también al usuario, que no puede leer la clave (Access denied al cargarla); no es la ACL
        [InlineData("denegar_otro", "U S-1-5-21-2427020868-2960404695-1156007612-1000\r\nO S-1-5-32-544\r\nR 1 S-1-5-21-2427020868-2960404695-1156007612-1002 1179785\r\nR 0 S-1-5-21-2427020868-2960404695-1156007612-1000 2032127\r\n", true)] // solo una regla de denegar (otro usuario, lectura): no da acceso a nadie
        [InlineData("denegar_y_permitir", "U S-1-5-21-2427020868-2960404695-1156007612-1000\r\nO S-1-5-32-544\r\nR 1 S-1-1-0 1048854\r\nR 0 S-1-5-32-545 1179785\r\nR 0 S-1-5-21-2427020868-2960404695-1156007612-1000 2032127\r\n", false)] // denegar escritura a Todos y permitir lectura a Usuarios
        [InlineData("generico_todos", "U S-1-5-21-2427020868-2960404695-1156007612-1000\r\nO S-1-5-32-544\r\nR 0 S-1-1-0 1179785\r\nR 0 S-1-5-21-2427020868-2960404695-1156007612-1000 2032127\r\n", false)] // icacls (GR) para Todos (icacls lo traduce a FILE_GENERIC_READ, 1179785)
        [InlineData("generico_usuario", "U S-1-5-21-2427020868-2960404695-1156007612-1000\r\nO S-1-5-32-544\r\nR 0 S-1-5-21-2427020868-2960404695-1156007612-1000 2032127\r\n", true)] // icacls (GA) solo para el usuario (icacls lo traduce a control total)
        [InlineData("dueno_otro", "U S-1-5-21-2427020868-2960404695-1156007612-1000\r\nO S-1-5-21-2427020868-2960404695-1156007612-1002\r\nR 0 S-1-5-21-2427020868-2960404695-1156007612-1000 2032127\r\n", false)] // dueño: otro usuario local
        [InlineData("dueno_usuario", "U S-1-5-21-2427020868-2960404695-1156007612-1000\r\nO S-1-5-21-2427020868-2960404695-1156007612-1000\r\nR 0 S-1-5-21-2427020868-2960404695-1156007612-1000 2032127\r\n", true)] // dueño: el propio usuario
        [InlineData("todos_sincronizar", "U S-1-5-21-2427020868-2960404695-1156007612-1000\r\nO S-1-5-32-544\r\nR 0 S-1-1-0 1048576\r\nR 0 S-1-5-21-2427020868-2960404695-1156007612-1000 2032127\r\n", false)] // solo Sincronizar para Todos: no deja leer, pero el criterio es «nadie más tiene permisos» (conservador, por diseño)
        [InlineData("sshkeygen_directo", "U S-1-5-21-2427020868-2960404695-1156007612-1000\r\nO S-1-5-21-2427020868-2960404695-1156007612-1000\r\nR 0 S-1-5-18 2032127\r\nR 0 S-1-5-32-544 2032127\r\nR 0 S-1-5-21-2427020868-2960404695-1156007612-1000 1245631\r\n", true)] // la ACL que pone el ssh-keygen de Windows
        [InlineData("sddl_generico_todos", "U S-1-5-21-2427020868-2960404695-1156007612-1000\r\nO S-1-5-32-544\r\nR 0 S-1-1-0 1179785\r\nR 0 S-1-5-21-2427020868-2960404695-1156007612-1000 2032127\r\n", false)] // GENERIC_READ para Todos por SDDL (Windows lo guarda traducido: 1179785)
        [InlineData("sddl_generico_usuario", "U S-1-5-21-2427020868-2960404695-1156007612-1000\r\nO S-1-5-32-544\r\nR 0 S-1-5-18 2032127\r\nR 0 S-1-5-21-2427020868-2960404695-1156007612-1000 2032127\r\n", true)] // GENERIC_ALL para el usuario y SYSTEM por SDDL (guardado como 2032127)
        [InlineData("sddl_denegar_generico", "U S-1-5-21-2427020868-2960404695-1156007612-1000\r\nO S-1-5-32-544\r\nR 1 S-1-5-21-2427020868-2960404695-1156007612-1002 1179785\r\nR 0 S-1-5-21-2427020868-2960404695-1156007612-1000 2032127\r\n", true)] // denegar GENERIC_READ a otro (tipo 1) y control total al usuario, por SDDL
        [InlineData("condicional_usuarios", "U S-1-5-21-2427020868-2960404695-1156007612-1000\r\nO S-1-5-32-544\r\nR 0 S-1-1-0 1179785\r\nR 0 S-1-5-21-2427020868-2960404695-1156007612-1000 2032127\r\n", false)] // ACE condicional (XA) que da lectura a Todos si es miembro de Usuarios: cualquier usuario local la lee
        [InlineData("perfil_ssh", "U S-1-5-21-2427020868-2960404695-1156007612-1000\r\nO S-1-5-32-544\r\nR 0 S-1-5-18 2032127\r\nR 0 S-1-5-32-544 2032127\r\nR 0 S-1-5-21-2427020868-2960404695-1156007612-1000 2032127\r\n", true)] // en C:\Users\<usuario>\.ssh, heredada del perfil (usuario, SYSTEM, Administradores)
        public void AclWindows_Interpretar_SalidaRealDeWindows(string caso, string salida, bool isAceptada)
        {
            // Act
            PermisosArchivo.AclWindows acl = PermisosArchivo.AclWindows.Interpretar(salida, @"C:\ns_acl\" + caso);

            // Assert
            _ = acl.Error.Should().BeNull(caso);
            _ = acl.Usuario.Should().Be(UsuarioVm, caso);
            _ = (acl.DescribirAjeno(null) is null).Should().Be(isAceptada, caso);
        }
    }
}
