using FluentAssertions;
using System.Linq;
using System.Text;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Test.Utilidades;
using NativeSsh.Test.Utilidades.Procesos;

namespace NativeSsh.Test.Herramientas
{
    public sealed partial class HerramientasSshTests
    {
        // La validación de ssh_set_cwd no termina: el error lleva lo que escribió (ssh_output no da la salida de una petición
        // interna).
        [Fact]
        public async Task SetCwd_ValidacionConTiempoAgotado_DaLaSalidaDelScript()
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() => HerramientasConTimeoutCorto().FijarDirectorioAsync("servidor", "/srv/colgado_cwd"))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().StartWith("La operación no se completó (estado: TiempoAgotado;").And.Contain(" Salida del script: parcial");
        }

        [Fact]
        public async Task SetCwd_LoGuardaEnLaSesionYLosCanalesExecLoRecibenExplicitamente()
        {
            // Act
            _ = await _herramientas.FijarDirectorioAsync("servidor", "/var/www/proyecto");
            _ = await _herramientas.LeerArchivoAsync("servidor", "archivo.txt", 1, 3);
            string conDirectorio = ScriptExec.Decodificar(_fabrica.Ultima!.ComandosExec.Last());
            _ = await _herramientas.FijarDirectorioAsync("servidor", "");
            _ = await _herramientas.LeerArchivoAsync("servidor", "archivo.txt", 1, 3);
            string sinDirectorio = ScriptExec.Decodificar(_fabrica.Ultima!.ComandosExec.Last());

            // Assert
            // La lectura de una ruta relativa exige el directorio: si no se puede entrar en él, no va a $HOME. Sin directorio
            // fijado, el directorio es el $HOME que capturó el shell (abierto por ssh_set_cwd), con la misma exigencia.
            _ = conDirectorio.Should().StartWith("export __NS_CWD='/var/www/proyecto'\ncommand cd -- \"$__NS_CWD\" 2>/dev/null || { if command [ -e \"$__NS_CWD\" ];");
            _ = sinDirectorio.Should().StartWith("export __NS_CWD='/home/ana'\ncommand cd -- \"$__NS_CWD\" 2>/dev/null || { if command [ -e \"$__NS_CWD\" ];");
            _ = _gestor.ListarSesiones().Single().DirectorioTrabajo.Should().BeNull();
        }

        // El directorio no vive en el shell: el shell nuevo no recibe nada al abrirse y su primer comando corre en el
        // directorio de native_ssh porque lo lleva su envío (E entra en él y V lo comprueba).
        [Fact]
        public async Task SetCwd_AlRecrearElShell_ElPrimerComandoCorreEnElDirectorio()
        {
            // Arrange
            _ = await _herramientas.FijarDirectorioAsync("servidor", "/var/www/proyecto");

            // Act
            _ = _herramientas.ReiniciarShell("servidor");
            _ = await _herramientas.EjecutarAsync("servidor", "hola").ComoComando();

            // Assert
            ConexionFalsa conexion = _fabrica.Ultima!;
            _ = conexion.ShellsAbiertos.Should().Be(2);
            _ = conexion.CanalActual!.Capturas.Should().ContainSingle().Which.Should().NotContain("__NS_CWD").And.NotContain("; command cd ");
            _ = conexion.ComandosConDirectorio.Last().Should().Be("[en /var/www/proyecto]\nhola");
        }

        [Fact]
        public void ExtraerDirectorioMarcado_ConRuidoAlrededor_DevuelveLaRutaExacta()
        {
            // Arrange: CRLF, LS y espacio dentro y al final del nombre; el terminal añade sus propios CRLF.
            string directorio = "/tmp/d\r\ne\u2028 ";
            string salida = $"aviso\r\n__NS_CWD_{IdMarcas}__ {Convert.ToBase64String(Encoding.UTF8.GetBytes(directorio))}\r\notro\n";

            // Act & Assert
            _ = HerramientasSsh.ExtraerDirectorioMarcado(salida, IdMarcas).Should().Be(directorio);
        }

        public static TheoryData<string, string> SalidasDeDirectorioInvalidas => new()
        {
            { "/tmp/trabajo\n", "(marcas: 0)" },
            { "__NS_CWD_ffffffffffffffffffffffffffffffff__ L3RtcA==\n", "(marcas: 0)" },
            { $"__NS_CWD_{IdMarcas}__ L3RtcA==\n__NS_CWD_{IdMarcas}__ L3RtcA==\n", "(marcas: 2)" },
            { $"__NS_CWD_{IdMarcas}__ L3RtcA\n", "no es base64" },
            { $"__NS_CWD_{IdMarcas}__ {Convert.ToBase64String([0x2F, 0xFF])}\n", "UTF-8" },
            { $"__NS_CWD_{IdMarcas}__ {Convert.ToBase64String("tmp"u8)}\n", "no es absoluta" },
        };

        [Theory]
        [MemberData(nameof(SalidasDeDirectorioInvalidas))]
        public void ExtraerDirectorioMarcado_SalidaSinRutaValida_LanzaSinFijarNada(string salida, string mensajeEsperado)
        {
            // Act
            NativeSshException error = FluentActions.Invoking(() => HerramientasSsh.ExtraerDirectorioMarcado(salida, IdMarcas))
                .Should().Throw<NativeSshException>().Which;

            // Assert
            _ = error.Message.Should().Contain(mensajeEsperado).And.Contain("No se ha cambiado el directorio de trabajo.");
        }

        // La descripción de ssh_set_cwd (la herramienta y su parámetro) no puede prometer que null vuelve a $HOME: se rechaza;
        // solo "" lo hace.
        [Fact]
        public void DescripcionSetCwd_NoDiceQueNullVuelveAHome()
        {
            // Arrange
            System.Reflection.MethodInfo metodo = typeof(HerramientasSsh).GetMethod(nameof(HerramientasSsh.FijarDirectorioAsync))!;

            // Act
            string herramienta = System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.ComponentModel.DescriptionAttribute>(metodo)!.Description;
            string parametro = System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.ComponentModel.DescriptionAttribute>(metodo.GetParameters().Single(p => p.Name == "ruta"))!.Description;

            // Assert
            _ = herramienta.Should().NotContain("null").And.Contain("ruta \"\"");
            _ = parametro.Should().NotContain("null").And.Contain("Obligatoria");
        }

        [Fact]
        public async Task SetCwd_RutaVacia_RestableceHome()
        {
            // Act
            ResultadoDirectorioTrabajo resultado = await _herramientas.FijarDirectorioAsync("servidor", "");

            // Assert
            _ = resultado.Should().Be(new ResultadoDirectorioTrabajo("ana@servidor:22", null, "Directorio de trabajo persistente restablecido a $HOME (~)."));
            _ = _fabrica.Ultima!.Fijaciones("/home/ana").Should().Be(1, "la vuelta es una fijación con el $HOME capturado como esperado");
        }

        [Fact]
        public async Task SetCwd_RutaInexistente_LanzaExcepcion()
        {
            // Act & Assert
            NativeSshException error = (await FluentActions.Awaiting(() =>
                _herramientas.FijarDirectorioAsync("servidor", "ruta_inexistente"))
                .Should().ThrowAsync<NativeSshException>()).Which;

            _ = error.Message.Should().Contain("la ruta no existe: ruta_inexistente");
        }

        // El error del script (la ruta citada, que no acaba en punto) no se pega a la frase que sigue: acaba en punto antes de lo
        // que pasa con el directorio de trabajo (ConPunto, como en las transferencias). Antes salía «…: ruta_inexistente El
        // directorio de trabajo…», y con una ruta con espacios no se veía dónde acababa.
        [Fact]
        public async Task SetCwd_RutaInexistente_LaRutaCitadaAcabaEnPuntoAntesDeLoQueSigue()
        {
            // Act
            NativeSshException error = (await FluentActions.Awaiting(() =>
                _herramientas.FijarDirectorioAsync("servidor", "ruta_inexistente"))
                .Should().ThrowAsync<NativeSshException>()).Which;

            // Assert
            _ = error.Message.Should().MatchRegex(@"la ruta no existe: \S*ruta_inexistente\. El directorio de trabajo ");
        }

        // La fijación es una petición sin programa cuyo directorio esperado es el validado: el registro de la prueba la
        // ve con el formato exacto de ConexionFalsa.EnvioFijacion, el que cuentan las pruebas que exigen que no se envíe.
        [Fact]
        public async Task SetCwd_RutaValida_LaFijacionLlevaElDirectorioValidado()
        {
            // Act
            ResultadoDirectorioTrabajo resultado = await _herramientas.FijarDirectorioAsync("servidor", "/var/www/proyecto");

            // Assert
            _ = resultado.Should().Be(new ResultadoDirectorioTrabajo("ana@servidor:22", "/var/www/proyecto", "Directorio de trabajo persistente fijado a: /var/www/proyecto"));
            _ = _fabrica.Ultima!.ComandosConDirectorio.Should().ContainSingle(c => c.EndsWith("\n" + ConexionFalsa.ComandoFijacion, StringComparison.Ordinal))
                .Which.Should().Be(ConexionFalsa.EnvioFijacion("/var/www/proyecto"));
            _ = _fabrica.Ultima.Comandos.Should().NotContain(c => c.Contains("__NS_CWD", StringComparison.Ordinal) && !c.Contains("__NS_CWD_%s__", StringComparison.Ordinal), "el shell no recibe la variable");
        }
    }
}
