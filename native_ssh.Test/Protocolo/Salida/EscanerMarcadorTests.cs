using FluentAssertions;
using System.Linq;
using System.Text;
using NativeSsh.Buffers;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Protocolo.Salida;

namespace NativeSsh.Test.Protocolo.Salida
{
    public class EscanerMarcadorTests
    {
        private static readonly Guid Id = Guid.Parse("0123456789abcdef0123456789abcdef");
        private static readonly Guid Otro = Guid.Parse("fedcba9876543210fedcba9876543210");

        private static string Marcador(Guid id, int codigo) => $"__NSX_{id:N}_{codigo}__\n";

        private static BufferSalida NuevaSalida() => new(1 << 20, TimeProvider.System);

        private static string Texto(BufferSalida salida)
        {
            byte[] destino = new byte[(int)salida.Longitud];
            LecturaSalida lectura = salida.Leer(0, destino);
            return Encoding.UTF8.GetString(destino, 0, lectura.Copiados);
        }

        private static EscanerMarcador Nuevo(Guid id, Guid? ignorado = null)
        {
            EscanerMarcador escaner = new(1024);
            escaner.Reiniciar(id, ignorado);
            return escaner;
        }

        private static (bool IsCompleto, int Codigo) Alimentar(EscanerMarcador escaner, BufferSalida salida, params string[] bloques)
        {
            foreach (string bloque in bloques)
                if (escaner.Procesar(Encoding.UTF8.GetBytes(bloque), salida, out int codigo))
                    return (true, codigo);

            return (false, 0);
        }

        // La red del prompt (marca R con el id de la red) tras la marca de inicio del envío esperado y sin su marcador final:
        // bash abandonó la línea del comando. Antes de la marca de inicio (la vuelta al prompt de otro envío) se quita sin
        // terminar nada. Las dos marcas salen de la salida.
        [Fact]
        public void RedTrasLaMarcaDeInicio_LineaAbandonada()
        {
            // Arrange
            Guid red = Guid.Parse("11111111111111111111111111111111");
            EscanerMarcador escaner = new(1024);
            escaner.Reiniciar(Id, idRed: red);
            BufferSalida salida = NuevaSalida();

            // Act
            bool isCompletoAntes = Alimentar(escaner, salida, $"__NSR_{red:N}__\n__NSS_{Id:N}__\nsalida\n").IsCompleto;
            (bool IsCompleto, int Codigo) despues = Alimentar(escaner, salida, $"__NSR_{red:N}__\n");

            // Assert
            _ = isCompletoAntes.Should().BeFalse("la vuelta al prompt de antes de la marca de inicio no es de este envío");
            _ = escaner.IsInicioVisto.Should().BeTrue();
            _ = despues.Should().Be((true, MarcadorFin.CodigoLineaAbandonada));
            _ = Texto(salida).Should().Be("salida\n");
        }

        // Entre el marcador final de un envío y el envío siguiente nadie espera nada, pero el shell aún puede imprimir una marca: la de su
        // prompt al terminar de abrirse. Cortada en cualquier punto, con lo de delante leído antes de esperar al siguiente (en el bloque del
        // marcador final o en otro) y el resto después, ninguna parte sale como salida de ese envío.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void MarcaCortadaEntreDosEnvios_NoSaleEnElSiguiente(bool isEnElBloqueDelFinal)
        {
            // Arrange
            Guid red = Guid.Parse("11111111111111111111111111111111");
            string marca = $"__NSR_{red:N}__\n";
            List<string> sueltos = [];

            // Act
            for (int corte = 1; corte < marca.Length; corte++)
            {
                EscanerMarcador escaner = new(1024);
                escaner.Reiniciar(Id, idRed: red);
                BufferSalida salida = NuevaSalida();
                string final = $"__NSS_{Id:N}__\nantes\n{Marcador(Id, 0)}";
                bool isFinal = isEnElBloqueDelFinal
                    ? Alimentar(escaner, salida, final + "ruido entre los dos\n" + marca[..corte]).IsCompleto
                    : Alimentar(escaner, salida, final).IsCompleto && !Alimentar(escaner, salida, "ruido entre los dos\n" + marca[..corte]).IsCompleto;
                escaner.Reiniciar(Otro, idRed: red);
                (bool IsCompleto, int Codigo) siguiente = Alimentar(escaner, salida, marca[corte..], $"__NSS_{Otro:N}__\ndespues\n", Marcador(Otro, 3));
                if (!isFinal || siguiente != (true, 3) || Texto(salida) != "antes\ndespues\n")
                    sueltos.Add($"{corte}: {isFinal} {siguiente} «{Texto(salida)}»");
            }

            // Assert
            _ = sueltos.Should().BeEmpty();
        }

        // Lo que llega entre dos envíos y acaba en algo que podría ser el principio de una marca (un proceso de fondo que escribe 'algo_') se
        // retiene por si lo es. Si luego no lo es, no sale: esos bytes no son del envío siguiente. Lo que llega ya con él sí, también lo que
        // sigue a lo retenido. En trozos: lo que decide puede tardar más de una lectura.
        [Theory]
        [InlineData("algo_", "despues\n", "despues\n")]
        [InlineData("algo__", "despues\n", "despues\n")]
        [InlineData("algo__N", "S no es marca\n", "S no es marca\n")]
        [InlineData("algo__NSX_0123", "456 tampoco\n", "456 tampoco\n")]
        [InlineData("__NSR_1111111111111111111111111111111", "zz\n", "zz\n")]
        [InlineData("algo_", "_suyo_\n", "_suyo_\n")]
        [InlineData("algo_", "|_|NS|X|_suyo\n", "_NSX_suyo\n")]
        [InlineData("algo_|_", "despues\n", "despues\n")]
        [InlineData("algo_", "|_\n__NSX_ suyo\n", "_\n__NSX_ suyo\n")]
        public void RestoSinMarcaEntreDosEnvios_NoSaleEnElSiguiente(string entre, string despues, string esperado)
        {
            // Arrange
            EscanerMarcador escaner = Nuevo(Id);
            BufferSalida salida = NuevaSalida();

            // Act
            bool isFinal = Alimentar(escaner, salida, "antes\n" + Marcador(Id, 0)).IsCompleto;
            _ = Alimentar(escaner, salida, entre.Split('|'));
            escaner.Reiniciar(Otro);
            (bool IsCompleto, int Codigo) siguiente = Alimentar(escaner, salida, [.. despues.Split('|', StringSplitOptions.RemoveEmptyEntries), Marcador(Otro, 3)]);

            // Assert
            _ = (isFinal, siguiente).Should().Be((true, (true, 3)));
            _ = Texto(salida).Should().Be("antes\n" + esperado);
        }

        // Tras interrumpir un envío (ReiniciarTrasInterrupcion), cuándo consta que su orden ya no lee el terminal: con su marcador final, con
        // la marca de la red detrás de la suya de inicio, o con la segunda de la red si la de inicio no ha llegado (la primera es la del
        // propio envío, de antes de que la orden empiece). Con una recuperación reenviada pendiente (isReenviada) puede haber una de más.
        // El marcador final que da el código de otro shell no lo dice por sí solo. Marcas, las de antes del Ctrl+C y las de después: S,
        // la de inicio; R, la de la red; X, el marcador final; Z, el de otro shell.
        [Theory]
        [InlineData("RS", "", false, false)]
        [InlineData("RS", "R", false, true)]
        [InlineData("RS", "X", true, true)]
        [InlineData("RS", "Z", true, false)]
        [InlineData("RS", "ZR", true, true)]
        [InlineData("RS", "RZ", true, true)]
        [InlineData("R", "", false, false)]
        [InlineData("R", "R", false, true)]
        [InlineData("R", "S", false, false)]
        [InlineData("R", "SR", false, true)]
        [InlineData("R", "R", false, false, true)]
        [InlineData("R", "RR", false, true, true)]
        [InlineData("", "", false, false)]
        [InlineData("", "R", false, false)]
        [InlineData("", "RS", false, false)]
        [InlineData("", "RSR", false, true)]
        [InlineData("", "RR", false, true)]
        [InlineData("", "X", true, true)]
        public void TrasInterrumpir_ConstaQuienLeeElTerminal(string antes, string despues, bool isFinVisto, bool isLibre, bool isReenviada = false)
        {
            // Arrange
            Guid red = Guid.Parse("11111111111111111111111111111111");
            EscanerMarcador escaner = new(1024);
            BufferSalida salida = NuevaSalida();
            // La orden anterior de la sesión, con sus vueltas al prompt: no cuentan para esta.
            escaner.Reiniciar(Otro, idRed: red);
            _ = Alimentar(escaner, salida, $"__NSR_{red:N}__\n", $"__NSR_{red:N}__\n", $"__NSR_{red:N}__\n");
            escaner.Reiniciar(Id, isReenviada ? Guid.Parse("22222222222222222222222222222222") : null, idRed: red);
            string[] Marcas(string letras) => [.. letras.Select(m => m switch { 'S' => $"__NSS_{Id:N}__\n", 'R' => $"__NSR_{red:N}__\n", 'Z' => Marcador(Id, MarcadorFin.CodigoShellAnidado), _ => Marcador(Id, 0) })];
            _ = Alimentar(escaner, salida, Marcas(antes));
            escaner.ReiniciarTrasInterrupcion(Otro, Id);

            // Act
            bool isCompleto = Alimentar(escaner, salida, Marcas(despues)).IsCompleto;
            (bool, bool) tras = (escaner.IsFinInterrumpidoVisto, escaner.IsTerminalLibre);
            escaner.Reiniciar(Otro, idRed: red);

            // Assert
            _ = isCompleto.Should().BeFalse();
            _ = tras.Should().Be((isFinVisto, isLibre));
            _ = (escaner.IsFinInterrumpidoVisto, escaner.IsTerminalLibre).Should().Be((false, false), "un envío nuevo empieza de cero");
            _ = Texto(salida).Should().BeEmpty();
        }

        // El recuento de lo tecleado que descartó la cola anterior (marca N con el id del envío anterior o el de la red) se
        // suma solo antes de la marca de inicio; después, una marca así es salida del comando.
        [Fact]
        public void Recuento_AntesDeLaMarcaDeInicioSeSumaYDespuesEsSalida()
        {
            // Arrange
            Guid anterior = Guid.Parse("22222222222222222222222222222222");
            EscanerMarcador escaner = new(1024);
            escaner.Reiniciar(Id, idRecuento: anterior);
            BufferSalida salida = NuevaSalida();

            // Act
            (bool isCompleto, int codigo) = Alimentar(escaner, salida, $"__NSN_{anterior:N}_3__\n__NSN_00000000000000000000000000000000_2__\n__NSS_{Id:N}__\n__NSN_{anterior:N}_7__\n" + Marcador(Id, 0));

            // Assert
            _ = (isCompleto, codigo).Should().Be((true, 0));
            _ = escaner.LineasDescartadas.Should().Be(5);
            _ = Texto(salida).Should().Be($"__NSN_{anterior:N}_7__\n");
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(42)]
        [InlineData(255)]
        public void BloqueUnico_DetectaYExtraeCodigo(int codigo)
        {
            // Arrange
            EscanerMarcador escaner = Nuevo(Id);
            BufferSalida salida = NuevaSalida();

            // Act
            (bool IsCompleto, int Codigo) resultado = Alimentar(escaner, salida, "hola\n" + Marcador(Id, codigo));

            // Assert
            _ = resultado.Should().Be((true, codigo));
            _ = Texto(salida).Should().Be("hola\n");
            _ = escaner.IsActivo.Should().BeFalse();
        }

        [Fact]
        public void MarcadorPartido_EnCualquierPosicion()
        {
            // Arrange
            string flujo = "salida previa\n" + Marcador(Id, 7);
            for (int corte = 1; corte < flujo.Length; corte++)
            {
                EscanerMarcador escaner = Nuevo(Id);
                BufferSalida salida = NuevaSalida();

                // Act
                (bool isCompleto, int codigo) = Alimentar(escaner, salida, flujo[..corte], flujo[corte..]);

                // Assert
                _ = isCompleto.Should().BeTrue($"corte {corte}");
                _ = codigo.Should().Be(7);
                _ = Texto(salida).Should().Be("salida previa\n");
            }
        }

        [Fact]
        public void ByteAByte()
        {
            // Arrange
            EscanerMarcador escaner = Nuevo(Id);
            BufferSalida salida = NuevaSalida();
            string flujo = "abc" + Marcador(Id, 3);

            // Act
            (bool IsCompleto, int Codigo) resultado = Alimentar(escaner, salida, [.. flujo.Select(c => c.ToString())]);

            // Assert
            _ = resultado.Should().Be((true, 3));
            _ = Texto(salida).Should().Be("abc");
        }

        // Marcador con el recuento de líneas tecleadas que el comando no leyó y la cola descartó (EscribirComando):
        // "__NSX_<id>_<código>_<descartadas>__"; sin recuento, Descartadas = 0.
        [Theory]
        [InlineData(0, 1)]
        [InlineData(7, 2)]
        [InlineData(130, 999999)]
        public void MarcadorConDescartadas_DaCodigoYRecuento(int codigo, int descartadas)
        {
            // Arrange
            EscanerMarcador escaner = Nuevo(Id);
            BufferSalida salida = NuevaSalida();

            // Act
            (bool IsCompleto, int Codigo) resultado = Alimentar(escaner, salida, $"hola\n__NSX_{Id:N}_{codigo}_{descartadas}__\n");

            // Assert
            _ = resultado.Should().Be((true, codigo));
            _ = escaner.LineasDescartadas.Should().Be(descartadas);
            _ = Texto(salida).Should().Be("hola\n");
        }

        [Fact]
        public void MarcadorSinDescartadas_TrasUnoConEllas_DaCero()
        {
            // Arrange
            EscanerMarcador escaner = Nuevo(Id);
            BufferSalida salida = NuevaSalida();
            _ = Alimentar(escaner, salida, $"__NSX_{Id:N}_0_3__\n").IsCompleto.Should().BeTrue();

            // Act
            escaner.Reiniciar(Otro);
            (bool isCompleto, _) = Alimentar(escaner, salida, Marcador(Otro, 0));

            // Assert
            _ = isCompleto.Should().BeTrue();
            _ = escaner.LineasDescartadas.Should().Be(0);
        }

        [Fact]
        public void MarcadorConDescartadas_PartidoEnCualquierPosicion()
        {
            // Arrange
            string flujo = $"salida previa\n__NSX_{Id:N}_7_12__\n";
            for (int corte = 1; corte < flujo.Length; corte++)
            {
                EscanerMarcador escaner = Nuevo(Id);
                BufferSalida salida = NuevaSalida();

                // Act
                (bool isCompleto, int codigo) = Alimentar(escaner, salida, flujo[..corte], flujo[corte..]);

                // Assert
                _ = isCompleto.Should().BeTrue($"corte {corte}");
                _ = (codigo, escaner.LineasDescartadas).Should().Be((7, 12), $"corte {corte}");
                _ = Texto(salida).Should().Be("salida previa\n");
            }
        }

        // El recuento lleva como mucho MarcadorFin.MaxDigitosDescartadas cifras y termina en "__": lo demás es texto.
        [Fact]
        public void MarcadorConDescartadasMalFormado_SeEmiteComoTexto()
        {
            // Arrange
            EscanerMarcador escaner = Nuevo(Id);
            BufferSalida salida = NuevaSalida();
            string imitaciones = $"__NSX_{Id:N}_0_1234567__\n__NSX_{Id:N}_0_x__\n__NSX_{Id:N}_0_12_x\n__NSX_{Id:N}_0_12x__\n";

            // Act & Assert
            _ = Alimentar(escaner, salida, imitaciones).IsCompleto.Should().BeFalse();
            _ = Alimentar(escaner, salida, Marcador(Id, 0)).IsCompleto.Should().BeTrue();
            _ = Texto(salida).Should().Be(imitaciones);
        }

        [Fact]
        public void SaltoDeLineaDelMarcadorConDescartadas_EnElBloqueSiguiente_SeDescarta()
        {
            // Arrange
            EscanerMarcador escaner = Nuevo(Id);
            BufferSalida primera = NuevaSalida();
            _ = Alimentar(escaner, primera, $"__NSX_{Id:N}_0_2__").IsCompleto.Should().BeTrue();

            // Act
            escaner.Reiniciar(Otro);
            BufferSalida segunda = NuevaSalida();
            _ = Alimentar(escaner, segunda, "\nresto");

            // Assert
            _ = Texto(segunda).Should().Be("resto");
        }

        // El marcador ignorado (el del comando interrumpido, o el reenvío de una recuperación) se traga, y su recuento se suma
        // al del bueno: también son líneas descartadas antes del envío esperado (ConstructorComando.EscribirCola).
        [Fact]
        public void IdIgnoradoConDescartadas_SeTragaYSumaSuRecuentoAlDelBueno()
        {
            // Arrange
            EscanerMarcador escaner = Nuevo(Otro, Id);
            BufferSalida salida = NuevaSalida();

            // Act
            (bool IsCompleto, int Codigo) resultado = Alimentar(escaner, salida, $"a__NSX_{Id:N}_0_5__\nb__NSX_{Otro:N}_130_2__\n");

            // Assert
            _ = resultado.Should().Be((true, 130));
            _ = escaner.LineasDescartadas.Should().Be(7);
            _ = Texto(salida).Should().Be("ab");
        }

        // Reiniciar empieza el recuento de cero; la suma no pasa del tope.
        [Fact]
        public void Reiniciar_EmpiezaDeCeroYLaSumaNoPasaDelTope()
        {
            // Arrange
            EscanerMarcador escaner = Nuevo(Otro, Id);

            // Act
            _ = Alimentar(escaner, NuevaSalida(), $"__NSX_{Id:N}_0_{MarcadorFin.MaxLineasDescartadas}__\n__NSX_{Otro:N}_130_4__\n");
            int sumado = escaner.LineasDescartadas;
            escaner.Reiniciar(Id);
            int reiniciado = escaner.LineasDescartadas;

            // Assert
            _ = sumado.Should().Be(MarcadorFin.MaxLineasDescartadas);
            _ = reiniciado.Should().Be(0);
        }

        [Fact]
        public void MarcadorDeOtraPeticion_SeTrataComoTexto()
        {
            // Arrange
            EscanerMarcador escaner = Nuevo(Id);
            BufferSalida salida = NuevaSalida();
            string ajeno = "a" + Marcador(Otro, 0) + "b";

            // Act & Assert
            _ = Alimentar(escaner, salida, ajeno).IsCompleto.Should().BeFalse();
            _ = Alimentar(escaner, salida, Marcador(Id, 0)).IsCompleto.Should().BeTrue();
            _ = Texto(salida).Should().Be(ajeno);
        }

        [Fact]
        public void EcoDelComando_NoDisparaElMarcador()
        {
            // Arrange
            EscanerMarcador escaner = Nuevo(Id);
            BufferSalida salida = NuevaSalida();
            string eco = $"printf '%s_%s_%d__\\n' '__NSX' '{Id:N}' \"$__ns_rc\"; read -r __ns_d; unset __ns_d\n";

            // Act & Assert
            _ = Alimentar(escaner, salida, eco).IsCompleto.Should().BeFalse();
            _ = Texto(salida).Should().Be(eco);
        }

        [Fact]
        public void IdIgnorado_SeTragaSinEmitir()
        {
            // Arrange
            EscanerMarcador escaner = Nuevo(Otro, Id);
            BufferSalida salida = NuevaSalida();

            // Act
            (bool IsCompleto, int Codigo) resultado = Alimentar(escaner, salida, "a" + Marcador(Id, 0) + "b" + Marcador(Otro, 130));

            // Assert
            _ = resultado.Should().Be((true, 130));
            _ = Texto(salida).Should().Be("ab");
        }

        [Fact]
        public void Imitaciones_SeEmitenComoTexto()
        {
            // Arrange
            EscanerMarcador escaner = Nuevo(Id);
            BufferSalida salida = NuevaSalida();
            string imitaciones = $"__NSX_zz\n__NSX_{Id:N}_1234__\n__NSX_{Id:N}_x__\n";

            // Act & Assert
            _ = Alimentar(escaner, salida, imitaciones).IsCompleto.Should().BeFalse();
            _ = Alimentar(escaner, salida, Marcador(Id, 0)).IsCompleto.Should().BeTrue();
            _ = Texto(salida).Should().Be(imitaciones);
        }

        [Fact]
        public void SaltoDeLineaDelMarcador_EnElBloqueSiguiente_SeDescarta()
        {
            // Arrange
            EscanerMarcador escaner = Nuevo(Id);
            BufferSalida primera = NuevaSalida();
            _ = Alimentar(escaner, primera, Marcador(Id, 0).TrimEnd('\n')).IsCompleto.Should().BeTrue();

            // Act
            escaner.Reiniciar(Otro);
            BufferSalida segunda = NuevaSalida();
            _ = Alimentar(escaner, segunda, "\nresto");

            // Assert
            _ = Texto(segunda).Should().Be("resto");
        }

        [Fact]
        public void PrefijoParcial_SeRetieneHastaResolverse()
        {
            // Arrange
            EscanerMarcador escaner = Nuevo(Id);
            BufferSalida salida = NuevaSalida();

            // Act
            _ = Alimentar(escaner, salida, "texto__NS");
            _ = Texto(salida).Should().Be("texto");

            // Assert
            _ = Alimentar(escaner, salida, "Xfin");
            _ = Texto(salida).Should().Be("texto__NSXfin");
        }

        [Fact]
        public void Inactivo_NoEmiteNada()
        {
            // Arrange
            EscanerMarcador escaner = new(1024);
            BufferSalida salida = NuevaSalida();

            // Act & Assert
            _ = Alimentar(escaner, salida, "hola" + Marcador(Id, 0)).IsCompleto.Should().BeFalse();
            _ = salida.Longitud.Should().Be(0);
        }

        [Fact]
        public void BloqueMayorQueElMaximo_Lanza()
        {
            // Arrange
            EscanerMarcador escaner = new(4);
            escaner.Reiniciar(Id);

            // Act & Assert
            _ = FluentActions.Invoking(() => escaner.Procesar(new byte[5], null, out _)).Should().Throw<ArgumentOutOfRangeException>();
        }

        [Fact]
        public void Reiniciar_ConservaBytesRetenidos()
        {
            // Arrange
            EscanerMarcador escaner = Nuevo(Id);
            BufferSalida primera = NuevaSalida();
            _ = Alimentar(escaner, primera, "texto__NS");
            _ = Texto(primera).Should().Be("texto");

            // Act
            escaner.Reiniciar(Otro);
            BufferSalida segunda = NuevaSalida();
            _ = Alimentar(escaner, segunda, "Xresto");

            // Assert
            _ = Texto(segunda).Should().Be("__NSXresto");
        }

        // La recuperación de un envío interrumpido antes de que llegara nada suyo (SesionShell.InterrumpirAsync): lo que el
        // shell imprimió de ese envío llega ya con el escáner esperando el marcador de la recuperación. El recuento de la cola
        // anterior (con el id del recuento que esperaba el envío) se suma y la marca de inicio del envío ignorado, su marcador
        // final y su recuento se quitan; ninguna línea del protocolo pasa a la salida.
        [Fact]
        public void RecuperacionAntesDeLaMarcaDeInicio_QuitaElRecuentoAnteriorYLasMarcasDelEnvioIgnorado()
        {
            // Arrange
            Guid anterior = Guid.Parse("22222222222222222222222222222222");
            Guid recuperacion = Guid.Parse("33333333333333333333333333333333");
            Guid red = Guid.Parse("11111111111111111111111111111111");
            EscanerMarcador escaner = new(1024);
            escaner.Reiniciar(Id, idRecuento: anterior, idRed: red);
            escaner.ReiniciarTrasInterrupcion(recuperacion, Id);
            BufferSalida salida = NuevaSalida();

            // Act
            (bool isCompleto, int codigo) = Alimentar(escaner, salida, $"__NSN_{anterior:N}_2__\n__NSR_{red:N}__\n__NSS_{Id:N}__\nparcial\n", Marcador(Id, 0), $"__NSN_{Id:N}_1__\n", Marcador(recuperacion, 130));

            // Assert
            _ = (isCompleto, codigo).Should().Be((true, 130));
            _ = Texto(salida).Should().Be("parcial\n");
            _ = escaner.LineasDescartadas.Should().Be(3);
            _ = escaner.IsInicioVisto.Should().BeFalse();
        }
        // La transición de la recuperación (SesionShell.InterrumpirAsync) hereda lo que el envío interrumpido aún esperaba: el
        // recuento de la cola anterior, el marcador de la recuperación reenviada que él ignoraba y su propia marca de inicio.
        [Fact]
        public void ReiniciarTrasInterrupcion_SinMarcaDeInicio_HeredaLoQueEsperabaElEnvio()
        {
            // Arrange
            Guid anterior = Guid.Parse("22222222222222222222222222222222");
            Guid recuperacion = Guid.Parse("33333333333333333333333333333333");
            Guid reenviada = Guid.Parse("44444444444444444444444444444444");
            Guid red = Guid.Parse("11111111111111111111111111111111");
            EscanerMarcador escaner = new(1024);
            escaner.Reiniciar(Id, reenviada, anterior, red);
            escaner.ReiniciarTrasInterrupcion(recuperacion, Id);
            BufferSalida salida = NuevaSalida();

            // Act
            (bool isCompleto, int codigo) = Alimentar(escaner, salida, Marcador(reenviada, 130), $"__NSN_{anterior:N}_2__\n__NSS_{Id:N}__\nparcial\n__NSS_{Id:N}__\n", Marcador(Id, 0), Marcador(recuperacion, 130));

            // Assert
            _ = (isCompleto, codigo).Should().Be((true, 130));
            _ = Texto(salida).Should().Be($"parcial\n__NSS_{Id:N}__\n", "la marca de inicio del interrumpido solo se quita una vez");
            _ = escaner.LineasDescartadas.Should().Be(2);
        }

        // Con la marca de inicio del envío ya vista, lo que él esperaba llegó antes que ella: la recuperación solo ignora sus
        // marcas. Un recuento con el id de la cola anterior es ya salida del comando, y otro envío no es el interrumpido.
        [Fact]
        public void ReiniciarTrasInterrupcion_ConMarcaDeInicio_NoHeredaNada()
        {
            // Arrange
            Guid anterior = Guid.Parse("22222222222222222222222222222222");
            Guid recuperacion = Guid.Parse("33333333333333333333333333333333");
            EscanerMarcador escaner = new(1024);
            escaner.Reiniciar(Id, idRecuento: anterior);
            BufferSalida salida = NuevaSalida();
            _ = Alimentar(escaner, salida, $"__NSN_{anterior:N}_1__\n__NSS_{Id:N}__\n");
            escaner.ReiniciarTrasInterrupcion(recuperacion, Id);

            // Act
            (bool isCompleto, int codigo) = Alimentar(escaner, salida, $"__NSN_{anterior:N}_5__\n__NSS_{Id:N}__\n", Marcador(Id, 0), Marcador(recuperacion, 130));

            // Assert
            _ = (isCompleto, codigo).Should().Be((true, 130));
            _ = Texto(salida).Should().Be($"__NSN_{anterior:N}_5__\n__NSS_{Id:N}__\n");
            _ = escaner.LineasDescartadas.Should().Be(1);
        }

        // Si el id que se da por interrumpido no es el esperado, no se hereda nada de él.
        [Fact]
        public void ReiniciarTrasInterrupcion_DeOtroEnvio_NoHeredaNada()
        {
            // Arrange
            Guid anterior = Guid.Parse("22222222222222222222222222222222");
            Guid recuperacion = Guid.Parse("33333333333333333333333333333333");
            EscanerMarcador escaner = new(1024);
            escaner.Reiniciar(Id, idRecuento: anterior);
            escaner.ReiniciarTrasInterrupcion(recuperacion, Otro);
            BufferSalida salida = NuevaSalida();

            // Act
            (bool isCompleto, int codigo) = Alimentar(escaner, salida, $"__NSN_{anterior:N}_2__\n__NSS_{Otro:N}__\n", Marcador(Otro, 0), Marcador(recuperacion, 130));

            // Assert
            _ = (isCompleto, codigo).Should().Be((true, 130));
            _ = Texto(salida).Should().Be($"__NSN_{anterior:N}_2__\n__NSS_{Otro:N}__\n");
        }

        // La ventana de trabajo del escáner vive lo que la sesión: lo que pasa por ella (la salida del terminal: el archivo
        // en base64 de la lectura de ssh_replace_file_content, lo que imprime un comando) no se queda. Tras cada bloque solo
        // conserva los bytes retenidos (el principio de una posible marca); el resto, a cero. Antes, un bloque más corto que
        // el anterior dejaba la cola del anterior hasta que otro la pisara (medido con el escáner de memoria: una copia del
        // final del base64 tras un reemplazo).
        [Theory]
        [InlineData("SECRETO-EN-LA-SALIDA\nmás salida\n", 0)]
        [InlineData("SECRETO-EN-LA-SALIDA\n__NSX_0123", 10)]
        [InlineData("SECRETO-EN-LA-SALIDA\n__NSX_0123456789abcdef0123456789abcdef_0__\nresto tras el marcador\n", 0)]
        public void Procesar_NoDejaEnLaVentanaLoQueYaEmitio(string bloque, int retenidos)
        {
            // Arrange
            EscanerMarcador escaner = Nuevo(Id);
            BufferSalida salida = NuevaSalida();
            byte[] ventana = (byte[])typeof(EscanerMarcador).GetField("_ventana", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(escaner)!;

            // Act
            _ = escaner.Procesar(Encoding.UTF8.GetBytes(bloque), salida, out _);

            // Assert
            _ = Texto(salida).Should().StartWith("SECRETO-EN-LA-SALIDA\n");
            _ = Encoding.UTF8.GetString(ventana, 0, retenidos).Should().Be(bloque[^retenidos..]);
            _ = ventana.AsSpan(retenidos).IndexOfAnyExcept((byte)0).Should().Be(-1, "lo que ya salió de la ventana no se queda en ella");
        }

        // Al desactivarlo (el canal se cierra o se abandona), tampoco quedan los bytes retenidos.
        [Fact]
        public void Desactivar_DejaLaVentanaACero()
        {
            // Arrange
            EscanerMarcador escaner = Nuevo(Id);
            byte[] ventana = (byte[])typeof(EscanerMarcador).GetField("_ventana", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(escaner)!;
            _ = escaner.Procesar("salida\n__NSX_0123"u8, NuevaSalida(), out _);

            // Act
            escaner.Desactivar();

            // Assert
            _ = ventana.AsSpan().IndexOfAnyExcept((byte)0).Should().Be(-1);
        }
    }
}
