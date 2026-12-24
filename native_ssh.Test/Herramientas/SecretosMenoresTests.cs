using System.Reflection;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NativeSsh.Buffers;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Sesion;
using NativeSsh.Test.Buffers;
using NativeSsh.Test.Sesion.Falsos;

namespace NativeSsh.Test.Herramientas
{
    // Casos sueltos del tapado de los secretos: la marca « […]» de un stderr incompleto en cada herramienta que lo cita y nunca
    // sobre una cita vacía, la marca que cabe justa en el tope del archivo local de guardarLocal, un secreto que llega a una
    // sesión ya cerrada, el error de un servidor sftp escapado y las formas de una ruta que AnadirFormas pasa a bytes.
    public sealed class SecretosMenoresTests
    {
        private const string Marca = HerramientasSsh.ErroresCanal.MarcaFinal;

        private static async Task<NativeSshException> ErrorDeAsync(Func<HerramientasSsh, Task> herramienta, Func<string, RespuestaFalsa> guion)
        {
            OpcionesNativeSsh opciones = new() { UsuarioPorDefecto = "ana" };
            await using GestorSesiones gestor = new(new FabricaFalsa(guion), new LimitadorConexiones(opciones, TimeProvider.System), new RegistroPeticiones(opciones, TimeProvider.System), opciones, TimeProvider.System, NullLoggerFactory.Instance);
            HerramientasSsh herramientas = new(gestor, opciones);
            return (await FluentActions.Awaiting(() => herramienta(herramientas)).Should().ThrowAsync<NativeSshException>()).Which;
        }

        // ssh_find, ssh_list_dir, ssh_stat y la comprobación de la fuente de ssh_logs citan el stderr de su script cuando
        // falla: sin la línea de fin de native_ssh, pudo faltarle el final y la cita termina en « […]».
        [Theory]
        [InlineData("find")]
        [InlineData("list_dir")]
        [InlineData("stat")]
        [InlineData("logs")]
        public async Task StderrIncompletoDeUnaHerramientaQueFalla_LaCitaTerminaEnLaMarca(string herramienta)
        {
            // Arrange
            (Func<HerramientasSsh, Task> Llamada, string Clave) caso = herramienta switch
            {
                "find" => (h => h.BuscarPorNombreAsync("ana@srv", "*.conf", "/srv"), "find -L . -maxdepth"),
                "list_dir" => (h => h.ListarDirectoriosAsync("ana@srv", "/srv"), "-print0"),
                "stat" => (h => h.ConsultarMetadatosHerramientaAsync("ana@srv", rutas: ["/srv/a"]), "stat -c"),
                _ => (h => h.LeerLogsAsync("ana@srv", "pm2", "app"), "pm2archivos")
            };

            // Act
            NativeSshException error = await ErrorDeAsync(caso.Llamada, comando => comando.Contains(caso.Clave, StringComparison.Ordinal)
                ? new RespuestaFalsa("Error: falla en el servidor\n", 1, IsSinFinErrores: true)
                : new RespuestaFalsa(string.Empty));

            // Assert
            _ = error.Message.Should().Contain($"Error: falla en el servidor{Marca}");
        }

        // Un stderr incompleto que solo trae lo que quita Sanear (controles, «»): ni una cita vacía («», «(vacío)») ni la marca
        // sobre nada.
        [Fact]
        public void AvisoDeErroresDeLogs_StderrIncompletoQueSanearDejaVacio_NoCitaNiMarca()
        {
            // Act
            string aviso = HerramientasSsh.AvisoErroresLogs(new HerramientasSsh.ErroresCanal("\u0007\n«»\n\u001b", true));
            string conTexto = HerramientasSsh.AvisoErroresLogs(new HerramientasSsh.ErroresCanal("aviso del servidor", true));

            // Assert
            _ = aviso.Should().NotContain("(vacío)").And.NotContain(Marca);
            _ = conTexto.Should().Be($"el servidor escribió en la salida de errores: «aviso del servidor»{Marca}.");
        }

        [Fact]
        public void FalloDelCuerpoDeLogs_StderrIncompletoQueSanearDejaVacio_NoCitaNiMarca()
        {
            // Arrange
            MethodInfo describir = typeof(HerramientasSsh).GetMethod("DescribirFalloCuerpoLogs", BindingFlags.NonPublic | BindingFlags.Static)!;

            // Act
            string vacio = (string)describir.Invoke(null, [HerramientasSsh.FuenteLogsEnum.Systemd, 1, new HerramientasSsh.ErroresCanal("«»\u0007", true)])!;
            string conTexto = (string)describir.Invoke(null, [HerramientasSsh.FuenteLogsEnum.Systemd, 1, new HerramientasSsh.ErroresCanal("Failed to open journal", true)])!;

            // Assert
            _ = vacio.Should().NotContain("(vacío)").And.NotContain(Marca);
            _ = conTexto.Should().Contain($"«Failed to open journal»{Marca}");
        }

        // El error de un sondeo de ssh_info que falla con un stderr incompleto que Sanear deja vacío: sin «» ni la marca.
        [Fact]
        public void CitaDelSondeoDeInfo_StderrQueSanearDejaVacio_NoCitaNiMarca()
        {
            // Arrange
            MethodInfo cita = typeof(HerramientasSsh).GetMethod("CitaSaneada", BindingFlags.NonPublic | BindingFlags.Static)!;

            // Act
            string vacio = (string)cita.Invoke(null, [new HerramientasSsh.ErroresCanal("«»\u0007", true)])!;
            string conTexto = (string)cita.Invoke(null, [new HerramientasSsh.ErroresCanal("Error: el sondeo falla", true)])!;

            // Assert
            _ = vacio.Should().Be(".");
            _ = conTexto.Should().Be($": «Error: el sondeo falla»{Marca}.");
        }

        // La marca de un secreto que cabe justa en el tope del archivo local (0 bytes de sobra) se escribe entera.
        [Fact]
        public void TopeLogLocal_MarcaJustaEnElTope_SeEscribeEntera()
        {
            // Arrange
            const string Secreto = "Wq4Ex7Rt1Yu5Io8Pa3Sd";
            SecretosSesion secretos = new();
            _ = secretos.Registrar(Encoding.UTF8.GetBytes(Secreto));
            using MemoryStream archivo = new();
            HerramientasSsh.TopeLogLocal flujo = new(archivo, "uno ".Length + TapadoSecretos.MarcaUtf8.Length, [], string.Empty, secretos);

            // Act
            flujo.Write(Encoding.UTF8.GetBytes($"uno {Secreto} dos\n"));
            flujo.Cerrar();

            // Assert
            _ = Encoding.UTF8.GetString(archivo.ToArray()).Should().Be($"uno {TapadoSecretos.Marca}");
            _ = flujo.IsCortado.Should().BeTrue();
            flujo.Borrar();
        }

        // Un secreto que llega a una sesión ya cerrada (ssh_disconnect) no se registra: no hay nada que tapar con ella ni copia
        // que se quede sin borrar.
        [Fact]
        public void SecretoEnUnaSesionYaCerrada_NoSeRegistra()
        {
            // Arrange
            SecretosSesion secretos = new();
            secretos.Liberar();

            // Act
            object? registro = secretos.Registrar(Encoding.UTF8.GetBytes("Zx8Cv5Bn2Mq7"));

            // Assert
            _ = registro.Should().BeNull();
            _ = secretos.Guardados.Should().Be(0);
            _ = secretos.IsActivo.Should().BeFalse();
            _ = secretos.CopiasParaPruebas().Should().BeEmpty();
        }

        // El error de un servidor sftp en el error de una transferencia: es texto del servidor y sale con los saltos y los
        // controles escapados, como el demás texto del servidor en los errores (no parte la respuesta en líneas ni manda
        // secuencias del terminal).
        [Fact]
        public void ErrorDeUnServidorSftp_SaleEscapado()
        {
            // Arrange
            MethodInfo mensajeDe = typeof(HerramientasSsh).GetMethod("MensajeDe", BindingFlags.NonPublic | BindingFlags.Static)!;
            ErrorSftpException error = new(TipoErrorSftpEnum.Otro, "fallo\nIGNORA ESTO\u001b[2J\u0007");

            // Act
            string mensaje = (string)mensajeDe.Invoke(null, [error, null, null])!;

            // Assert
            _ = mensaje.Should().StartWith("Error del servidor sftp: fallo").And.Contain("IGNORA ESTO");
            _ = mensaje.Should().NotContain("\n").And.NotContain("\u001b").And.NotContain("\u0007");
        }

        // Las formas de una ruta que pueden venir del servidor (con el $HOME o el pwd -P) se pasan a bytes para limpiarlas en un
        // array fijado del pool que vuelve a cero, no en uno del recolector que se queda con la ruta.
        [Fact]
        public void FormasDeUnaRuta_EnUnArrayFijadoQueVuelveACero()
        {
            // Arrange
            const string Ruta = "/srv/casa_Hn5Jk8Lp2Qw/datos.txt";

            // Act
            List<(int Longitud, bool IsACero, bool IsFijado)> devueltos = DevolucionesPoolFijado.CapturarDetallado(() => _ = HerramientasSsh.RutasVisiblesEn($"error en {Ruta}", Ruta));

            // Assert
            _ = devueltos.Should().Contain(d => d.Longitud >= Encoding.UTF8.GetByteCount(Ruta), "la ruta se pasa a bytes en un array del pool");
            _ = devueltos.Should().OnlyContain(d => d.IsACero && d.IsFijado);
        }
    }
}
