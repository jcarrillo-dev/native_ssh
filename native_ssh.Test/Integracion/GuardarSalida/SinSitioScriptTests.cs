using System.Diagnostics;
using System.Runtime.Versioning;
using FluentAssertions;
using NativeSsh.Protocolo.Salida;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.GuardarSalida
{
    // Los dos scripts que miran si queda sitio donde se guardó la salida (SalidaGuardada.ScriptVistaPrevia y ScriptEspacio), en un bash
    // local con un 'stat' de mentira delante en el PATH, que solo contesta a la pregunta que hacen.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class SinSitioScriptTests : IDisposable
    {
        private readonly string _raiz = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"ns_sitio_{Guid.NewGuid():N}")).FullName;

        public void Dispose() => Directory.Delete(_raiz, recursive: true);

        // libres: lo que contesta 'stat -f' (bloques libres para la cuenta y bloques en total); vacío, falla. SIGPIPE, en su valor por
        // defecto: el proceso de pruebas de .NET lo ignora y sus hijos lo heredan.
        private (int Codigo, string Salida) Ejecutar(string script, string libres)
        {
            string falsos = Directory.CreateDirectory(Path.Combine(_raiz, "falsos")).FullName;
            string stat = Path.Combine(falsos, "stat");
            File.WriteAllText(stat, $"#!/bin/bash\n[ \"$1 $2 $3 $4\" = '-f -c %a/%b --' ] && [ -f \"$5\" ] && [ -n '{libres}' ] || exit 1\necho '{libres}'\n");
            ArchivoEjecutable.Reinstalar(stat, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            ProcessStartInfo inicio = new("/usr/bin/env", ["--default-signal=PIPE", "/usr/bin/bash", "--noprofile", "--norc", "-c", script]) { RedirectStandardOutput = true, RedirectStandardError = true };
            inicio.Environment["PATH"] = $"{falsos}:/usr/bin:/bin";
            using Process proceso = Process.Start(inicio)!;
            Task<string> errores = proceso.StandardError.ReadToEndAsync();
            string salida = proceso.StandardOutput.ReadToEnd();
            proceso.WaitForExit();
            _ = errores.Result.Should().BeEmpty();
            return (proceso.ExitCode, salida);
        }

        // Un sistema de archivos que no dice cuántos bloques tiene da 0 de 0: no se sabe, y no se avisa.
        [Theory]
        [InlineData("0/2048", false, 8)]
        [InlineData("0/2048", true, 12)]
        [InlineData("5/2048", false, 0)]
        [InlineData("5/2048", true, 4)]
        [InlineData("0/0", false, 0)]
        [InlineData("", false, 0)]
        public void VistaPrevia_ElCodigoDiceSiQuedaSitioYSiSeCorto(string libres, bool isLineaEnorme, int codigo)
        {
            // Arrange
            string archivo = Path.Combine(_raiz, "salida.out");
            File.WriteAllText(archivo, isLineaEnorme ? new string('a', 2 * 1024 * 1024) + "\n" : "uno\ndos\n");

            // Act
            (int obtenido, string salida) = Ejecutar(SalidaGuardada.ScriptVistaPrevia(archivo), libres);

            // Assert
            _ = obtenido.Should().Be(codigo);
            _ = salida.Should().StartWith(isLineaEnorme ? "aaaa" : "uno\ndos\n", "la vista previa sale igual");
        }

        [Theory]
        [InlineData("0/2048", 8)]
        [InlineData("5/2048", 0)]
        [InlineData("0/0", 0)]
        [InlineData("", 0)]
        public void SoloElEspacio_NoEnsenaNadaDelArchivo(string libres, int codigo)
        {
            // Arrange
            string archivo = Path.Combine(_raiz, "salida.out");
            File.WriteAllText(archivo, "Sc1\n");

            // Act y Assert
            _ = Ejecutar(SalidaGuardada.ScriptEspacio(archivo), libres).Should().Be((codigo, string.Empty));
        }

        // Lo que no es el archivo guardado (no está, o es un enlace) no se mira.
        [Fact]
        public void SinElArchivo_SaleCon3()
        {
            // Arrange
            string nada = Path.Combine(_raiz, "nada");
            string enlace = Path.Combine(_raiz, "enlace");
            _ = File.CreateSymbolicLink(enlace, "/etc/hostname");

            // Act y Assert
            foreach (string ruta in new[] { nada, enlace })
            {
                _ = Ejecutar(SalidaGuardada.ScriptVistaPrevia(ruta), "0/2048").Should().Be((3, string.Empty));
                _ = Ejecutar(SalidaGuardada.ScriptEspacio(ruta), "0/2048").Should().Be((3, string.Empty));
            }
        }
    }
}
