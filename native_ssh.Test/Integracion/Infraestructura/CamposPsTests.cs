using FluentAssertions;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Integracion.Infraestructura
{
    // La lectura de la salida de ps en las utilidades de las pruebas (táctica de trinchera): un número que no cabe en int o
    // que no es un número no se salta ni se esconde; la prueba falla con el valor, la línea cruda, la salida entera, la
    // orden y la carga, guardados también en un archivo, y dice si el número son dos pids pegados de la misma salida.
    public sealed class CamposPsTests
    {
        private const string Orden = "ps -e -o pid=,pgid=,stat=,args=";

        [Fact]
        public void LeerPs_SalidaNormal_DaPidGrupoEstadoYOrden()
        {
            // Act
            List<(int Pid, int Grupo, string Estado, string Orden)> procesos = ProcesosAnotados.LeerPs("      1       1 Ss   /sbin/init\n4187630    3277 S<+  wl-copy --primary\n", Orden);

            // Assert
            _ = procesos.Should().Equal((1, 1, "Ss", "/sbin/init"), (4187630, 3277, "S<+", "wl-copy --primary"));
        }

        [Fact]
        public void LeerPs_PidYPgidPegados_FallaConElDiagnosticoYLasDosMitades()
        {
            // Arrange: la primera hipótesis de la OverflowException de LeerPs: el pid de 7 cifras y el pgid pegados, sin espacio entre las columnas.
            const string Salida = "4187630    3277 S<+  wl-copy\n4187641 41876303277 S<+  wl-copy --primary\n";

            // Act
            InvalidDataException fallo = FluentActions.Invoking(() => ProcesosAnotados.LeerPs(Salida, Orden)).Should().Throw<InvalidDataException>().Which;

            // Assert
            _ = fallo.Message.Should().Contain("el campo pgid no cabe en int: 41876303277 (11 cifras)")
                .And.Contain("Línea cruda: \"4187641 41876303277 S<+  wl-copy --primary\"")
                .And.Contain("Orden: " + Orden)
                .And.Contain("Carga (/proc/loadavg): ")
                .And.Contain("Partido en dos (las dos mitades como pids o pgids de la misma salida): 4187630 + 3277; ")
                .And.Contain("Salida entera (").And.Contain(Salida);
            string ruta = fallo.Message[(fallo.Message.LastIndexOf("Diagnóstico guardado en ", StringComparison.Ordinal) + "Diagnóstico guardado en ".Length)..];
            _ = File.ReadAllText(ruta).Should().Contain("41876303277").And.Contain(Salida);
            File.Delete(ruta);
        }

        [Fact]
        public void LeerPs_ProcesoMuriendoConGrupoMenosUno_DaGrupoMenosUnoYNoEstaVivo()
        {
            // Arrange: la causa de esa OverflowException, medida con carga alta: un proceso que está muriendo sale con el pgid -1 escrito
            // como entero sin signo de 32 bits, con el estado X o, un instante antes, con el que tenía.
            const string Salida = "1906983 1334849 R<   /bin/true\n1907000 4294967295 X<+ [true]\n712959 4294967295 R<+ [ssh]\n";

            // Act
            List<(int Pid, int Grupo, string Estado, string Orden)> procesos = ProcesosAnotados.LeerPs(Salida, Orden);

            // Assert
            _ = procesos.Should().Equal((1906983, 1334849, "R<", "/bin/true"), (1907000, -1, "X<+", "[true]"), (712959, -1, "R<+", "[ssh]"));
            _ = ProcesosAnotados.IsVivo("X<+", -1).Should().BeFalse();
            _ = ProcesosAnotados.IsVivo("R<+", -1).Should().BeFalse();
            _ = ProcesosAnotados.IsVivo("Z", 1334849).Should().BeFalse();
            _ = ProcesosAnotados.IsVivo("S<+", 1334849).Should().BeTrue();
        }

        [Theory]
        [InlineData("1907000 4294967296 X<+ [true]", "el campo pgid no cabe en int: 4294967296")]
        [InlineData("1907000 4294967294 S<+ [true]", "el campo pgid no cabe en int: 4294967294")]
        public void LeerPs_GrupoEnormeQueNoEsElDeUnProcesoMuriendo_Falla(string linea, string esperado)
        {
            // Act
            InvalidDataException fallo = FluentActions.Invoking(() => ProcesosAnotados.LeerPs(linea + "\n", Orden)).Should().Throw<InvalidDataException>().Which;

            // Assert
            _ = fallo.Message.Should().Contain(esperado);
            File.Delete(fallo.Message[(fallo.Message.LastIndexOf("Diagnóstico guardado en ", StringComparison.Ordinal) + "Diagnóstico guardado en ".Length)..]);
        }

        [Theory]
        [InlineData("123456789012345678901234", "no cabe en int ni en long: 1.2345678901234569E+23 (24 cifras)")]
        [InlineData("12x", "no es un número: \"12x\"")]
        [InlineData("-5", "no es un número: \"-5\"")]
        public void Entero_ValorRaro_FallaConElValor(string campo, string esperado)
        {
            // Act
            InvalidDataException fallo = FluentActions.Invoking(() => CamposPs.Entero(campo, "pgid", "1 " + campo, "1 " + campo, Orden)).Should().Throw<InvalidDataException>().Which;

            // Assert
            _ = fallo.Message.Should().Contain("el campo pgid " + esperado);
            File.Delete(fallo.Message[(fallo.Message.LastIndexOf("Diagnóstico guardado en ", StringComparison.Ordinal) + "Diagnóstico guardado en ".Length)..]);
        }

        [Fact]
        public void LeerPs_LineaSinCampos_Falla()
        {
            // Act
            InvalidDataException fallo = FluentActions.Invoking(() => ProcesosAnotados.LeerPs("      1       1 Ss   /sbin/init\n   42\n", Orden)).Should().Throw<InvalidDataException>().Which;

            // Assert
            _ = fallo.Message.Should().Contain("la línea tiene 1 campos").And.Contain("Línea cruda: \"   42\"");
            File.Delete(fallo.Message[(fallo.Message.LastIndexOf("Diagnóstico guardado en ", StringComparison.Ordinal) + "Diagnóstico guardado en ".Length)..]);
        }

        [Fact]
        [Trait("Categoria", "SoloLinux")]
        public void LeerPs_SalidaRealDePs_SeLeeEntera()
        {
            // Act: la salida de ps de ahora mismo, con los pids de esta máquina (aquí, de hasta 7 cifras).
            string salida = BashLocal.Ejecutar(Orden);
            List<(int Pid, int Grupo, string Estado, string Orden)> procesos = ProcesosAnotados.LeerPs(salida, Orden);

            // Assert
            _ = procesos.Should().HaveCount(salida.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
            _ = procesos.Should().Contain(p => p.Pid == Environment.ProcessId);
        }
    }
}
