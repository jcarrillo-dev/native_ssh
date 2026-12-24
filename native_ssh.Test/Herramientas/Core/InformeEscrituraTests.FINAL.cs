using FluentAssertions;
using NativeSsh.Comun;
using NativeSsh.Herramientas.Core;

namespace NativeSsh.Test.Herramientas.Core
{
    // El anuncio final del script sin los anteriores. Con un ssh_cancel o un plazo que vence, el Ctrl+C hace que el terminal tire lo
    // que el servidor aún no había recogido, y el script escribe su final después: puede faltar cualquier anuncio anterior, o quedar
    // uno cortado con el final pegado detrás. Antes, el final sin ninguna fase daba el archivo por no modificado, también cuando lo
    // que faltaba era el anuncio de que ya estaba colocado.
    public sealed partial class InformeEscrituraTests
    {
        private const string OrdenCapacidad = "setcap 'cap_net_bind_service=ep'";

        private static string Interrupcion(string salida) =>
            InformeEscritura.Leer(salida, Id).MensajeInterrupcion("/srv/app/f.txt", EstadoPeticionEnum.Cancelado, Id, null, isEjecutada: true);

        private static string Interrumpida(string archivo) => $"La escritura en '/srv/app/f.txt' no terminó (estado: Cancelado; petición {Id}). {archivo}";

        public static TheoryData<string, string> SoloElFinal => new()
        {
            { Final("limpio"), "No se llegó a modificar '/srv/app/f.txt'." },
            { Final("limpio", "colocando"), "Se interrumpió durante el renombrado atómico del contenido nuevo: '/srv/app/f.txt' tiene su contenido anterior (o no existe, si era nuevo) o el nuevo completo, nunca una mezcla. Compruébalo con ssh_stat o ssh_read_file antes de repetirla." },
            { Final("limpio", "colocado"), "'/srv/app/f.txt' ya tiene el contenido nuevo completo (renombrado atómico)." },
            { Final("limpio", "creando"), "'/srv/app/f.txt', que no existía, puede haber quedado creado con solo una parte del contenido nuevo. Compruébalo con ssh_stat o ssh_read_file antes de repetirla." },
            { Final("limpio", "creado"), "'/srv/app/f.txt' ya se creó con el contenido nuevo completo." },
            { Final("limpio", "escrito"), "'/srv/app/f.txt' ya tiene el contenido nuevo completo (escrito en el sitio)." },
            { Final("limpio", "escrito", "setuid,setgid"), "'/srv/app/f.txt' ya tiene el contenido nuevo completo (escrito en el sitio). ATENCIÓN: el núcleo quitó al escribir el bit setuid y no se pudo devolver (chmod u+s, como propietario o con sudo=true). el núcleo quitó al escribir el bit setgid y no se pudo devolver (chmod g+s: sin sudo=true, el propietario solo puede ponerlo si pertenece al grupo del archivo)." },
            { Final("limpio", "escrito", "capacidades", capacidad: OrdenCapacidad), $"'/srv/app/f.txt' ya tiene el contenido nuevo completo (escrito en el sitio). ATENCIÓN: el núcleo borró al escribir las capacidades del archivo (security.capability) y no se pudieron devolver: hace falta sudo=true y setfattr o setcap. Para devolverlas, con privilegios: «{OrdenCapacidad} <archivo>»." },
            { Final("limpio", "restaurado"), "Se restauró el contenido original de '/srv/app/f.txt'." },
            { Final("limpio", "restaurado", "setuid"), "Se restauró el contenido original de '/srv/app/f.txt'. ATENCIÓN: el núcleo quitó al escribir el bit setuid y no se pudo devolver (chmod u+s, como propietario o con sudo=true)." },
            { Final("conservados", "fallido", temporal: Temporal, copia: Copia), $"'/srv/app/f.txt' quedó a medio escribir y no se pudo restaurar: la copia de seguridad del original está en '{Copia}' y el contenido nuevo en '{Temporal}' (no se han borrado; para recuperar el original, copia la primera sobre el archivo)." },
            { Final("restos", "colocado", temporal: Temporal), $"'/srv/app/f.txt' ya tiene el contenido nuevo completo (renombrado atómico). No se pudieron borrar del servidor el temporal '{Temporal}'." },
            { Final("restos", "escrito", temporal: Temporal, copia: Copia), $"'/srv/app/f.txt' ya tiene el contenido nuevo completo (escrito en el sitio). No se pudieron borrar del servidor el temporal '{Temporal}' y la copia de seguridad '{Copia}'." },
        };

        [Theory]
        [MemberData(nameof(SoloElFinal))]
        public void Final_SinLosAnunciosAnteriores_DiceQuePasoConElArchivo(string final, string esperado)
        {
            // Act
            string mensaje = Interrupcion(Anuncios(final));

            // Assert
            _ = mensaje.Should().Be(Interrumpida(esperado));
        }

        // De los anteriores pudieron llegar unos y otros no: la última fase y lo que no se pudo devolver son los del final, no los del
        // último que llegó.
        [Theory]
        [MemberData(nameof(SoloElFinal))]
        public void Final_ConOtraFaseAnunciadaAntes_MandaElFinal(string final, string esperado)
        {
            // Act
            string mensaje = Interrupcion(Anuncios("fase restaurado setgid", final));

            // Assert
            _ = mensaje.Should().Be(Interrumpida(esperado));
        }

        // Un final cortado (el terminal tiró el resto) no dice nada, acabe ahí la salida o venga pegado lo que escribió otro proceso:
        // ni que no se modificó, ni una fase, ni una ruta a medias.
        [Theory]
        [MemberData(nameof(SoloElFinal))]
        public void Final_CortadoEnCualquierByte_NoConfirmaNada(string final, string esperado)
        {
            _ = Interrupcion(Marca + final).Should().Be(Interrumpida(esperado), "precondición: entero, aunque falte su salto de línea, cuenta");
            for (int n = 0; n < final.Length; n++)
                foreach (string detras in new[] { string.Empty, "\n", "app[50]: INFO petición atendida\n" })
                    _ = Interrupcion(Marca + final[..n] + detras).Should().Be(Interrumpida($"No consta ninguna modificación de '/srv/app/f.txt'.{NoConfirmado}"), $"solo llegó «{final[..n]}» y detrás «{detras.TrimEnd()}»");
        }

        // Con el terminal lleno, el script puede quedar parado a mitad de escribir su final y seguir después del vaciado: le falta un
        // trozo de en medio, y lo que queda puede parecer otro final ('colocando' sin su 'n', una ruta más corta). El largo no cuadra.
        [Fact]
        public void Final_ConUnHuecoEnCualquierSitio_NoConfirmaNada()
        {
            foreach (string final in new[] { Final("limpio", "colocando"), Final("conservados", "fallido", temporal: "/srv/t", copia: "/srv/c") })
                for (int desde = 0; desde < final.Length; desde++)
                    for (int hasta = desde + 1; hasta < final.Length; hasta++)
                        _ = Interrupcion(Marca + final[..desde] + final[hasta..] + "\n").Should().Be(Interrumpida($"No consta ninguna modificación de '/srv/app/f.txt'.{NoConfirmado}"), $"a «{final}» le falta «{final[desde..hasta]}»");
        }

        // El terminal tiró desde la mitad de un anuncio, con su salto de línea: el final queda pegado a lo que llegó de él. Cuenta el
        // final; el cortado, no (ni como anuncio ni como texto del script).
        [Theory]
        [MemberData(nameof(SoloElFinal))]
        public void Final_PegadoAUnAnuncioCortado_CuentaYElCortadoNo(string final, string esperado)
        {
            foreach (string cortado in new[] { "candado tomado", $"tmp {Base64("/srv/otro/.tmp")}", $"copia {Base64("/srv/otro/.orig")}", "fase restaurado setgid" })
                for (int n = 0; n <= cortado.Length; n++)
                    _ = Interrupcion(Marca + cortado[..n] + Anuncios(final)).Should().Be(Interrumpida(esperado), $"delante solo llegó «{cortado[..n]}»");
        }

        // Una escritura que termina bien sin que lleguen sus fases (otro proceso vació el terminal): el final basta para decir cómo
        // se colocó y, si falló, qué no se pudo devolver.
        [Fact]
        public void Final_SinLosAnunciosAnteriores_TambienCuentaSiLaEscrituraTermino()
        {
            // Act
            InformeEscritura colocada = InformeEscritura.Leer(Anuncios(Final("limpio", "colocado")), Id);
            InformeEscritura restaurada = InformeEscritura.Leer("Error: falló.\n" + Anuncios(Final("limpio", "restaurado", "setuid")), Id);

            // Assert
            _ = colocada.IsAtomica.Should().BeTrue();
            _ = colocada.AvisoExito().Should().BeEmpty();
            _ = restaurada.MensajeError("por defecto", "/srv/app/f.txt", 1, Id).Should().Be("Error: falló. ATENCIÓN: el núcleo quitó al escribir el bit setuid y no se pudo devolver (chmod u+s, como propietario o con sudo=true).");
        }
    }
}
