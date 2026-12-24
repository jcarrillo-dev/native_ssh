using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Sesion.Shell
{
    // Lo último que escribió el login al fallar la inicialización (UltimasLineas, sobre la cola de lo que escribió mientras se
    // inicializaba) se tapa con los secretos de la sesión que lo escribió, sin depender del contexto de una llamada, y sus dos
    // cortes no dejan un trozo de un secreto que el tapado no reconozca: el del final (el login escribió solo el principio
    // de uno antes de cerrarse o de que venciera el plazo) y el del principio (la cola, de 4096 bytes, ya soltó el principio
    // de uno). Antes salía ese trozo en claro, y sin el contexto de la llamada, también el secreto entero.
    public partial class SesionShellTests
    {
        private const string SecretoLogin = "SecretoLargoDeLogin_Zq7";

        [Fact]
        public async Task LoginQueSeCierra_ConUnSecretoEntero_SaleTapadoSinElContextoDeLaLlamada()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion) { TextoLogin = "perfil " + SecretoLogin + " fin\r\n", IsSaleAlAbrir = true };
            await using SesionShell sesion = Crear(fabrica);
            _ = sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(SecretoLogin));

            // Act
            Peticion peticion = await EjecutarAsync(sesion, "hola");

            // Assert
            using (new AssertionScope())
            {
                _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Error);
                _ = peticion.Aviso.Should().Contain("lo último que escribió: «").And.Contain("perfil " + TapadoSecretos.Marca + " fin»");
                _ = peticion.Aviso.Should().NotContain("SecretoLarg").And.NotContain("Login_Zq7");
            }
        }

        // El secreto, partido por una secuencia de terminal en lo que escribe el login (un perfil que lo imprime con colores): el
        // tapado en bytes de la cola no lo reconoce, y se recompone al quitar la secuencia entera de cada línea (UltimasLineas,
        // RespuestaSinBash.Limpiar). Sale la marca, ni el secreto ni sus trozos: quitando solo el ESC quedaba «[0m» en medio y
        // los dos trozos salían en claro.
        [Fact]
        public async Task LoginQueSeCierra_ConUnSecretoPartidoPorUnaSecuencia_SaleTapadoAlQuitarla()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion) { TextoLogin = "perfil " + SecretoLogin[..9] + "\u001b[0m" + SecretoLogin[9..] + " fin\r\n", IsSaleAlAbrir = true };
            await using SesionShell sesion = Crear(fabrica);
            _ = sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(SecretoLogin));

            // Act
            Peticion peticion = await EjecutarAsync(sesion, "hola");

            // Assert
            using (new AssertionScope())
            {
                _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Error);
                _ = peticion.Aviso.Should().Contain("lo último que escribió: «").And.Contain("perfil " + TapadoSecretos.Marca + " fin»");
                _ = peticion.Aviso.Should().NotContain("SecretoLarg").And.NotContain("Login_Zq7");
            }
        }

        // Lo mismo cuando la respuesta del login es la de un servidor sin bash (RespuestaSinBash.BuscarLinea, con los secretos de
        // la sesión): la línea que se cita lleva el secreto partido por una secuencia.
        [Fact]
        public async Task LoginSinBash_ConUnSecretoPartidoPorUnaSecuencia_SaleTapadoAlQuitarla()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion) { TextoLogin = "-ash: " + SecretoLogin[..9] + "\u001b[0m" + SecretoLogin[9..] + ": bash: not found\r\n", IsSaleAlAbrir = true };
            await using SesionShell sesion = Crear(fabrica);
            _ = sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(SecretoLogin));

            // Act
            Peticion peticion = await EjecutarAsync(sesion, "hola");

            // Assert
            using (new AssertionScope())
            {
                _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Error);
                _ = peticion.Aviso.Should().Contain(TapadoSecretos.Marca, "precondición: se cita la respuesta del servidor sin bash, con el secreto tapado");
                _ = peticion.Aviso.Should().NotContain("SecretoLarg").And.NotContain("Login_Zq7");
            }
        }

        // El secreto partido por un control suelto (un BEL): el tapado en bytes de la cola no lo reconoce, y lo recompone el
        // tapado de la limpieza de cada línea (UltimasLineas, RespuestaSinBash.Limpiar), que lo busca también sin los controles.
        [Fact]
        public async Task LoginQueSeCierra_ConUnSecretoPartidoPorUnControl_SaleTapadoAlQuitarlo()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion) { TextoLogin = "perfil " + SecretoLogin[..9] + "\u0007" + SecretoLogin[9..] + " fin\r\n", IsSaleAlAbrir = true };
            await using SesionShell sesion = Crear(fabrica);
            _ = sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(SecretoLogin));

            // Act
            Peticion peticion = await EjecutarAsync(sesion, "hola");

            // Assert
            using (new AssertionScope())
            {
                _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Error);
                _ = peticion.Aviso.Should().Contain("lo último que escribió: «").And.Contain("perfil " + TapadoSecretos.Marca + " fin»");
                _ = peticion.Aviso.Should().NotContain("SecretoLarg").And.NotContain("Login_Zq7");
            }
        }

        // Lo mismo con la línea de un servidor sin bash (RespuestaSinBash.BuscarLinea).
        [Fact]
        public async Task LoginSinBash_ConUnSecretoPartidoPorUnControl_SaleTapadoAlQuitarlo()
        {
            // Arrange
            FabricaFalsa fabrica = new(Guion) { TextoLogin = "-ash: " + SecretoLogin[..9] + "\u0007" + SecretoLogin[9..] + ": bash: not found\r\n", IsSaleAlAbrir = true };
            await using SesionShell sesion = Crear(fabrica);
            _ = sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(SecretoLogin));

            // Act
            Peticion peticion = await EjecutarAsync(sesion, "hola");

            // Assert
            using (new AssertionScope())
            {
                _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Error);
                _ = peticion.Aviso.Should().Contain(TapadoSecretos.Marca, "precondición: se cita la respuesta del servidor sin bash, con el secreto tapado");
                _ = peticion.Aviso.Should().NotContain("SecretoLarg").And.NotContain("Login_Zq7");
            }
        }


        [Fact]
        public async Task LoginQueSeCierra_TrasElPrincipioDeUnSecreto_NoLoCita()
        {
            // Arrange: el login escribe el principio del secreto (16 de sus 23 bytes) y se cierra.
            FabricaFalsa fabrica = new(Guion) { TextoLogin = "perfil " + SecretoLogin[..16], IsSaleAlAbrir = true };
            await using SesionShell sesion = Crear(fabrica);
            _ = sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(SecretoLogin));

            // Act
            Peticion peticion = await EjecutarAsync(sesion, "hola");

            // Assert
            using (new AssertionScope())
            {
                _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Error);
                _ = peticion.Aviso.Should().Contain("se cerró durante la inicialización");
                _ = peticion.Aviso.Should().NotContain("SecretoLarg");
            }
        }

        [Fact]
        public async Task InicializacionQueNoTermina_TrasElPrincipioDeUnSecreto_NoLoCita()
        {
            // Arrange: el login escribe el principio del secreto y se queda esperando más allá del plazo.
            FabricaFalsa fabrica = new(Guion, login: LoginFalsoEnum.ComeInicializacion, retrasoLogin: TimeSpan.FromSeconds(5))
            {
                TextoLogin = "perfil " + SecretoLogin[..16]
            };
            await using SesionShell sesion = Crear(fabrica, Opciones(timeoutInicializacionSegundos: 1));
            _ = sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(SecretoLogin));

            // Act
            Peticion peticion = await EjecutarAsync(sesion, "hola");

            // Assert
            using (new AssertionScope())
            {
                _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Error);
                _ = peticion.Aviso.Should().Contain("no completó la inicialización en 1 s");
                _ = peticion.Aviso.Should().NotContain("SecretoLarg");
            }
        }

        [Fact]
        public async Task LoginQueSeCierra_ConLaColaYaSinElPrincipioDeUnSecreto_NoCitaSuFinal()
        {
            // Arrange: el secreto, un espacio, 4083 'B' y el salto: 4109 bytes, 13 más que la cola (4096), que empieza así en el
            // byte 13 del secreto ('eLogin_Zq7').
            FabricaFalsa fabrica = new(Guion) { TextoLogin = SecretoLogin + " " + new string('B', 4083) + "\r\n", IsSaleAlAbrir = true };
            await using SesionShell sesion = Crear(fabrica);
            _ = sesion.Secretos.Registrar(Encoding.UTF8.GetBytes(SecretoLogin));

            // Act
            Peticion peticion = await EjecutarAsync(sesion, "hola");

            // Assert
            using (new AssertionScope())
            {
                _ = peticion.Estado.Should().Be(EstadoPeticionEnum.Error);
                _ = peticion.Aviso.Should().Contain("se cerró durante la inicialización");
                _ = peticion.Aviso.Should().NotContain("Login_Zq7").And.NotContain("SecretoLarg");
            }
        }
    }
}
