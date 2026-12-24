using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Seguridad;
using NativeSsh.Sistema;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Seguridad
{
    // Una entrada que es un alias vale también por los HostName que la configuración de ssh le dio antes: con el archivo a medio guardar, o sin
    // un Include que falta, ssh da otro, o ninguno, sin avisar, y las escrituras al servidor de siempre pasaban. La entrada es siempre 'prod.ejemplo'.
    public sealed partial class DestinosSoloLecturaTests
    {
        private static readonly ComprobacionSoloLectura Protegido = new(true, null);
        private static readonly ComprobacionSoloLectura SinProteger = new(false, null);

        private static Task<ComprobacionSoloLectura> ComprobarAsync(DestinosSoloLectura destinos, string destino) =>
            destinos.ComprobarAsync(Destino(destino), CancellationToken.None);

        // Deja de darle HostName, o de poder leerse. Una entrada ilegible rechaza además todo lo que no se sepa, pero de su servidor de siempre se sabe
        // que es de solo lectura, también si era un nombre.
        [Theory]
        [InlineData(false, "10.0.0.6", "root@10.0.0.6")]
        [InlineData(true, "10.0.0.6", "root@10.0.0.6")]
        [InlineData(true, "otro.ejemplo", "root@10.0.0.9")]
        public async Task SinElHostNameQueTenia_SigueProtegido(bool isIlegible, string anterior, string deSiempre)
        {
            // Arrange
            string? hostName = anterior;
            DestinosSoloLectura destinos = ConConfiguracion("prod.ejemplo", (_, _, _) => hostName is null && isIlegible ? throw new NativeSshException("no se pudo leer") : hostName);
            _ = await ComprobarAsync(destinos, "root@10.0.0.7");
            hostName = null;

            // Act
            bool? enEstado = destinos.IsSoloLecturaSinRed(Destino(deSiempre));
            ComprobacionSoloLectura alDeSiempre = await ComprobarAsync(destinos, deSiempre);
            ComprobacionSoloLectura aOtro = await ComprobarAsync(destinos, "root@10.0.0.7");

            // Assert
            _ = enEstado.Should().BeTrue();
            _ = alDeSiempre.Should().Be(Protegido);
            _ = aOtro.Should().Be(isIlegible ? new ComprobacionSoloLectura(true, "prod.ejemplo", IsErrorConfiguracion: true) : SinProteger);
        }

        // Le da otro: valen todos, por su texto y por sus direcciones.
        [Fact]
        public async Task ConOtroHostName_SigueProtegidoCadaUnoDeLosQueTuvo()
        {
            // Arrange
            string hostName = "";
            DestinosSoloLectura destinos = ConConfiguracion("prod.ejemplo", (_, _, _) => hostName);
            foreach (string dado in (string[])["10.0.0.6", "otro.ejemplo", "10.0.0.8"])
            {
                hostName = dado;
                _ = await ComprobarAsync(destinos, "root@10.0.0.7");
            }

            // Act
            List<ComprobacionSoloLectura> comprobaciones = [];
            foreach (string destino in (string[])["root@10.0.0.6", "root@otro.ejemplo", "root@10.0.0.9", "root@10.0.0.8", "root@prod.ejemplo", "root@10.0.0.7"])
                comprobaciones.Add(await ComprobarAsync(destinos, destino));

            // Assert
            _ = comprobaciones.Should().Equal(Protegido, Protegido, Protegido, Protegido, Protegido, SinProteger);
        }

        // Justo antes de enviar se compara la dirección de la conexión ya hecha (el nombre pudo cambiar al volver a conectar): también con los que tuvo.
        [Theory]
        [InlineData("10.0.0.6", "10.0.0.6")]
        [InlineData("otro.ejemplo", "10.0.0.9")]
        public async Task ConexionHechaAlHostNameQueTenia_SigueProtegida(string anterior, string direccion)
        {
            // Arrange
            string? hostName = anterior;
            DestinosSoloLectura destinos = ConConfiguracion("prod.ejemplo", (_, _, _) => hostName);
            _ = await ComprobarAsync(destinos, "root@10.0.0.7");
            hostName = null;

            // Act
            ComprobacionSoloLectura alDeSiempre = await destinos.ComprobarConexionAsync(Destino("root@ventana.ejemplo"), new ExtremoConectado(IPAddress.Parse(direccion)), CancellationToken.None);
            ComprobacionSoloLectura aOtro = await destinos.ComprobarConexionAsync(Destino("root@ventana.ejemplo"), new ExtremoConectado(IPAddress.Parse("10.0.0.7")), CancellationToken.None);

            // Assert
            _ = alDeSiempre.Should().Be(new ComprobacionSoloLectura(true, null, DireccionConectada: IPAddress.Parse(direccion)));
            _ = aOtro.Should().Be(SinProteger);
        }

        // Con el usuario y el puerto de su entrada, como el de ahora: otra entrada del mismo alias no lo hereda.
        [Fact]
        public async Task HostNameAnterior_SoloParaElUsuarioYElPuertoDeSuEntrada()
        {
            // Arrange
            string? hostName = "10.0.0.6";
            DestinosSoloLectura destinos = ConConfiguracion("ana@prod.ejemplo:2222, root@prod.ejemplo", (usuario, _, _) => usuario == "ana" ? hostName : null);
            _ = await ComprobarAsync(destinos, "ana@10.0.0.7:2222");
            hostName = null;

            // Act
            ComprobacionSoloLectura alSuyo = await ComprobarAsync(destinos, "ana@10.0.0.6:2222");
            ComprobacionSoloLectura aOtroPuerto = await ComprobarAsync(destinos, "ana@10.0.0.6");
            ComprobacionSoloLectura deOtroUsuario = await ComprobarAsync(destinos, "root@10.0.0.6:2222");

            // Assert
            _ = (alSuyo, aOtroPuerto, deOtroUsuario).Should().Be((Protegido, SinProteger, SinProteger));
        }

        // Lo que dicen los textos: una entrada que pasa a llevar a otra máquina se ve, como tarde, a los 5 minutos, y entonces se vuelve a preguntar por
        // un HostName anterior que no se resolvía.
        [Fact]
        public void LoRecordado_DuraCincoMinutos() =>
            _ = DestinosSoloLectura.VaciaEnSesion().DuracionRecuerdo.Should().Be(TimeSpan.FromMinutes(5));

        // El que no se resolvió nunca (una errata que se guardó y se corrigió, un servidor retirado) vale solo por su texto: si no, rechazaría las
        // escrituras a todos los destinos hasta reiniciar. Mientras es el de la entrada, falla cerrado, también si vuelve a serlo. Si lleva un punto final,
        // 'ssh -G' lo da con él.
        [Fact]
        public async Task HostNameAnteriorQueNoSeResolvioNunca_NoRechazaLosDemasDestinos()
        {
            // Arrange
            string hostName = "noexiste.ejemplo.";
            DestinosSoloLectura destinos = ConConfiguracion("prod.ejemplo", (_, _, _) => hostName);
            bool? EnEstado() => destinos.IsSoloLecturaSinRed(Destino("root@10.0.0.7"));

            // Act
            ComprobacionSoloLectura conLaErrata = await ComprobarAsync(destinos, "root@10.0.0.7");
            hostName = "10.0.0.6";
            bool? sinComprobar = EnEstado();
            ComprobacionSoloLectura corregida = await ComprobarAsync(destinos, "root@10.0.0.7");
            bool? comprobado = EnEstado();
            ComprobacionSoloLectura porSuTexto = await ComprobarAsync(destinos, "root@noexiste.ejemplo");
            hostName = "noexiste.ejemplo";
            bool? conLaErrataEnEstado = EnEstado();
            ComprobacionSoloLectura conLaErrataOtraVez = await ComprobarAsync(destinos, "root@10.0.0.7");

            // Assert
            ComprobacionSoloLectura fallaCerrado = new(true, "noexiste.ejemplo", Entrada: "prod.ejemplo");
            _ = (conLaErrata, corregida, porSuTexto, conLaErrataOtraVez).Should().Be((fallaCerrado, SinProteger, Protegido, fallaCerrado));
            _ = (sinComprobar, comprobado, conLaErrataEnEstado).Should().Be((null, false, null));
        }

        // El DNS puede tardar 4 s en decir que un nombre no existe: por uno anterior que no se resuelve no se le pregunta en cada escritura. Pasado
        // un rato sí, por si vuelve; y por el de la última lectura, siempre.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task HostNameAnteriorQueNoSeResuelve_SePreguntaDeVezEnCuando(bool isPasadoUnRato)
        {
            // Arrange
            string hostName = "viejo.ejemplo";
            int preguntas = 0;
            bool isDnsCaido = true;
            Task<IPAddress[]> Resolver(string nombre, CancellationToken plazo)
            {
                _ = Interlocked.Increment(ref preguntas);
                return isDnsCaido ? Task.FromException<IPAddress[]>(new SocketException((int)SocketError.TryAgain)) : Task.FromResult<IPAddress[]>([IPAddress.Parse("10.0.0.5")]);
            }

            _ = DestinosSoloLectura.TryParsear("prod.ejemplo", out DestinosSoloLectura destinos, out string? error, Resolver).Should().BeTrue(error);
            destinos.UsarConfiguracionSsh((_, _, _) => hostName);
            if (isPasadoUnRato)
                destinos.DuracionRecuerdo = TimeSpan.Zero;
            async Task<int> PreguntasAlComprobarAsync()
            {
                int antes = preguntas;
                for (int i = 0; i < 3; i++)
                    _ = await ComprobarAsync(destinos, "root@10.0.0.7");
                return preguntas - antes;
            }

            // Act
            int porElActual = await PreguntasAlComprobarAsync();
            hostName = "10.0.0.6";
            int porElAnterior = await PreguntasAlComprobarAsync();
            bool? enEstado = destinos.IsSoloLecturaSinRed(Destino("root@10.0.0.7"));
            isDnsCaido = false;
            ComprobacionSoloLectura alVolverElDns = await ComprobarAsync(destinos, "root@10.0.0.5");
            hostName = "viejo.ejemplo";
            ComprobacionSoloLectura alVolverElHostName = await ComprobarAsync(destinos, "root@10.0.0.5");

            // Assert
            _ = (porElActual, porElAnterior).Should().Be((3, isPasadoUnRato ? 3 : 1));
            _ = enEstado.Should().BeFalse("ssh_status no pregunta al DNS: que toque volver a preguntar no lo hace desconocido");
            _ = (alVolverElDns, alVolverElHostName).Should().Be((isPasadoUnRato ? Protegido : SinProteger, Protegido));
        }

        // El que se resolvía y deja de resolverse vale por las últimas direcciones que tuvo, también caducadas: cada vez que se pregunta por él y
        // mientras no se le vuelve a preguntar.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task HostNameAnteriorQueDejaDeResolverse_ValePorSusUltimasDirecciones(bool isPasadoUnRato)
        {
            // Arrange
            string hostName = "viejo.ejemplo";
            bool isDnsCaido = false;
            Task<IPAddress[]> Resolver(string nombre, CancellationToken _) =>
                isDnsCaido ? Task.FromException<IPAddress[]>(new SocketException((int)SocketError.TryAgain)) : Task.FromResult<IPAddress[]>([IPAddress.Parse("10.0.0.5")]);
            _ = DestinosSoloLectura.TryParsear("prod.ejemplo", out DestinosSoloLectura destinos, out string? error, Resolver).Should().BeTrue(error);
            destinos.UsarConfiguracionSsh((_, _, _) => hostName);
            destinos.DuracionRecuerdo = TimeSpan.Zero;
            _ = await ComprobarAsync(destinos, "root@10.0.0.7");
            (hostName, isDnsCaido) = ("10.0.0.6", true);
            if (!isPasadoUnRato)
                destinos.DuracionRecuerdo = TimeSpan.FromMinutes(5);

            // Act
            ComprobacionSoloLectura[] comprobaciones = [await ComprobarAsync(destinos, "root@10.0.0.5"), await ComprobarAsync(destinos, "root@10.0.0.5"), await ComprobarAsync(destinos, "root@10.0.0.7")];
            bool?[] enEstado = [destinos.IsSoloLecturaSinRed(Destino("root@10.0.0.5")), destinos.IsSoloLecturaSinRed(Destino("root@10.0.0.7"))];

            // Assert
            _ = comprobaciones.Should().Equal(Protegido, Protegido, SinProteger);
            _ = enEstado.Should().Equal(true, false);
        }

        // Las de /etc/hosts, donde el DNS falla en la familia que no está, se preguntan en cada comprobación, pero también son las que tuvo. Y no
        // quitan las que le dio antes el DNS.
        [Fact]
        public async Task HostNameAnteriorQueEstabaEnHosts_ValePorLasQueTuvo()
        {
            // Arrange
            string hostName = "viejo.ejemplo";
            DireccionesPorFamilia dns = new([IPAddress.Parse("10.0.0.5")], [IPAddress.Parse("fd00::5")]);
            string rutaHosts = Path.GetTempFileName();
            try
            {
                _ = DestinosSoloLectura.TryParsear("prod.ejemplo", out DestinosSoloLectura destinos, out string? error, ResolverFalso, (_, _) => Task.FromResult(dns), rutaHosts).Should().BeTrue(error);
                destinos.UsarConfiguracionSsh((_, _, _) => hostName);
                destinos.DuracionRecuerdo = TimeSpan.Zero;
                _ = await ComprobarAsync(destinos, "root@10.0.0.7");
                dns = new DireccionesPorFamilia(null, null);
                await File.WriteAllTextAsync(rutaHosts, "10.0.0.8 viejo.ejemplo\n");
                ComprobacionSoloLectura enHosts = await ComprobarAsync(destinos, "root@10.0.0.7");
                await File.WriteAllTextAsync(rutaHosts, "");
                hostName = "10.0.0.6";

                // Act
                List<ComprobacionSoloLectura> comprobaciones = [];
                foreach (string destino in (string[])["root@10.0.0.8", "root@10.0.0.5", "root@[fd00::5]:22", "root@10.0.0.7"])
                    comprobaciones.Add(await ComprobarAsync(destinos, destino));

                // Assert
                _ = enHosts.Should().Be(SinProteger, "precondición: con el DNS caído vale lo de /etc/hosts");
                _ = comprobaciones.Should().Equal(Protegido, Protegido, Protegido, SinProteger);
            }
            finally
            {
                File.Delete(rutaHosts);
            }
        }

        // Si el DNS solo da una familia y falla en la otra, no basta para la entrada, que falla cerrado, pero la dirección que dio es una de las que tuvo.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task HostNameAnteriorDelQueFallaUnaFamilia_ValePorLaQueDio(bool isLaIpv4)
        {
            // Arrange
            string hostName = "viejo.ejemplo";
            DireccionesPorFamilia dns = isLaIpv4 ? new(null, [IPAddress.Parse("fd00::5")]) : new([IPAddress.Parse("10.0.0.5")], null);
            DestinosSoloLectura destinos = DestinosSoloLectura.ConResolutores("prod.ejemplo", (_, _) => Task.FromResult(new ResultadoResolucion([])), (_, _) => Task.FromResult(dns), () => []);
            destinos.UsarConfiguracionSsh((_, _, _) => hostName);
            ComprobacionSoloLectura mientrasEsElActual = await ComprobarAsync(destinos, "root@10.0.0.7");
            hostName = "10.0.0.6";

            // Act
            string dada = isLaIpv4 ? "root@[fd00::5]:22" : "root@10.0.0.5";
            bool? enEstado = destinos.IsSoloLecturaSinRed(Destino(dada));
            ComprobacionSoloLectura aLaQueDio = await ComprobarAsync(destinos, dada);
            ComprobacionSoloLectura aOtra = await ComprobarAsync(destinos, "root@10.0.0.7");

            // Assert
            _ = mientrasEsElActual.Should().Be(new ComprobacionSoloLectura(true, "viejo.ejemplo", Entrada: "prod.ejemplo"));
            _ = enEstado.Should().BeTrue();
            _ = (aLaQueDio, aOtra).Should().Be((Protegido, SinProteger));
        }

        // Que no se llegara a preguntar por él, porque no hubo tiempo o no se pudo, no dice que no se resuelva: falla cerrado, y se vuelve a intentar.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task HostNameAnteriorPorElQueNoSePregunto_FallaCerrado(bool isSinTiempo)
        {
            // Arrange
            string hostName = "viejo.ejemplo";
            string? incidencia = null;
            DestinosSoloLectura destinos = DestinosSoloLectura.ConResolutores("prod.ejemplo", (_, _) => Task.FromResult(new ResultadoResolucion([])), (_, _) => Task.FromResult(new DireccionesPorFamilia(null, null, incidencia)), () => []);
            destinos.UsarConfiguracionSsh((_, _, _) => hostName);
            _ = await ComprobarAsync(destinos, "root@10.0.0.7");
            hostName = "10.0.0.6";
            if (isSinTiempo)
                destinos.AntiguedadPedidaPrueba = TimeSpan.FromMinutes(1);
            else
                incidencia = "no se pudo lanzar";

            // Act
            ComprobacionSoloLectura sinPreguntar = await ComprobarAsync(destinos, "root@10.0.0.7");
            (destinos.AntiguedadPedidaPrueba, incidencia) = (TimeSpan.Zero, null);
            ComprobacionSoloLectura preguntado = await ComprobarAsync(destinos, "root@10.0.0.7");

            // Assert
            _ = sinPreguntar.Should().Be(isSinTiempo ? new ComprobacionSoloLectura(true, "viejo.ejemplo", IsCupoLleno: true) : new ComprobacionSoloLectura(true, "viejo.ejemplo", Entrada: "prod.ejemplo", Incidencia: "no se pudo lanzar"));
            _ = preguntado.Should().Be(SinProteger);
        }

        // Cada HostName se recuerda al acabar su lectura: mientras ssh tarda con otra entrada (un Match exec), otra llamada puede leer el archivo ya a
        // medio guardar.
        [Fact]
        public async Task OtraEntradaQueTardaEnLeerse_NoRetrasaElRecuerdo()
        {
            // Arrange
            string? hostName = "10.0.0.6";
            int lecturas = 0;
            using ManualResetEventSlim sigue = new();
            using CountdownEvent leidas = new(2);
            DestinosSoloLectura destinos = ConConfiguracion("prod.ejemplo, mi-portatil", (_, servidor, _) =>
            {
                string? dado = servidor == "prod.ejemplo" ? hostName : null;
                bool isPrimeraLlamada = Interlocked.Increment(ref lecturas) <= 2;
                if (isPrimeraLlamada)
                    _ = leidas.Signal();
                if (servidor == "mi-portatil" && isPrimeraLlamada)
                    _ = sigue.Wait(TimeSpan.FromSeconds(30));
                return dado;
            });
            Task<ComprobacionSoloLectura> primera = ComprobarAsync(destinos, "root@10.0.0.7");
            _ = leidas.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue("precondición: la primera llamada está leyendo las dos");
            hostName = null;

            // Act
            Exception? sinRecordar = await Record.ExceptionAsync(() => EsperasPrueba.EsperarHastaAsync(() => destinos.IsSoloLecturaSinRed(Destino("root@10.0.0.6")) is true));
            bool isSinAcabar = !primera.IsCompleted;
            sigue.Set();
            _ = await primera;

            // Assert
            _ = isSinAcabar.Should().BeTrue("precondición: la primera llamada sigue leyendo");
            _ = sinRecordar.Should().BeNull("el HostName ya leído protege a su servidor");
        }

        // Un archivo que cambió mientras ssh lo leía: basta con repetir la llamada, salvo que algo lo cambie en cada lectura.
        [Fact]
        public void ConfiguracionQueCambiaMientrasSeLee_ElRechazoDiceQueSeRepita()
        {
            // Arrange
            const string Incidencia = "'/home/ana/.ssh/config' ha cambiado mientras ssh lo leía";

            // Act
            string mensaje = DestinosSoloLectura.MensajeNoComprobado("ana@10.0.0.7:22", "ssh_exec", "prod", isErrorConfiguracion: true, incidencia: Incidencia);

            // Assert
            _ = mensaje.Should().Contain($"(no se pudo leer la entrada prod con la configuración de ssh: {Incidencia})")
                .And.Contain(": repite la llamada, que lo vuelve a comprobar. Si vuelve a pasar, díselo al usuario: algo cambia ese archivo cada vez que ssh lo lee.")
                .And.NotContain("NATIVE_SSH_CONFIG_SSH");
        }
    }
}
