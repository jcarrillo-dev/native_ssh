using System.Linq;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Herramientas.Core
{
    // Una página que dice que hay más (HasMas) siempre avanza: con 1–3 bytes de un carácter UTF-8 a medias delante de lo que
    // corta la página (el principio de un secreto que no cabe, o uno recompuesto por secuencias de terminal), esos bytes no se
    // completarán dentro de ella y salen tal cual, como al final de una salida terminada. Antes, la página quedaba vacía, con
    // HasMas y sin avanzar, y quien paginaba mientras hubiera más (ssh_output en un bucle, la salida entera de una petición en
    // HerramientasSsh.ReconstruirSalida) no salía de ahí. El caso que se arregló antes (un carácter a medias al final de una
    // salida en curso) sigue igual: esa página no dice que haya más.
    public sealed class PaginadorSiempreAvanzaTests
    {
        private const int MaxVueltas = 400;

        private static BufferSalida Salida(byte[] bytes, bool isFinalizada, params string[] secretos)
        {
            SecretosSesion sesion = new();
            BufferSalida salida = new(1024 * 1024, TimeProvider.System);
            salida.UsarSecretosSesion(sesion);
            salida.Escribir(bytes);
            // Registrados después de escribir: el búfer no los retuvo y la página los busca.
            foreach (string secreto in secretos)
                _ = sesion.Registrar(Encoding.UTF8.GetBytes(secreto));
            if (isFinalizada)
                salida.Cerrar();
            return salida;
        }

        // Pagina en orden desde 0 (como ssh_output con siguienteByte) con un tope de vueltas: cada página con HasMas tiene que
        // avanzar.
        private static string PaginarEnOrden(BufferSalida salida, int maxBytes, bool isFinalizada, string caso) =>
            PaginarEnOrden(salida, maxBytes, isFinalizada, caso, out string? atasco) is { } texto && atasco is null
                ? texto
                : throw new InvalidOperationException(atasco);

        // La lectura en orden; 'atasco' dice dónde una página con HasMas no avanzó (o que no terminó en MaxVueltas páginas).
        private static string PaginarEnOrden(BufferSalida salida, int maxBytes, bool isFinalizada, string caso, out string? atasco)
        {
            StringBuilder todo = new();
            long desde = 0;
            atasco = null;
            for (int vuelta = 0; vuelta < MaxVueltas; vuelta++)
            {
                PaginaSalida pagina = PaginadorSalida.Leer(salida, desde, maxBytes, isFinalizada, isComoTerminal: true);
                _ = todo.Append(pagina.Texto);
                if (!pagina.HasMas)
                    return todo.ToString();
                if (pagina.Siguiente <= desde)
                {
                    atasco = $"{caso}: la página de desde={desde} dice que hay más (siguiente={pagina.Siguiente}, fin={pagina.Fin}) y no avanza";
                    return todo.ToString();
                }

                desde = pagina.Siguiente;
            }

            atasco = $"{caso}: la lectura en orden no terminó en {MaxVueltas} páginas";
            return todo.ToString();
        }

        // Un carácter UTF-8 a medias (E2 82) justo delante de un secreto que no cabe en la página: con la página real (64 KiB) y
        // con una de 64 bytes, en curso y terminada. Con un secreto que sí cabe no pasaba.
        [Theory]
        [InlineData(64, 70, true)]
        [InlineData(64, 70, false)]
        [InlineData(65536, 65546, true)]
        [InlineData(65536, 65546, false)]
        [InlineData(65536, 65534, true)]
        public void CaracterAMediasDelanteDeUnSecretoQueNoCabe_LaPaginaAvanza(int maxBytes, int largoSecreto, bool isFinalizada)
        {
            // Arrange
            string secreto = "S" + new string('k', largoSecreto - 2) + "Z";
            byte[] bytes = [.. "prompt: "u8, 0xE2, 0x82, .. Encoding.UTF8.GetBytes(secreto), .. " fin\n"u8];
            BufferSalida salida = Salida(bytes, isFinalizada, secreto);

            // Act
            string texto = PaginarEnOrden(salida, maxBytes, isFinalizada, $"maxBytes={maxBytes} secreto={largoSecreto} finalizada={isFinalizada}");

            // Assert
            using AssertionScope condiciones = new();
            _ = texto.Should().StartWith("prompt: ");
            _ = texto.Should().NotContain("kkkk", "el secreto no sale");
            if (isFinalizada)
                _ = texto.Should().EndWith(" fin\n");
        }

        // Lo mismo con un secreto corto recompuesto: su primera letra y, detrás, más secuencias de terminal de las que caben en lo
        // leído.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void CaracterAMediasDelanteDeUnPrincipioRecompuesto_LaPaginaAvanza(bool isFinalizada)
        {
            // Arrange
            const string Secreto = "Pq9Zt4Lm2Wx7";
            string secuencias = string.Concat(Enumerable.Repeat("\u001b[0m", 40));
            byte[] bytes = [.. "prompt: "u8, 0xE2, 0x82, (byte)'P', .. Encoding.UTF8.GetBytes(secuencias), .. Encoding.UTF8.GetBytes("q9 y mucho texto detras que no es el secreto. " + new string('x', 400) + "\n")];
            BufferSalida salida = Salida(bytes, isFinalizada, Secreto);

            // Act
            string texto = PaginarEnOrden(salida, 64, isFinalizada, $"recompuesto finalizada={isFinalizada}");

            // Assert
            _ = texto.Should().StartWith("prompt: ").And.NotContain(Secreto);
        }

        // El invariante, barrido: para unas salidas con caracteres a medias, secretos que no caben, recompuestos y secuencias, con
        // páginas de 4 a 64 bytes, en curso y terminada, y desde cada byte: la página que dice que hay más avanza respecto a lo
        // pedido, y la lectura en orden desde 0 termina.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Barrido_LaPaginaQueDiceQueHayMasAvanza(bool isFinalizada)
        {
            // Arrange
            (string Nombre, byte[] Bytes, string[] Secretos)[] casos =
            [
                ("medio_y_secreto_largo", [.. "ab "u8, 0xE2, 0x82, .. Encoding.UTF8.GetBytes("S" + new string('k', 90) + "Z"), .. " ok\n"u8], ["S" + new string('k', 90) + "Z"]),
                ("medio_y_recompuesto", [.. "ab "u8, 0xF0, 0x9F, 0x98, (byte)'P', .. Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("\u001b[0m", 30))), .. "q9 resto\n"u8], ["Pq9Zt4Lm2Wx7"]),
                ("medio_y_controles", [0xC3, (byte)'A', .. Enumerable.Repeat((byte)0x07, 150), (byte)'Z'], ["ABCD"]),
                ("mezcla", Encoding.UTF8.GetBytes("añ✓😀 \u001b[31mrojo\u001b[0m Kq7HEADhh-TAILzz91 añ✓ \u001b]0;t\u0007 Kq7HEAD fin\n"), ["Kq7HEADhh-TAILzz91"]),
                ("medio_al_final", [.. "abc "u8, 0xE2, 0x82], ["Pq9Zt4Lm2Wx7"])
            ];

            // Act
            List<string> atascos = [];
            int lecturas = 0;
            foreach ((string nombre, byte[] bytes, string[] secretos) in casos)
            {
                BufferSalida salida = Salida(bytes, isFinalizada, secretos);
                for (int maxBytes = 4; maxBytes <= 64; maxBytes++)
                {
                    _ = PaginarEnOrden(salida, maxBytes, isFinalizada, $"{nombre} maxBytes={maxBytes} finalizada={isFinalizada}", out string? atasco);
                    if (atasco is not null)
                        atascos.Add(atasco);
                    for (long desde = 0; desde <= bytes.Length; desde++)
                    {
                        PaginaSalida pagina = PaginadorSalida.Leer(salida, desde, maxBytes, isFinalizada, isComoTerminal: true);
                        lecturas++;
                        if (pagina.HasMas && pagina.Siguiente <= desde)
                            atascos.Add($"{nombre} maxBytes={maxBytes} finalizada={isFinalizada}: la página de desde={desde} dice que hay más (siguiente={pagina.Siguiente}, fin={pagina.Fin}) y no avanza");
                    }
                }
            }

            // Assert
            _ = lecturas.Should().BeGreaterThan(0);
            _ = atascos.Should().BeEmpty($"{atascos.Count} páginas no avanzan; las primeras: {string.Join(" | ", atascos.Take(12))}");
        }

        // El caso que se arregló antes: un carácter a medias al final de una salida en curso no se da aún y la página que llega
        // hasta él no dice que haya más.
        [Fact]
        public void CaracterAMediasAlFinalEnCurso_NoDiceQueHayMas()
        {
            // Arrange
            BufferSalida salida = Salida([(byte)'a', 0xC3], isFinalizada: false, "Pq9Zt4Lm2Wx7");

            // Act
            PaginaSalida pagina = PaginadorSalida.Leer(salida, 0, 64, isFinalizada: false, isComoTerminal: true);

            // Assert
            _ = pagina.HasMas.Should().BeFalse();
            _ = pagina.Texto.Should().Be("a");
        }

        // La salida entera de una petición (HerramientasSsh.ReconstruirSalida, el bucle que pagina mientras haya más): un byte
        // inicial UTF-8 huérfano delante del principio de un secreto registrado después, con más controles detrás de los que
        // caben en la página, ya no la deja dando vueltas. Con tope propio: si se colgara, la prueba falla y suelta el bucle al
        // liberar los secretos (la página de una sesión liberada sale entera como la marca).
        [Fact]
        public async Task SalidaEnteraDeUnaPeticion_ConUnCaracterAMediasDelanteDeUnPrincipio_Termina()
        {
            // Arrange
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            await using GestorSesiones gestor = new(new FabricaFalsa(static _ => new("", 0)), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            SesionShell sesion = gestor.ObtenerSesion("ana@servidor");
            Peticion peticion = new(sesion.Destino, "echo x", TimeSpan.FromSeconds(10), 256 * 1024, TimeProvider.System);
            peticion.Salida.UsarSecretosSesion(sesion.Secretos);
            byte[] bloque = new byte[2 + 65538 + 1];
            bloque[0] = 0xC3;
            bloque[1] = (byte)'A';
            Array.Fill(bloque, (byte)0x07, 2, 65538);
            bloque[^1] = (byte)'Z';
            peticion.Salida.Escribir(bloque);
            peticion.Salida.Cerrar();
            _ = peticion.TryFinalizar(EstadoPeticionEnum.Error, 1, "fallo");
            _ = sesion.Secretos.Registrar("ABCD"u8);
            HerramientasSsh h = new(gestor, opciones);

            // Act
            Task<string> reconstruida = Task.Run(() => h.ReconstruirSalida(peticion, out _));
            Exception? cuelgue;
            try
            {
                cuelgue = await Record.ExceptionAsync(() => reconstruida.WaitAsync(TimeSpan.FromSeconds(30)));
            }
            finally
            {
                // Con la sesión liberada, la página sale entera como la marca y el bucle termina (sin hilo girando tras la prueba).
                sesion.Secretos.Liberar();
                _ = await Record.ExceptionAsync(() => reconstruida.WaitAsync(TimeSpan.FromSeconds(30)));
            }

            // Assert
            _ = cuelgue.Should().BeNull("la salida entera de la petición se reconstruye sin dar vueltas en una página que no avanza");
        }
    }
}
