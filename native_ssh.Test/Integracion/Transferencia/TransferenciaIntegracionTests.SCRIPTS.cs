using FluentAssertions;
using NativeSsh.Herramientas;
using NativeSsh.Test.Utilidades.Procesos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Transferencia
{
    public abstract partial class TransferenciaIntegracionTests
    {
        // El script de lectura de un trozo, ejecutado con bash: un archivo que no existe da el error propio y un código distinto
        // de 0; uno que existe da exactamente los bytes del tramo. Con SIGPIPE en su valor por defecto y con SIGPIPE ignorado
        // (como lo heredan los hijos del proceso de pruebas de .NET o los canales exec de un sshd que lo ignore): dd recibía
        // entonces EPIPE al cerrar head y el tramo bueno fallaba por carrera (9 de 200), así que se lee varias veces.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ScriptLeerTrozo_ConUnArchivoQueNoExiste_FallaConSuError(bool isSigpipeIgnorado)
        {
            // Arrange
            byte[] datos = Aleatorio(3 * 65536);
            File.WriteAllBytes(Remoto("e.bin"), datos);
            string scriptBien = HerramientasSsh.ConstruirScriptLeerTrozo(Remoto("e.bin"), 65536, 70000);

            // Act
            (int codigoMal, string erroresMal, _) = EjecutarBash(HerramientasSsh.ConstruirScriptLeerTrozo(Remoto("no_existe.bin"), 0, 100), isSigpipeIgnorado);
            List<(int Codigo, string Errores, byte[] Salida)> buenos = [];
            for (int i = 0; i < RepeticionesTramo; i++)
                buenos.Add(EjecutarBash(scriptBien, isSigpipeIgnorado));

            // Assert
            _ = codigoMal.Should().NotBe(0);
            _ = erroresMal.Should().Contain("no se pudo leer el archivo de origen");
            foreach ((int codigoBien, string erroresBien, byte[] tramo) in buenos)
            {
                _ = codigoBien.Should().Be(0, erroresBien);
                _ = tramo.Should().Equal(datos[65536..(65536 + 70000)]);
            }
        }

        // Un dd sin iflag=fullblock (busybox mínimo) lee sin count= hasta que head tiene sus bytes, así que casi siempre acaba
        // por SIGPIPE o, con SIGPIPE ignorado, por EPIPE: su código no cuenta y el tramo sale bien en los dos casos; el archivo
        // que no existe sigue dando su error (comprobación previa). El dd del servidor se sustituye por uno que rechaza iflag=.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ScriptLeerTrozo_SinIflagFullblock_LeeElTramoYFallaConSuError(bool isSigpipeIgnorado)
        {
            // Arrange
            byte[] datos = Aleatorio(16 * 65536);
            File.WriteAllBytes(Remoto("e.bin"), datos);
            string sinFullblock = Remoto("sin_fullblock");
            _ = Directory.CreateDirectory(sinFullblock);
            string dd = Path.Combine(sinFullblock, "dd");
            File.WriteAllText(dd, $"#!/bin/sh\nfor a in \"$@\"; do case $a in iflag=*) echo 'dd: invalid argument' >&2; exit 1 ;; esac; done\nexec '{BashLocal.Ejecutar("command -v dd")}' \"$@\"\n");
            ArchivoEjecutable.Reinstalar(dd, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            string scriptBien = HerramientasSsh.ConstruirScriptLeerTrozo(Remoto("e.bin"), 65536, 70000);

            // Act
            (int codigoMal, string erroresMal, _) = EjecutarBash(HerramientasSsh.ConstruirScriptLeerTrozo(Remoto("no_existe.bin"), 0, 100), isSigpipeIgnorado, sinFullblock);
            List<(int Codigo, string Errores, byte[] Salida)> buenos = [];
            for (int i = 0; i < RepeticionesTramo; i++)
                buenos.Add(EjecutarBash(scriptBien, isSigpipeIgnorado, sinFullblock));

            // Assert
            _ = codigoMal.Should().NotBe(0);
            _ = erroresMal.Should().Contain("no se pudo leer el archivo de origen");
            foreach ((int codigoBien, string erroresBien, byte[] tramo) in buenos)
            {
                _ = codigoBien.Should().Be(0, erroresBien);
                _ = tramo.Should().Equal(datos[65536..(65536 + 70000)]);
            }
        }

        private const int RepeticionesTramo = 100;

        // Lanza bash con SIGPIPE en su valor por defecto (env --default-signal; el proceso de pruebas de .NET lo ignora y sus
        // hijos lo heredarían) o ignorado (env --ignore-signal), y con 'primeroEnPath' delante del PATH si se da.
        private static (int Codigo, string Errores, byte[] Salida) EjecutarBash(string script, bool isSigpipeIgnorado, string? primeroEnPath = null)
        {
            System.Diagnostics.ProcessStartInfo inicio = new("env", [isSigpipeIgnorado ? "--ignore-signal=PIPE" : "--default-signal=PIPE", "bash", "--noprofile", "--norc", "-c", script]) { RedirectStandardError = true, RedirectStandardOutput = true };
            if (primeroEnPath is not null)
                inicio.Environment["PATH"] = primeroEnPath + ":" + Environment.GetEnvironmentVariable("PATH");
            using System.Diagnostics.Process proceso = System.Diagnostics.Process.Start(inicio)!;
            Task<string> errores = proceso.StandardError.ReadToEndAsync();
            using MemoryStream salida = new();
            proceso.StandardOutput.BaseStream.CopyTo(salida);
            proceso.WaitForExit();
            return (proceso.ExitCode, errores.Result, salida.ToArray());
        }
    }
}
