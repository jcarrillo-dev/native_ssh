using FluentAssertions;
using NativeSsh.Configuracion;
using NativeSsh.Herramientas;
using NativeSsh.Protocolo.Comando;
using NativeSsh.Sesion;
using NativeSsh.Test.Integracion.GuardarSalida;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // La tabla de efectos de guardarSalida (TablaCodigoInicial) con los bash más antiguos que se miden: CentOS 7 (4.2.46),
    // Rocky Linux 8 (4.4.20) y Ubuntu 20.04 (5.0.17). Los grabadores de env y bash, en el directorio de la prueba dentro del
    // contenedor (la señal de «muere» la manda el grabador a sí mismo, dentro del contenedor).
    public sealed partial class ContenedorSudoTests
    {
        public static TheoryData<string, string, bool, string> TablaCodigoInicialPorDistro()
        {
            TheoryData<string, string, bool, string> filas = [];
            foreach (string distro in new[] { CentOs7, Rocky8, Ubuntu2004 })
                foreach (string preparacion in TablaCodigoInicial.Preparaciones)
                    foreach (bool isSetE in new[] { false, true })
                        foreach (string comando in TablaCodigoInicial.Comandos)
                            filas.Add(distro, preparacion, isSetE, comando);
            return filas;
        }

        [TheoryContenedor]
        [MemberData(nameof(TablaCodigoInicialPorDistro))]
        public async Task BashViejo_GuardarSalida_TablaCodigoInicial_ComoSinGuardarSalida(string distro, string preparacion, bool isSetE, string comando)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            (GestorSesiones gestor, HerramientasSsh h, string grabadores) = ConGrabadores(entorno);
            await using GestorSesiones propio = gestor;

            // Act
            List<string> fallos = await TablaCodigoInicial.CeldaAsync(h, entorno.Destino, entorno.Servidor.ComoUsuario, grabadores, distro, preparacion, isSetE, comando, salida.WriteLine);

            // Assert
            _ = fallos.Should().BeEmpty();
        }

        [TheoryContenedor]
        [InlineData(CentOs7)]
        [InlineData(Rocky8)]
        [InlineData(Ubuntu2004)]
        public async Task BashViejo_GuardarSalida_ConSetXYLineno_ElArchivoEsElDelComando(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            (GestorSesiones gestor, HerramientasSsh h, _) = ConGrabadores(entorno);
            await using GestorSesiones propio = gestor;

            // Act
            List<string> fallos = await TablaCodigoInicial.TrazaYLineaAsync(h, entorno.Destino, entorno.Servidor.ComoUsuario, salida.WriteLine);

            // Assert
            _ = fallos.Should().BeEmpty();
        }

        // Un gestor propio con sus grabadores (una instancia de ProgramasPrueba de esta prueba: las de la colección se
        // comparten entre pruebas).
        private static (GestorSesiones Gestor, HerramientasSsh Herramientas, string Grabadores) ConGrabadores(Entorno entorno)
        {
            string grabadores = $"{entorno.DirectorioUsuario}/g";
            string[] reales = entorno.Servidor.ComoUsuario("command -v env; command -v bash").Split('\n', StringSplitOptions.RemoveEmptyEntries);
            _ = entorno.Servidor.ComoUsuario("mkdir -p \"$1\" && printf '%s' \"$2\" > \"$1/env\" && printf '%s' \"$3\" > \"$1/bash\" && chmod 755 \"$1/env\" \"$1/bash\" && printf 'lista\\n' > \"$1/modo\"", grabadores, TablaCodigoInicial.GrabadorEnv(reales[0]), TablaCodigoInicial.GrabadorBash(reales[1]));
            ProgramasPrueba programas = new([], isServidorAjeno: true) { GrabadorEnv = $"{grabadores}/env", GrabadorBash = $"{grabadores}/bash" };
            OpcionesNativeSsh opciones = entorno.Servidor.Opciones() with { ProgramasPrueba = programas };
            GestorSesiones gestor = entorno.Servidor.Gestor(opciones);
            return (gestor, new HerramientasSsh(gestor, opciones), grabadores);
        }
    }
}
