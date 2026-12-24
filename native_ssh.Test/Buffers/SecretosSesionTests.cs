using System.Linq;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Buffers;
using NativeSsh.Herramientas.Core;
using NativeSsh.Sesion.Shell;
using NativeSsh.Test.Sesion.Falsos;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Buffers
{
    // Los secretos de ssh_input de una sesión (SecretosSesion) y su tapado: las formas de la traza de set -x, el mínimo de
    // 4 bytes, la vida hasta que se cierra la sesión, la salida de ssh_exec tapada con ellos aunque el secreto llegue partido,
    // la marca en lugar de los '*' sin pasar del tope de la página, y la marca rechazada en un contenido volcado.
    public sealed class SecretosSesionTests
    {
        private static byte[] Utf8(string texto) => Encoding.UTF8.GetBytes(texto);

        private static string Tapar(string texto, SecretosSesion secretos, out int tapados) => TapadoSecretos.ATexto(Utf8(texto), secretos, out tapados);

        [Theory]
        [InlineData("claveSimple", "x claveSimple y", "x [native_ssh: secreto oculto] y")]
        [InlineData("it's-1x", "+ true 'it'\\''s-1x'", "+ true '[native_ssh: secreto oculto]'")]
        [InlineData("contraseña", "+ x=$'contrase\\303\\261a'", "+ x=$'[native_ssh: secreto oculto]'")]
        [InlineData("mix 'q' \\y ñ", "+ true $'mix \\'q\\' \\\\y \\303\\261'", "+ true $'[native_ssh: secreto oculto]'")]
        [InlineData("mix 'q' \\y ñ", "+ true 'mix '\\''q'\\'' \\y ñ'", "+ true '[native_ssh: secreto oculto]'")]
        public void Formas_LaTrazaDeSetX_SeTapaEnSusTresFormas(string secreto, string texto, string esperado)
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Utf8(secreto));

            // Act
            string tapado = Tapar(texto, secretos, out int tapados);

            // Assert
            _ = tapado.Should().Be(esperado);
            _ = tapados.Should().Be(1);
        }

        [Fact]
        public void MenosDeCuatroBytes_NoSeGuarda()
        {
            // Arrange
            SecretosSesion secretos = new();

            // Act
            object? registro = secretos.Registrar(Utf8("abc"));

            // Assert
            _ = registro.Should().BeNull();
            _ = secretos.IsActivo.Should().BeFalse();
            _ = Tapar("abc", secretos, out int tapados).Should().Be("abc");
            _ = tapados.Should().Be(0);
        }

        [Fact]
        public void MismoSecretoDosVeces_SeGuardaUnaYQuitarUnaEntradaNoLoSuelta()
        {
            // Arrange
            SecretosSesion secretos = new();
            object primera = secretos.Registrar(Utf8("RepetidoXYZ"))!;
            object segunda = secretos.Registrar(Utf8("RepetidoXYZ"))!;

            // Act
            secretos.Quitar(segunda);

            // Assert
            _ = secretos.Guardados.Should().Be(1);
            _ = Tapar("RepetidoXYZ", secretos, out _).Should().Be(TapadoSecretos.Marca);
            secretos.Quitar(primera);
            _ = secretos.Guardados.Should().Be(0);
            _ = secretos.HasRegistrado.Should().BeTrue("no vuelve a false");
        }

        [Fact]
        public void Liberar_PoneACeroTodasLasCopiasYDesdeEntoncesTodoEsUnaMarca()
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Utf8("Liberado'ñ\\1"));
            byte[][] copias = secretos.CopiasParaPruebas();

            // Act
            secretos.Liberar();

            // Assert
            _ = copias.Should().HaveCount(6, "el secreto, sus dos formas de la traza y la forma JSON de cada una");
            _ = copias.Should().AllSatisfy(c => c.Should().OnlyContain(b => b == 0));
            _ = Tapar("cualquier cosa", secretos, out int tapados).Should().Be(TapadoSecretos.Marca, "una respuesta que se compone a la vez que el cierre no puede buscar");
            _ = tapados.Should().Be(1);
        }

        // ssh_disconnect (SesionShell.DisposeAsync) suelta los secretos; ssh_reset_shell no (GestorSesiones.ReiniciarShell no
        // toca la sesión: lo fija SecretoEnLaSesionTests por la herramienta).
        [Fact]
        public async Task CerrarLaSesion_PoneACeroSusSecretos()
        {
            // Arrange
            _ = NativeSsh.Comun.DestinoSsh.TryParse("ana@127.0.0.1:1", "ana", out NativeSsh.Comun.DestinoSsh destino);
            NativeSsh.Configuracion.OpcionesNativeSsh opciones = new();
            SesionShell sesion = new(destino, new FabricaFalsa(_ => new RespuestaFalsa("")), new NativeSsh.Sesion.LimitadorConexiones(opciones, TimeProvider.System), opciones, NullLogger.Instance);
            _ = sesion.Secretos.Registrar(Utf8("SecretoDeLaSesion"));
            byte[][] copias = sesion.Secretos.CopiasParaPruebas();

            // Act
            await sesion.DisposeAsync();

            // Assert
            _ = copias.Should().AllSatisfy(c => c.Should().OnlyContain(b => b == 0));
            _ = sesion.Secretos.IsLiberado.Should().BeTrue();
        }

        // La salida de un comando de ssh_exec tapa los de la sesión aunque lleguen partidos en varias escrituras (lo retenido no
        // se ve hasta saber si es un secreto) y aunque se registren con la salida ya empezada.
        [Theory]
        [InlineData(1)]
        [InlineData(3)]
        [InlineData(7)]
        public void BufferDeExec_SecretoPartidoEntreEscrituras_SeTapa(int trozo)
        {
            // Arrange
            SecretosSesion secretos = new();
            BufferSalida salida = new(1024 * 1024, TimeProvider.System);
            salida.UsarSecretosSesion(secretos);
            salida.Escribir(Utf8("antes\n"));
            _ = secretos.Registrar(Utf8("PartidoEnTrozos"));
            byte[] resto = Utf8("x PartidoEnTrozos y\n");

            // Act: lo visible tras cada escritura, mientras el secreto aún no ha llegado entero.
            List<string> intermedias = [];
            for (int i = 0; i < resto.Length; i += trozo)
            {
                salida.Escribir(resto.AsSpan(i, Math.Min(trozo, resto.Length - i)));
                intermedias.Add(PaginadorSalida.Leer(salida, 0, 1024, isFinalizada: false).Texto);
            }

            salida.Cerrar();
            PaginaSalida pagina = PaginadorSalida.Leer(salida, 0, 1024, isFinalizada: true);

            // Assert: el principio del secreto no se ve antes de saber que lo es (se retiene).
            _ = intermedias.Should().AllSatisfy(t => t.Should().NotContain("Part"));
            _ = pagina.Texto.Should().Be("antes\nx [native_ssh: secreto oculto] y\n");
        }

        // Cerrada la salida, lo que llegue después (la cola de un comando interrumpido) se tapa entero si la sesión tiene secretos.
        [Fact]
        public void BufferDeExec_TrasCerrarConSecretosEnLaSesion_LoQueLlegaSeTapaEntero()
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Utf8("OtroSecreto"));
            BufferSalida salida = new(1024 * 1024, TimeProvider.System);
            salida.UsarSecretosSesion(secretos);
            salida.Escribir(Utf8("visible\n"));
            salida.Cerrar();

            // Act
            salida.Escribir(Utf8("tardía\n"));
            PaginaSalida pagina = PaginadorSalida.Leer(salida, 0, 1024, isFinalizada: true);

            // Assert
            _ = pagina.Texto.Should().Be("visible\n" + TapadoSecretos.Marca);
        }

        // La salida de una herramienta no se tapa en el sitio con los de la sesión: native_ssh la interpreta (un secreto de 4
        // bytes aparece por casualidad en un base64).
        [Fact]
        public void BufferDeHerramienta_NoTapaLosDeLaSesion()
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Utf8("QUJD"));
            BufferSalida salida = new(1024 * 1024, TimeProvider.System);

            // Act
            salida.Escribir(Utf8("QUJDRA==\n"));
            PaginaSalida pagina = PaginadorSalida.Leer(salida, 0, 1024, isFinalizada: true);

            // Assert
            _ = pagina.Texto.Should().Be("QUJDRA==\n");
        }

        // Con marcas, la página no pasa del tope; la que no cabe abre la siguiente, y juntas no dejan nada sin marca.
        [Fact]
        public void Paginas_ConMarcas_NoPasanDelTopeYNoDejanNadaSinMarca()
        {
            // Arrange
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Utf8("SecretoLargo123"));
            BufferSalida salida = new(1024 * 1024, TimeProvider.System);
            salida.UsarSecretosSesion(secretos);
            salida.Escribir(Utf8(string.Concat(Enumerable.Repeat("ab SecretoLargo123 cd\n", 20))));
            salida.Cerrar();

            // Act
            StringBuilder juntas = new();
            long desde = 0;
            for (int i = 0; i < 200; i++)
            {
                PaginaSalida pagina = PaginadorSalida.Leer(salida, desde, 64, isFinalizada: true);
                _ = Encoding.UTF8.GetByteCount(pagina.Texto).Should().BeLessThanOrEqualTo(64);
                _ = juntas.Append(pagina.Texto);
                desde = pagina.Siguiente;
                if (!pagina.HasMas)
                    break;
            }

            // Assert
            _ = juntas.ToString().Should().Be(string.Concat(Enumerable.Repeat("ab [native_ssh: secreto oculto] cd\n", 20)));
        }

        [Fact]
        public void MarcaUtf8_EsLaMarca() => Encoding.UTF8.GetString(TapadoSecretos.MarcaUtf8).Should().Be(TapadoSecretos.Marca);

        // El contenido volcado a la bandeja se recorre por trozos: la marca a caballo de dos trozos también se ve.
        [Theory]
        [InlineData(0)]
        [InlineData((64 * 1024) - 10)]
        [InlineData(64 * 1024)]
        [InlineData(200 * 1024)]
        public void ContenidoVolcado_ConLaMarca_SeVeEnCualquierSitio(int posicion)
        {
            // Arrange
            string ruta = Path.Combine(Path.GetTempPath(), $"ns_marca_{Guid.NewGuid():N}");
            byte[] contenido = new byte[256 * 1024];
            Array.Fill(contenido, (byte)'x');
            TapadoSecretos.MarcaUtf8.CopyTo(contenido.AsSpan(posicion));
            File.WriteAllBytes(ruta, contenido);
            byte[] limpio = new byte[256 * 1024];
            Array.Fill(limpio, (byte)'x');
            string rutaLimpia = ruta + ".limpio";
            File.WriteAllBytes(rutaLimpia, limpio);
            try
            {
                // Act
                bool isConMarca;
                bool isLimpioConMarca;
                using (Microsoft.Win32.SafeHandles.SafeFileHandle archivo = File.OpenHandle(ruta))
                    isConMarca = TapadoSecretos.IsConMarca(archivo, contenido.Length);
                using (Microsoft.Win32.SafeHandles.SafeFileHandle archivo = File.OpenHandle(rutaLimpia))
                    isLimpioConMarca = TapadoSecretos.IsConMarca(archivo, limpio.Length);

                // Assert
                _ = isConMarca.Should().BeTrue();
                _ = isLimpioConMarca.Should().BeFalse();
            }
            finally
            {
                File.Delete(ruta);
                File.Delete(rutaLimpia);
            }
        }

        // El filtro de las llamadas tapa también el texto ya compuesto (lo que una herramienta interpreta antes de responder).
        [Fact]
        public void FiltroTapado_TaparTexto_TapaConLasSesionesDeLaLlamada()
        {
            // Arrange
            SecretosSesion una = new();
            SecretosSesion otra = new();
            _ = una.Registrar(Utf8("PrimerSecreto"));
            _ = otra.Registrar(Utf8("SegundoSecreto"));

            // Act
            string texto = FiltroTapado.TaparTexto("a PrimerSecreto b SegundoSecreto c", [una, otra], out int tapados);

            // Assert
            _ = texto.Should().Be("a [native_ssh: secreto oculto] b [native_ssh: secreto oculto] c");
            _ = tapados.Should().Be(2);
        }
    }
}
