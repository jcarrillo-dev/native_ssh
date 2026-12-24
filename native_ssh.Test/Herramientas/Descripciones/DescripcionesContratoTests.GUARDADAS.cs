using FluentAssertions;

namespace NativeSsh.Test.Herramientas.Descripciones
{
    public sealed partial class DescripcionesContratoTests
    {
        // ssh_search dice que anota el comando de cada salida guardada y que de las que no recuerda (también las de otro
        // destino) no se sabe; el parámetro guardarSalida de ssh_exec, que buscar en el directorio da esos comandos.
        [Fact]
        public void Busqueda_DiceQueAnotaElComandoDeLasSalidasGuardadasYQueNoLoInventa()
        {
            // Act
            string busqueda = Descripcion("ssh_search");
            string guardarSalida = Parametro("ssh_exec", "guardarSalida");

            // Assert
            _ = busqueda.Should().Contain("'<id>.out: \"comando\"'").And.Contain("native_ssh no recuerda").And.Contain("NO se sabe el comando").And.Contain("de un ssh_exec en otro destino");
            _ = guardarSalida.Should().Contain("la respuesta da el comando de cada <id>.out que native_ssh recuerde");
        }

        // Al cerrarse native_ssh, el borrado de las salidas guardadas entra en el tope del cierre, uno para todas las sesiones:
        // con un servidor que no responde a tiempo se quedan, y las barre otro shell del mismo usuario al crear su directorio
        // (su primer guardarSalida), si no se tocaron en 24 h (SalidaGuardada). La descripción de guardarSalida y el aviso de
        // las respuestas con guardarSalida (ReglaBorradoGuardado) no prometen más que eso.
        [Fact]
        public void GuardarSalida_AlCerrarseNativeSsh_SoloSeBorraSiElServidorRespondeATiempo()
        {
            // Act
            string guardarSalida = Parametro("ssh_exec", "guardarSalida");
            string regla = Constante("ReglaBorradoGuardado");

            // Assert
            foreach (string texto in (string[])[guardarSalida, regla])
                _ = texto.Should().Contain("o al cerrarse la sesión (al cerrarse native_ssh, solo si el servidor responde a tiempo: si no, l")
                    .And.Contain(" barre otro shell que use guardarSalida pasadas 24 h");
        }

        // El recorte de los comandos se dice explícito (a 120 caracteres, MaxCaracteresComando, y con los saltos de línea
        // pasados a espacios), no remitiendo a ssh_status.
        [Fact]
        public void Busqueda_DiceElRecorteDeLosComandosExplicito()
        {
            // Act
            string busqueda = Descripcion("ssh_search");

            // Assert
            _ = busqueda.Should().Contain("recortados a 120 caracteres y con los saltos de línea pasados a espacios").And.NotContain("recortados como en ssh_status");
        }
    }
}
