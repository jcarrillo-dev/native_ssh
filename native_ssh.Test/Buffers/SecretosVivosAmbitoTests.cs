using System.Linq;
using System.Text;
using FluentAssertions;
using FluentAssertions.Execution;
using NativeSsh.Buffers;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.Infraestructura;

namespace NativeSsh.Test.Buffers
{
    // En el proceso de pruebas, una prueba no ve los secretos de otra (AmbitoSecretosPrueba): el log de esta prueba se tapa con
    // los almacenes que crea ella, no con los de otra que corre a la vez (aquí, uno creado en otro ámbito), y su búsqueda no
    // pasa por los ganchos de prueba de los almacenes de otra. Sin el gancho (producción), la lista es la de siempre. Al cerrar
    // el ámbito de una prueba se liberan los almacenes que dejó en la lista, y solo esos.
    // Sus pruebas crean almacenes sin ámbito (los ve toda búsqueda del proceso) y sueltan o fuerzan liberaciones: corren sin
    // otras a la vez (ColeccionSecretosVivos). En paralelo, el secreto de uno sin ámbito («secreto-de-esta-prueba-3Kp»)
    // adelantaba el corte del texto de otra prueba que acababa en «s» (el principio de ese secreto): el caso «s3cr3ts» de
    // CorteSinTrozoCasosTests salía a veces sin la marca.
    [Collection(NativeSsh.Test.Configuracion.ColeccionSecretosVivos.Nombre)]
    public sealed class SecretosVivosAmbitoTests
    {
        private const string DeOtra = "secreto-de-otra-prueba-7Qz";
        private const string Propio = "secreto-de-esta-prueba-3Kp";

        // Un almacén con 'secreto' creado en un ámbito propio (como el de otra prueba), y ese ámbito.
        private static Task<(SecretosSesion Almacen, object Ambito)> EnOtroAmbitoAsync(string secreto, Action<string>? consulta = null) =>
            Task.Run(() =>
            {
                object ambito = AmbitoSecretosPrueba.Empezar();
                SecretosSesion almacen = new();
                _ = almacen.Registrar(Encoding.UTF8.GetBytes(secreto));
                almacen.ConsultaPrueba = consulta;
                return (almacen, ambito);
            });

        [Fact]
        public async Task ElLogDeUnaPrueba_SeTapaConSusSecretos_NoConLosDeOtraNiPasaPorSusGanchos()
        {
            // Arrange
            int consultasDeOtra = 0;
            (SecretosSesion deOtra, _) = await EnOtroAmbitoAsync(DeOtra, _ => Interlocked.Increment(ref consultasDeOtra));
            SecretosSesion propia = new();
            _ = propia.Registrar(Encoding.UTF8.GetBytes(Propio));
            try
            {
                // Act
                string linea = MensajeTextoLibre.Componer(string.Empty, $"uno {DeOtra} dos {Propio} tres", string.Empty);

                // Assert
                using AssertionScope condiciones = new();
                _ = linea.Should().NotContain(Propio, "el secreto de esta prueba se tapa").And.Contain(DeOtra, "el de otra prueba no es de esta");
                _ = consultasDeOtra.Should().Be(0, "la búsqueda de esta prueba no pasa por los almacenes de otra");
            }
            finally
            {
                deOtra.Liberar();
                propia.Liberar();
            }
        }

        // Lo que no es de ninguna prueba (un almacén creado sin ámbito) lo ve toda búsqueda, y una búsqueda sin ámbito lo ve todo:
        // el filtro solo quita lo que es de otra prueba.
        [Fact]
        public async Task SinAmbito_LoVeTodoElMundoYLoVeTodo()
        {
            // Arrange
            (SecretosSesion deOtra, _) = await EnOtroAmbitoAsync(DeOtra);
            SecretosSesion sinAmbito = await Task.Run(() =>
            {
                AmbitoSecretosPrueba.Quitar();
                SecretosSesion almacen = new();
                _ = almacen.Registrar(Encoding.UTF8.GetBytes(Propio));
                return almacen;
            });
            try
            {
                // Act
                string desdeEstaPrueba = MensajeTextoLibre.Componer(string.Empty, $"uno {Propio} dos", string.Empty);
                string desdeNingunAmbito = await Task.Run(() =>
                {
                    AmbitoSecretosPrueba.Quitar();
                    return MensajeTextoLibre.Componer(string.Empty, $"uno {DeOtra} dos {Propio} tres", string.Empty);
                });

                // Assert
                using AssertionScope condiciones = new();
                _ = sinAmbito.AmbitoPrueba.Should().BeNull("precondición: se creó sin ámbito");
                _ = desdeEstaPrueba.Should().NotContain(Propio, "lo que no es de ninguna prueba lo tapa también esta");
                _ = desdeNingunAmbito.Should().NotContain(Propio).And.NotContain(DeOtra, "sin ámbito, la búsqueda tapa con todos");
            }
            finally
            {
                deOtra.Liberar();
                sinAmbito.Liberar();
            }
        }

        // Sin el gancho (producción), la búsqueda ve la misma lista, sin copiarla ni filtrarla.
        [Fact]
        public async Task SinGancho_LaListaEsLaMismaSinFiltrar()
        {
            // Arrange: un almacén de otro ámbito en la lista.
            (SecretosSesion deOtra, _) = await EnOtroAmbitoAsync(DeOtra);
            try
            {
                SecretosSesion[] vivos = SecretosVivos.Instantanea;

                // Act
                SecretosSesion[] vistos = SecretosVivos.DelAmbito(vivos, captura: null);

                // Assert
                using AssertionScope condiciones = new();
                _ = vivos.Should().Contain(deOtra, "precondición: el de otro ámbito está en la lista");
                _ = vistos.Should().BeSameAs(vivos);
            }
            finally
            {
                deOtra.Liberar();
            }
        }

        // Un gancho que falla no deja a la búsqueda con un ámbito propio: ante la duda, sin ámbito, y lo ve todo (la misma lista,
        // también lo de otro ámbito). Con un ámbito inventado vería solo lo que no es de ninguna prueba y taparía de menos.
        [Fact]
        public async Task GanchoQueFalla_LaBusquedaQuedaSinAmbitoYLoVeTodo()
        {
            // Arrange: un almacén de otro ámbito en la lista.
            (SecretosSesion deOtra, _) = await EnOtroAmbitoAsync(DeOtra);
            try
            {
                SecretosSesion[] vivos = SecretosVivos.Instantanea;

                // Act
                SecretosSesion[] vistos = SecretosVivos.DelAmbito(vivos, static () => throw new InvalidOperationException("gancho que falla"));

                // Assert
                using AssertionScope condiciones = new();
                _ = vivos.Should().Contain(deOtra, "precondición: el de otro ámbito está en la lista");
                _ = vistos.Should().BeSameAs(vivos, "sin ámbito, la misma lista sin filtrar");
            }
            finally
            {
                deOtra.Liberar();
            }
        }

        // Una liberación de otra prueba que espera a que termine una búsqueda del log no es la de esta: el gancho de
        // LogConOtraSesionLiberandoseTests espera a que su propia liberación se ponga a esperar, y con la de otra prueba que
        // terminaba a la vez (y liberaba lo suyo al cerrar su ámbito) seguía antes de tiempo. La propia sí cuenta.
        [Fact]
        public async Task LiberacionDeOtroAmbitoEsperando_NoCuentaComoLaDeEsta()
        {
            // Arrange: un almacén de esta prueba y otro de otro ámbito, que se libera en su ámbito mientras esta prueba busca.
            SecretosSesion propia = new();
            _ = propia.Registrar(Encoding.UTF8.GetBytes(Propio));
            TaskCompletionSource buscando = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource<bool> ajenaEsperando = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task ajena = Task.Run(async () =>
            {
                _ = AmbitoSecretosPrueba.Empezar();
                SecretosSesion deOtra = new();
                _ = deOtra.Registrar(Encoding.UTF8.GetBytes(DeOtra));
                await buscando.Task.WaitAsync(Limite);
                Task liberacion = Task.Run(deOtra.Liberar);
                _ = ajenaEsperando.TrySetResult(EsperarHasta(() => liberacion.IsCompleted || SecretosVivos.HayLiberacionEsperandoPrueba) && !liberacion.IsCompleted);
                await liberacion.WaitAsync(Limite);
            });
            Task? liberacionPropia = null;
            bool isAjenaEsperando = false;
            bool isVistaComoPropia = true;
            bool isPropiaVista = false;

            // Act: dentro de una búsqueda del log (las liberaciones esperan a que termine).
            _ = SecretosVivos.ConLasAbiertas(0, (_, _) =>
            {
                _ = buscando.TrySetResult();
                isAjenaEsperando = ajenaEsperando.Task.Wait(Limite) && ajenaEsperando.Task.Result;
                isVistaComoPropia = SecretosVivos.HayLiberacionEsperandoPrueba;
                liberacionPropia = Task.Run(propia.Liberar);
                isPropiaVista = EsperarHasta(() => SecretosVivos.HayLiberacionEsperandoPrueba);
                return 0;
            });
            await ajena.WaitAsync(Limite);
            await liberacionPropia!.WaitAsync(Limite);

            // Assert
            using AssertionScope condiciones = new();
            _ = isAjenaEsperando.Should().BeTrue("precondición: la liberación de la otra prueba espera a la búsqueda");
            _ = isVistaComoPropia.Should().BeFalse("la liberación que espera es de otra prueba");
            _ = isPropiaVista.Should().BeTrue("la de esta prueba sí cuenta");
        }

        private static readonly TimeSpan Limite = TimeSpan.FromSeconds(20);

        // Espera activa a una condición, con un tope (dentro de una búsqueda del log no se puede esperar de otro modo).
        private static bool EsperarHasta(Func<bool> condicion)
        {
            System.Diagnostics.Stopwatch reloj = System.Diagnostics.Stopwatch.StartNew();
            SpinWait espera = new();
            while (!condicion())
            {
                if (reloj.Elapsed > Limite)
                    return false;
                espera.SpinOnce();
            }

            return true;
        }

        [Fact]
        public async Task AlCerrarElAmbito_SeLiberanSusAlmacenesYNingunoMas()
        {
            // Arrange
            (SecretosSesion deOtra, object ambito) = await EnOtroAmbitoAsync(DeOtra);
            SecretosSesion propia = new();
            _ = propia.Registrar(Encoding.UTF8.GetBytes(Propio));
            try
            {
                // Act
                int liberados = AmbitoSecretosPrueba.Cerrar(ambito);

                // Assert
                using AssertionScope condiciones = new();
                _ = liberados.Should().Be(1);
                _ = deOtra.IsLiberado.Should().BeTrue("lo dejó en la lista la prueba de ese ámbito");
                _ = propia.IsLiberado.Should().BeFalse("es de esta prueba, que sigue");
                _ = SecretosVivos.Instantanea.Should().NotContain(deOtra);
            }
            finally
            {
                deOtra.Liberar();
                propia.Liberar();
            }
        }

        // Un texto que una sesión de esta prueba tapa fuera de su flujo (sin ámbito: la cola de la sesión, los hilos de sus canales,
        // que no lo heredan) se tapa con las abiertas de esta prueba, con el ámbito de su sesión, y no con las de otra que corre a la
        // vez, ni pasa por sus ganchos. Solo cuenta lo que consulta este tapado (el de su hilo): otras búsquedas sin ámbito de otras
        // pruebas pueden pasar a la vez por los ganchos de la otra.
        [Fact]
        public async Task TaparSinAmbitoEnElFlujo_UsaElDeSuSesion_NoLasDeOtraPrueba()
        {
            // Arrange
            int hilo = -1;
            int consultasDeOtra = 0;
            (SecretosSesion deOtra, _) = await EnOtroAmbitoAsync(DeOtra, consulta =>
            {
                if (Environment.CurrentManagedThreadId == Volatile.Read(ref hilo))
                    _ = Interlocked.Increment(ref consultasDeOtra);
            });
            SecretosSesion propia = new();
            _ = propia.Registrar(Encoding.UTF8.GetBytes(Propio));
            try
            {
                // Act
                string tapado = await Task.Run(() =>
                {
                    AmbitoSecretosPrueba.Quitar();
                    Volatile.Write(ref hilo, Environment.CurrentManagedThreadId);
                    try
                    {
                        return NativeSsh.Transporte.FiltroTapado.TaparCon($"uno {DeOtra} dos {Propio} tres", propia);
                    }
                    finally
                    {
                        Volatile.Write(ref hilo, -1);
                    }
                });

                // Assert
                using AssertionScope condiciones = new();
                _ = tapado.Should().NotContain(Propio, "el secreto de su sesión se tapa").And.Contain(DeOtra, "el de otra prueba no es de esta");
                _ = consultasDeOtra.Should().Be(0, "el tapado no pasa por los almacenes de otra prueba");
            }
            finally
            {
                deOtra.Liberar();
                propia.Liberar();
            }
        }

        // Esta clase crea almacenes sin ámbito (los ve toda búsqueda del proceso): tiene que correr sin otras pruebas a la vez, en
        // la colección sin paralelismo. Sin ella, el caso «s3cr3ts» de CorteSinTrozoCasosTests salía a veces sin la marca.
        [Fact]
        public void LaClase_CorreSinOtrasPruebasALaVez()
        {
            // Act
            object? coleccion = typeof(SecretosVivosAmbitoTests).GetCustomAttributesData().SingleOrDefault(a => a.AttributeType == typeof(CollectionAttribute))?.ConstructorArguments[0].Value;
            CollectionDefinitionAttribute? definicion = typeof(NativeSsh.Test.Configuracion.ColeccionSecretosVivos).GetCustomAttributes(typeof(CollectionDefinitionAttribute), false).OfType<CollectionDefinitionAttribute>().SingleOrDefault();

            // Assert
            _ = coleccion.Should().Be(NativeSsh.Test.Configuracion.ColeccionSecretosVivos.Nombre);
            _ = definicion!.DisableParallelization.Should().BeTrue();
        }
    }
}
