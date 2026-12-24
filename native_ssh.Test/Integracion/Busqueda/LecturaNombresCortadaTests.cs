using System.Diagnostics;
using System.Runtime.Versioning;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Busqueda
{
    // Un 'read' del bucle que lee los nombres de find que sale con más de 128 (aquí un TMOUT en el entorno del propio
    // script y un 'sort' lento delante) no es el fin de la lista: el script de ssh_find lo dice y la herramienta da error, no
    // la lista cortada (o vacía) como completa. El programa de los canales exec ya quita TMOUT; esto es lo que queda si algo
    // corta el 'read' igualmente. Con bash local y un 'sort' falso en el PATH.
    [Trait("Categoria", "Integracion")]
    [Trait("Categoria", "SoloLinux")]
    [SupportedOSPlatform("linux")]
    public sealed class LecturaNombresCortadaTests : IDisposable
    {
        private readonly string _raiz = Path.Combine(Path.GetTempPath(), $"ns_tmout_{Guid.NewGuid():N}");

        public LecturaNombresCortadaTests()
        {
            string datos = Directory.CreateDirectory(Path.Combine(_raiz, "datos")).FullName;
            for (int i = 1; i <= 5; i++)
                File.WriteAllText(Path.Combine(datos, $"f{i}.txt"), "x");
            string falsos = Directory.CreateDirectory(Path.Combine(_raiz, "falsos")).FullName;
            string sort = Path.Combine(falsos, "sort");
            File.WriteAllText(sort, "#!/bin/bash\nsleep 0.5\nexec /usr/bin/sort \"$@\"\n");
            ArchivoEjecutable.Reinstalar(sort, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            // Un find sin -printf (como el de busybox), lento: el script pasa al bucle de tamaños con 'stat', que espera los nombres.
            string sinPrintf = Directory.CreateDirectory(Path.Combine(_raiz, "sin-printf")).FullName;
            string find = Path.Combine(sinPrintf, "find");
            File.WriteAllText(find, "#!/bin/bash\nfor a in \"$@\"; do [ \"$a\" = -printf ] && exit 1; done\nsleep 0.5\nexec /usr/bin/find \"$@\"\n");
            ArchivoEjecutable.Reinstalar(find, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            // Un sort que muere por SIGKILL tras leer su entrada, sin escribir nada (el OOM killer, un 'kill -9').
            string muere = Directory.CreateDirectory(Path.Combine(_raiz, "sort-muere")).FullName;
            string sortMuere = Path.Combine(muere, "sort");
            File.WriteAllText(sortMuere, "#!/bin/bash\ncat >/dev/null\nkill -KILL $$\n");
            ArchivoEjecutable.Reinstalar(sortMuere, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            // Un sort que termina al momento sin leer nada: el recorte final ve el fin de la lista enseguida y no se corta; solo
            // se corta el 'read' del bucle de tamaños (sin -printf), que espera al find lento.
            string sortRapido = Directory.CreateDirectory(Path.Combine(_raiz, "sort-rapido")).FullName;
            string sortSale = Path.Combine(sortRapido, "sort");
            File.WriteAllText(sortSale, "#!/bin/bash\nexit 0\n");
            ArchivoEjecutable.Reinstalar(sortSale, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            _ = File.CreateSymbolicLink(Path.Combine(sortRapido, "find"), find);
        }

        public void Dispose()
        {
            if (Directory.Exists(_raiz))
                Directory.Delete(_raiz, recursive: true);
        }

        // El bucle de tamaños de ssh_find sin el -printf de GNU (busybox): su 'read' cortado tampoco es el fin de la lista. Con un
        // find lento, el primer nombre tarda más que el TMOUT.
        [Fact]
        public async Task FindConTamanoSinPrintf_ConElReadCortadoPorTmout_Error()
        {
            // Arrange
            string id = HerramientasSsh.CrearIdMarca();
            string ruta = Path.Combine(_raiz, "datos");
            string script = HerramientasSsh.ConstruirComandoBusquedaNombre("f*", ruta, "-type f ", 3, 100, true, id, minBytes: 0);
            ProcessStartInfo inicio = new("/usr/bin/bash", ["-c", script]) { RedirectStandardOutput = true, RedirectStandardError = true };
            inicio.Environment["TMOUT"] = "0.1";
            inicio.Environment["PATH"] = $"{Path.Combine(_raiz, "sin-printf")}:{Environment.GetEnvironmentVariable("PATH")}";

            // Act
            using Process proceso = Process.Start(inicio)!;
            Task<string> errores = proceso.StandardError.ReadToEndAsync();
            string salida = await proceso.StandardOutput.ReadToEndAsync();
            _ = proceso.WaitForExit(30_000).Should().BeTrue();
            string textoErrores = await errores;
            Exception? error = Record.Exception(() => HerramientasSsh.InterpretarBusquedaNombre(MarcasLecturaFalsas.QuitarFin(salida, id), id, "f*", ruta, 3, 100, true, isConTamano: true));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("se cortó", textoErrores);
        }

        // El aviso del bucle de tamaños cortado iba al stderr del script, fuera de lo que se recoge (solo el del recorte
        // final llegaba al error): si el recorte no se cortaba, el error de ssh_find decía lo que escribió find al quedarse sin
        // lector («Tubería rota») o nada, y no que la lista se cortó. Se fuerza con un sort que termina al momento.
        [Fact]
        public async Task FindConTamanoSinPrintf_SoloConElBucleDeTamanosCortado_ErrorConSuAviso()
        {
            // Arrange
            string id = HerramientasSsh.CrearIdMarca();
            string ruta = Path.Combine(_raiz, "datos");
            string script = HerramientasSsh.ConstruirComandoBusquedaNombre("f*", ruta, "-type f ", 3, 100, true, id, minBytes: 0);
            ProcessStartInfo inicio = new("/usr/bin/bash", ["-c", script]) { RedirectStandardOutput = true, RedirectStandardError = true };
            inicio.Environment["TMOUT"] = "0.1";
            inicio.Environment["PATH"] = $"{Path.Combine(_raiz, "sort-rapido")}:{Environment.GetEnvironmentVariable("PATH")}";

            // Act
            using Process proceso = Process.Start(inicio)!;
            Task<string> errores = proceso.StandardError.ReadToEndAsync();
            string salida = await proceso.StandardOutput.ReadToEndAsync();
            _ = proceso.WaitForExit(30_000).Should().BeTrue();
            string textoErrores = await errores;
            Exception? error = Record.Exception(() => HerramientasSsh.InterpretarBusquedaNombre(MarcasLecturaFalsas.QuitarFin(salida, id), id, "f*", ruta, 3, 100, true, isConTamano: true));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("se cortó en el servidor (read salió con el código 142", textoErrores);
        }

        // Lo que dio la suite bajo carga: el código de lectura cortada con solo lo que escribió find al quedarse sin lector.
        // El error dice que la lista se cortó, no la «Tubería rota» de find, que es su consecuencia.
        [Fact]
        public void LecturaCortadaConSoloElErrorDeFind_DiceQueSeCorto()
        {
            // Arrange
            string id = HerramientasSsh.CrearIdMarca();
            string salida = $"__NS_FIND_FALLO_{id}__99 \n/usr/bin/find: «standard output»: Tubería rota\n/usr/bin/find: error de escritura\0";

            // Act
            Exception? error = Record.Exception(() => HerramientasSsh.InterpretarBusquedaNombre(salida, id, "f*", "/srv", 3, 100, true, isConTamano: true));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("se cortó").And.Contain("no se devuelve");
        }

        // Si muere lo que lanzaba find (p. ej. su subshell por una señal), no llega ni su código ni ningún mensaje: el error no dice
        // «código )» vacío, sino que no llegó, ni que el mensaje acabara en una línea demasiado larga.
        [Fact]
        public void FindSinCodigo_ElErrorDiceQueNoLlego()
        {
            // Arrange
            string id = HerramientasSsh.CrearIdMarca();
            string salida = $"__NS_FIND_FALLO_{id}__ \0";

            // Act
            Exception? error = Record.Exception(() => HerramientasSsh.InterpretarBusquedaNombre(salida, id, "f*", "/srv", 3, 100, true));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().NotContain("código )").And.Contain("sin su código").And.Contain("no se devuelve ninguna: sin mensaje. ");
        }

        [Fact]
        public async Task Find_ConElReadCortadoPorTmout_ErrorYNoUnaListaVacia()
        {
            // Arrange
            string id = HerramientasSsh.CrearIdMarca();
            string ruta = Path.Combine(_raiz, "datos");
            string script = HerramientasSsh.ConstruirComandoBusquedaNombre("f*", ruta, "-type f ", 3, 100, true, id);
            ProcessStartInfo inicio = new("/usr/bin/bash", ["-c", script]) { RedirectStandardOutput = true, RedirectStandardError = true };
            inicio.Environment["TMOUT"] = "0.1";
            inicio.Environment["PATH"] = $"{Path.Combine(_raiz, "falsos")}:{Environment.GetEnvironmentVariable("PATH")}";

            // Act
            using Process proceso = Process.Start(inicio)!;
            Task<string> errores = proceso.StandardError.ReadToEndAsync();
            string salida = await proceso.StandardOutput.ReadToEndAsync();
            _ = proceso.WaitForExit(30_000).Should().BeTrue();
            string textoErrores = await errores;
            Exception? error = Record.Exception(() => HerramientasSsh.InterpretarBusquedaNombre(MarcasLecturaFalsas.QuitarFin(salida, id), id, "f*", ruta, 3, 100, true));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("se cortó", textoErrores);
        }

        // Un sort muerto por una señal no es una lista vacía. Antes, el script solo miraba
        // el código del bucle de nombres y ssh_find daba «no se encontraron».
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Find_ConSortMuertoPorSenal_ErrorYNoUnaListaVacia(bool isConTamano)
        {
            // Arrange
            string id = HerramientasSsh.CrearIdMarca();
            string ruta = Path.Combine(_raiz, "datos");
            string script = isConTamano
                ? HerramientasSsh.ConstruirComandoBusquedaNombre("f*", ruta, "-type f ", 3, 100, true, id, minBytes: 0)
                : HerramientasSsh.ConstruirComandoBusquedaNombre("f*", ruta, "-type f ", 3, 100, true, id);
            ProcessStartInfo inicio = new("/usr/bin/bash", ["-c", script]) { RedirectStandardOutput = true, RedirectStandardError = true };
            inicio.Environment["PATH"] = $"{Path.Combine(_raiz, "sort-muere")}:{Environment.GetEnvironmentVariable("PATH")}";

            // Act
            using Process proceso = Process.Start(inicio)!;
            Task<string> errores = proceso.StandardError.ReadToEndAsync();
            string salida = await proceso.StandardOutput.ReadToEndAsync();
            _ = proceso.WaitForExit(30_000).Should().BeTrue();
            string textoErrores = await errores;
            Exception? error = Record.Exception(() => HerramientasSsh.InterpretarBusquedaNombre(MarcasLecturaFalsas.QuitarFin(salida, id), id, "f*", ruta, 3, 100, true, isConTamano: isConTamano));

            // Assert
            _ = error.Should().BeOfType<NativeSshException>().Which.Message.Should().Contain("la ordenación de la lista murió en el servidor por la señal 9", textoErrores).And.Contain("no se devuelve");
        }
    }
}
