using System.Linq;
using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Transferencia
{
    public abstract partial class TransferenciaIntegracionTests
    {
        [Fact]
        public async Task Asincrona_DevuelveElIdYLuegoTermina_YSshStatusMuestraElProgreso()
        {
            // Arrange: con un solo canal y trozos pequeños, lo bastante largo para verlo en curso.
            byte[] datos = EnEnvio("grande.bin", Aleatorio(16 * Trozo));
            HerramientasSsh h = Herramientas(Opciones with { CanalesTransferencia = 1 }, TimeSpan.FromMilliseconds(150));

            // Act
            ResultadoComando r = await h.SubirArchivoAsync(Destino, "grande.bin", Remoto("grande.bin"), esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => h.Estado().Transferencias!.Single(t => t.Id == r.Id).Bytes >= 2 * Trozo, TimeSpan.FromSeconds(30));
            ResultadoEstado estado = h.Estado();
            long bytesAntes = estado.Transferencias!.Single(t => t.Id == r.Id).Bytes;
            // Hasta que el progreso avance (otro trozo), no un tiempo fijo; la transferencia sigue en curso: quedan 14 trozos.
            await EsperasPrueba.EsperarHastaAsync(() => h.Estado().Transferencias!.Single(t => t.Id == r.Id).Bytes > bytesAntes, TimeSpan.FromSeconds(30));
            ResultadoEstado despues = h.Estado();
            ResultadoComando fin = await EsperarFinAsync(h, r.Id);
            ResultadoEstado final = h.Estado();

            // Assert
            _ = r.Estado.Should().Be(EstadoPeticionEnum.Ejecutando);
            ResumenTransferencia enCurso = estado.Transferencias!.Single(t => t.Id == r.Id);
            _ = enCurso.Direccion.Should().Be("subida");
            _ = enCurso.BytesTotales.Should().Be(datos.Length);
            _ = enCurso.Estado.Should().Be(EstadoPeticionEnum.Ejecutando);
            _ = enCurso.Porcentaje.Should().BeInRange(0, 100);
            _ = enCurso.BytesPorSegundoMedia.Should().BePositive();
            _ = enCurso.Via.Should().StartWith(Via);
            ResumenTransferencia luego = despues.Transferencias!.Single(t => t.Id == r.Id);
            _ = luego.Bytes.Should().BeGreaterThan(enCurso.Bytes, "el progreso avanza");
            _ = luego.Porcentaje.Should().BeGreaterThan(enCurso.Porcentaje!.Value);
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Completado, fin.Salida);
            ResumenTransferencia terminada = final.Transferencias!.Single(t => t.Id == r.Id);
            _ = terminada.Bytes.Should().Be(datos.Length);
            _ = terminada.Porcentaje.Should().Be(100);
            _ = terminada.Verificacion.Should().Contain("sha256");
            _ = File.ReadAllBytes(Remoto("grande.bin")).Should().Equal(datos);
        }

        [Fact]
        public async Task Cancelar_AMedias_BorraElTemporalYNoColocaNada()
        {
            // Arrange
            _ = EnEnvio("grande.bin", Aleatorio(40 * Trozo));
            HerramientasSsh h = Herramientas(Opciones with { CanalesTransferencia = 1 }, TimeSpan.FromMilliseconds(200));
            ResultadoComando r = await h.SubirArchivoAsync(Destino, "grande.bin", Remoto("grande.bin"), esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => h.Estado().Transferencias!.Single(t => t.Id == r.Id).Bytes > 0 || h.Estado().Transferencias!.Single(t => t.Id == r.Id).Estado.IsFinal(), TimeSpan.FromSeconds(30));

            // Act
            ResultadoComando cancelada = await h.CancelarAsync(r.Id).ComoComando();
            ResultadoComando fin = cancelada.Estado.IsFinal() ? cancelada : await EsperarFinAsync(h, r.Id);

            // Assert
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Cancelado, fin.Salida);
            _ = fin.Salida.Should().Contain("Se borró lo subido");
            _ = File.Exists(Remoto("grande.bin")).Should().BeFalse();
            _ = Directory.GetFiles(DirectorioParciales).Should().BeEmpty();
        }

        // ssh_cancel responde a los pocos segundos aunque la transferencia no haya podido parar (el servidor no contesta; aquí, una lectura
        // que no vuelve): el aviso dice que se pidió. Sin eso, su respuesta era la de una transferencia que nadie ha cancelado.
        [Fact]
        public async Task Cancelar_SinQuePuedaPararTodavia_ElAvisoDiceQueSePidio()
        {
            // Arrange
            _ = EnEnvio("c.bin", Aleatorio(Trozo));
            TaskCompletionSource leyendo = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource soltar = new(TaskCreationOptions.RunContinuationsAsynchronously);
            HerramientasSsh h = new(_gestor, Opciones)
            {
                EnvolverOrigenPrueba = origen => new LecturaQueDispara(origen, () =>
                {
                    _ = leyendo.TrySetResult();
                    _ = soltar.Task.Wait(LimiteRetenida);
                })
            };

            // Act
            ResultadoComando r = await h.SubirArchivoAsync(Destino, "c.bin", Remoto("c.bin"), esperarSegundos: 0).ComoComando();
            await leyendo.Task.WaitAsync(LimiteRetenida);
            ResultadoComando sinCancelar = await h.LeerSalidaAsync(r.Id, esperarSegundos: 0).ComoComando();
            Task<ResultadoComando> cancelacion = h.CancelarAsync(r.Id).ComoComando();
            ResultadoComando cancelandose = await h.LeerSalidaAsync(r.Id, esperarSegundos: 0).ComoComando();
            soltar.SetResult();
            ResultadoComando fin = await cancelacion;

            // Assert
            _ = (sinCancelar.Estado, cancelandose.Estado, fin.Estado).Should().Be((EstadoPeticionEnum.Ejecutando, EstadoPeticionEnum.Ejecutando, EstadoPeticionEnum.Cancelado));
            _ = sinCancelar.Aviso.Should().StartWith("subiendo:").And.NotContain("Cancelación");
            _ = cancelandose.Aviso.Should().StartWith("subiendo:").And.EndWith(". Cancelación pedida: termina cuando el servidor responda o la conexión caiga. Su final, con ssh_output.");
            _ = fin.Aviso.Should().BeNull();
        }

        // Si el borrado del temporal al cancelar falla en el servidor, el mensaje dice por qué (el código y el error de rm), no
        // solo que no se pudo.
        [Fact]
        public async Task Cancelar_ConElBorradoDelTemporalFallido_DiceElCodigoYElErrorDeRm()
        {
            // Arrange: el directorio de los temporales sin permiso de escritura una vez creado el temporal: rm no puede borrarlo.
            _ = EnEnvio("grande.bin", Aleatorio(40 * Trozo));
            HerramientasSsh h = Herramientas(Opciones with { CanalesTransferencia = 1 }, TimeSpan.FromMilliseconds(200));
            ResultadoComando r = await h.SubirArchivoAsync(Destino, "grande.bin", Remoto("grande.bin"), esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => h.Estado().Transferencias!.Single(t => t.Id == r.Id).Bytes > 0 || h.Estado().Transferencias!.Single(t => t.Id == r.Id).Estado.IsFinal(), TimeSpan.FromSeconds(30));
            UnixFileMode modo = File.GetUnixFileMode(DirectorioParciales);
            File.SetUnixFileMode(DirectorioParciales, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            ResultadoComando fin;
            try
            {
                // Act
                ResultadoComando cancelada = await h.CancelarAsync(r.Id).ComoComando();
                fin = cancelada.Estado.IsFinal() ? cancelada : await EsperarFinAsync(h, r.Id);
            }
            finally
            {
                File.SetUnixFileMode(DirectorioParciales, modo);
            }

            // Assert
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Cancelado, fin.Salida);
            _ = fin.Salida.Should().Contain("No se pudo borrar lo subido").And.Contain("código 1").And.Contain("rm:");
            _ = Directory.GetFiles(DirectorioParciales).Should().ContainSingle();
        }

        [Fact]
        public async Task DosTransferenciasAlMismoDestino_LaSegundaFallaCitandoLaPrimera()
        {
            // Arrange
            _ = EnEnvio("grande.bin", Aleatorio(20 * Trozo));
            HerramientasSsh h = Herramientas(Opciones with { CanalesTransferencia = 1 }, TimeSpan.FromMilliseconds(150));
            ResultadoComando primera = await h.SubirArchivoAsync(Destino, "grande.bin", Remoto("grande.bin"), esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => h.Estado().Transferencias!.Single(t => t.Id == primera.Id).Bytes > 0, TimeSpan.FromSeconds(30));

            // Act
            Func<Task> segunda = () => h.SubirArchivoAsync(Destino, "grande.bin", Remoto("grande.bin"), esperarSegundos: 30);
            NativeSshException error = (await segunda.Should().ThrowAsync<NativeSshException>()).Which;
            ResultadoComando fin = await EsperarFinAsync(h, primera.Id);

            // Assert
            _ = error.Message.Should().Contain("Ya hay otra transferencia en curso").And.Contain(primera.Id);
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Completado, fin.Salida);
        }

        [Fact]
        public async Task Desconectar_AMediaSubida_TerminaConErrorYConservaElTemporal()
        {
            // Arrange
            _ = EnEnvio("a.bin", Aleatorio(20 * Trozo));
            HerramientasSsh lenta = Herramientas(Opciones with { CanalesTransferencia = 1 }, TimeSpan.FromMilliseconds(200));
            ResultadoComando r = await lenta.SubirArchivoAsync(Destino, "a.bin", Remoto("a.bin"), esperarSegundos: 0).ComoComando();
            await EsperasPrueba.EsperarHastaAsync(() => lenta.Estado().Transferencias!.Single(t => t.Id == r.Id).Bytes > 0, TimeSpan.FromSeconds(30));

            // Act
            _ = await lenta.DesconectarAsync(Destino);
            ResultadoComando fin = await EsperarFinAsync(lenta, r.Id);

            // Assert
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Error, fin.Salida);
            _ = fin.Salida.Should().Contain("se conserva en el servidor");
            _ = Directory.GetFiles(DirectorioParciales, "*.parcial").Should().ContainSingle();
            _ = File.Exists(Remoto("a.bin")).Should().BeFalse();
        }

        [Fact]
        public async Task DosTransferenciasADestinosDistintos_ConTresCanalesCadaUna_TerminanLasDos()
        {
            // Arrange: 3 + 3 canales pedidos y 4 plazas en la sesión: los de más se retiran sin hacer fallar a nadie.
            byte[] datos = EnEnvio("a.bin", Aleatorio(24 * Trozo));
            byte[] remoto = Aleatorio(24 * Trozo);
            await File.WriteAllBytesAsync(Remoto("b.bin"), remoto);
            HerramientasSsh h = Herramientas(Opciones with { CanalesTransferencia = 3 }, TimeSpan.FromMilliseconds(20));

            // Act
            ResultadoComando subida = await h.SubirArchivoAsync(Destino, "a.bin", Remoto("a.bin"), esperarSegundos: 0).ComoComando();
            ResultadoComando bajada = await h.BajarArchivoAsync(Destino, Remoto("b.bin"), "b.bin", esperarSegundos: 0).ComoComando();
            ResultadoComando finSubida = await EsperarFinAsync(h, subida.Id);
            ResultadoComando finBajada = await EsperarFinAsync(h, bajada.Id);

            // Assert
            _ = finSubida.Estado.Should().Be(EstadoPeticionEnum.Completado, finSubida.Salida);
            _ = finBajada.Estado.Should().Be(EstadoPeticionEnum.Completado, finBajada.Salida);
            _ = File.ReadAllBytes(Remoto("a.bin")).Should().Equal(datos);
            _ = File.ReadAllBytes(Path.Combine(Recepcion, "b.bin")).Should().Equal(remoto);
        }

        // Sin pausa entre trozos (como en producción), cortar con ssh_cancel, ssh_disconnect o el plazo a
        // mitad de la transferencia debe terminarla siempre, soltar sus canales y (con ssh_cancel) borrar sus temporales; por
        // sftp, una lectura que esperaba al servidor se quedaba esperando para siempre al liberar el canal.
        [Theory]
        [InlineData("cancelar")]
        [InlineData("desconectar")]
        [InlineData("plazo")]
        public async Task Cortar_SinPausa_Repetido_TerminaSiempreYSueltaLosCanales(string corte)
        {
            // Arrange
            OpcionesNativeSsh opciones = Opciones with { TamanoTrozoTransferencia = 2 * 1024 * 1024, CanalesTransferencia = 3 };
            byte[] datos = EnEnvio("g.bin", Aleatorio(48 * 1024 * 1024));
            await File.WriteAllBytesAsync(Remoto("g.bin"), datos);
            List<string> colgadas = [];

            // Act
            for (int i = 0; i < 12; i++)
            {
                bool isSubida = i % 2 == 0;
                HerramientasSsh h = new(_gestor, opciones);
                int plazo = corte == "plazo" ? 1 : 600;
                ResultadoComando r = isSubida
                    ? await h.SubirArchivoAsync(Destino, "g.bin", Remoto($"s{i}.bin"), overwrite: true, timeoutSegundos: plazo, esperarSegundos: 0).ComoComando()
                    : await h.BajarArchivoAsync(Destino, Remoto("g.bin"), $"b{i}.bin", timeoutSegundos: plazo, esperarSegundos: 0).ComoComando();
                await EsperasPrueba.EsperarHastaAsync(() => h.Estado().Transferencias!.Single(t => t.Id == r.Id) is { } t && (t.Bytes > i % 4 * 4L * 1024 * 1024 || t.Estado.IsFinal()), TimeSpan.FromSeconds(60));
                if (corte == "cancelar")
                    _ = await h.CancelarAsync(r.Id);
                else if (corte == "desconectar")
                    _ = await h.DesconectarAsync(Destino);

                ResultadoComando fin = await h.LeerSalidaAsync(r.Id, 0, 30).ComoComando();
                if (!fin.Estado.IsFinal())
                    colgadas.Add($"{i} ({(isSubida ? "subida" : "bajada")}): sigue en {fin.Estado}");
                else if (corte == "cancelar" && fin.Estado == EstadoPeticionEnum.Cancelado && File.Exists(Path.Combine(ParcialesRecepcion, $".b{i}.bin.ns_parcial")))
                    colgadas.Add($"{i}: cancelada sin borrar su temporal local");
                if (corte == "desconectar")
                    await Task.Delay(TimeSpan.FromSeconds(8)); // el limitador de conexiones nuevas (4 cada 30 s)
            }

            // Assert
            _ = colgadas.Should().BeEmpty();
            await EsperasPrueba.EsperarHastaAsync(() => Herramientas().Estado().Sesiones.All(s => s.CanalesExecActivos == 0), TimeSpan.FromSeconds(30));
        }

        // ssh_disconnect interrumpe las transferencias de la sesión también entre un trozo y otro (aquí, durante la pausa de
        // pruebas antes del primero, de una hora): la transferencia termina en seguida con el error del cierre, como cualquier
        // corte (lo subido o bajado se conserva para reanudar), en lugar de seguir hasta su plazo.
        [Theory]
        [InlineData("subida")]
        [InlineData("bajada")]
        public async Task Disconnect_ConLaTransferenciaEntreTrozos_LaInterrumpeEnSeguida(string direccion)
        {
            // Arrange
            byte[] datos = Aleatorio(4 * Trozo);
            if (direccion == "subida")
                _ = EnEnvio("p.bin", datos);
            else
                await File.WriteAllBytesAsync(Remoto("p.bin"), datos);
            HerramientasSsh h = Herramientas(Opciones with { CanalesTransferencia = 1 }, TimeSpan.FromHours(1));
            ResultadoComando r = direccion == "subida"
                ? await h.SubirArchivoAsync(Destino, "p.bin", Remoto("p_subido.bin"), esperarSegundos: 0).ComoComando()
                : await h.BajarArchivoAsync(Destino, Remoto("p.bin"), "p.bin", esperarSegundos: 0).ComoComando();
            // Con la vía ya elegida (Via): por canales exec, el trabajador ya está en su pausa, que solo corta el token de la
            // transferencia; antes, en el intento de sftp, el cierre la interrumpía por otra vía y la prueba no lo distinguía.
            await EsperasPrueba.EsperarHastaAsync(() => h.Estado().Transferencias!.Single(t => t.Id == r.Id) is { Fase: "subiendo" or "bajando", Via: not null }, TimeSpan.FromSeconds(30));

            // Act
            _ = (await h.DesconectarAsync(Destino)).IsHecho.Should().BeTrue();
            await _gestor.BuscarPeticion(r.Id).Finalizacion.WaitAsync(TimeSpan.FromSeconds(60));
            ResultadoComando fin = await h.LeerSalidaAsync(r.Id, 0, 1).ComoComando();

            // Assert
            _ = fin.Estado.Should().Be(EstadoPeticionEnum.Error, fin.Salida);
            // Por sftp lo dice el canal («durante la transferencia»), por canales exec la sesión («durante la operación»).
            _ = fin.Salida.Should().Contain($"La sesión con {Destino} se cerró (ssh_disconnect) durante la ");
            _ = File.Exists(Remoto("p_subido.bin")).Should().BeFalse();
            _ = _gestor.ListarSesiones().Should().BeEmpty();
        }
    }
}
