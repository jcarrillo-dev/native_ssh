using System.Linq;
using System.Text.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using ModelContextProtocol.Protocol;
using NativeSsh.Comun;
using NativeSsh.Herramientas;
using NativeSsh.Herramientas.Core;
using NativeSsh.Test.Utilidades;

namespace NativeSsh.Test.Integracion.Contenedor.Sudo
{
    // ssh_stat con un dueño y un grupo cuyos nombres llevan '|' (passwd y group admiten cualquier byte salvo ':' y el salto de
    // línea), con el stat del sistema: GNU en Debian, CentOS y UBI; busybox en Alpine. La cuenta y el grupo se crean dentro del
    // contenedor, con líneas en /etc/passwd y /etc/group de un uid y un gid sin usar, y se quitan al acabar.
    public sealed partial class ContenedorSudoTests
    {
        private const string IdNombresConBarra = "47613";

        // El dueño lleva '|' en medio, un espacio y una letra de dos bytes; el grupo, '|' en medio y al final.
        private const string DuenoConBarra = "ns|due ño";
        private const string GrupoConBarra = "ns|grupo|";

        // Un archivo de root (0644, «hola\n») y un enlace colgante a un destino con un salto de línea, '|' y ':', los dos de esa
        // cuenta y ese grupo, en el directorio de root de la prueba. Falla si el uid o el gid ya están en uso.
        private static (string Archivo, string Enlace) PrepararNombresConBarra(Entorno entorno)
        {
            string archivo = $"{entorno.DirectorioRoot}/con_barra.txt";
            string enlace = $"{entorno.DirectorioRoot}/enlace_barra";
            _ = entorno.Root("""
                if grep -q "^[^:]*:[^:]*:$3:" /etc/passwd || grep -q "^[^:]*:[^:]*:$3:" /etc/group; then exit 3; fi
                printf '%s:x:%s:%s::/nonexistent:/bin/false\n' "$1" "$3" "$3" >> /etc/passwd
                printf '%s:x:%s:\n' "$2" "$3" >> /etc/group
                printf 'hola\n' > "$4"
                chmod 0644 "$4"
                ln -s "$(printf 'des\ntino|x:y')" "$5"
                chown "$3:$3" "$4"
                chown -h "$3:$3" "$5"
                """, DuenoConBarra, GrupoConBarra, IdNombresConBarra, archivo, enlace);
            return (archivo, enlace);
        }

        private static void QuitarNombresConBarra(Entorno entorno) =>
            _ = entorno.Servidor.RootConCodigo("""sed -i "/^[^:]*:[^:]*:$1:/d" /etc/passwd /etc/group""", IdNombresConBarra);

        // Los dos salen enteros, cada uno en su campo, en el archivo y en el enlace (cuyo destino, detrás, también sale entero).
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.Alpine)]
        [InlineData(ContenedorSudo.CentOs)]
        [InlineData(ContenedorSudo.Ubi)]
        public async Task ConsultarMetadatos_DuenoYGrupoConBarra_SalenEnterosEnSuCampo(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh herramientas = entorno.Herramientas();
            (string archivo, string enlace) = PrepararNombresConBarra(entorno);
            try
            {
                // Act
                ResultadoMetadatos delArchivo = await herramientas.ConsultarMetadatosAsync(entorno.Destino, archivo);
                ResultadoMetadatos delEnlace = await herramientas.ConsultarMetadatosAsync(entorno.Destino, enlace);

                // Assert
                using (new AssertionScope())
                {
                    _ = (delArchivo.Tipo, delArchivo.TamanoBytes, delArchivo.Permisos).Should().Be(("archivo regular", 5L, "644"));
                    _ = delArchivo.Propietario.Should().Be(DuenoConBarra);
                    _ = delArchivo.Grupo.Should().Be(GrupoConBarra);
                    _ = delArchivo.DestinoEnlace.Should().BeNull();
                    _ = delEnlace.Tipo.Should().Be("enlace simbólico");
                    _ = delEnlace.Propietario.Should().Be(DuenoConBarra);
                    _ = delEnlace.Grupo.Should().Be(GrupoConBarra);
                    _ = delEnlace.DestinoEnlace.Should().Be("des\ntino|x:y");
                }
            }
            finally
            {
                QuitarNombresConBarra(entorno);
            }
        }

        // Un dueño igual a un secreto de ssh_input se tapa entero en la respuesta que ve el modelo (por la frontera), y el grupo
        // sale entero. Partido por el '|', ninguno de los dos campos era el secreto y salían sus trozos.
        [TheoryContenedor]
        [InlineData(ContenedorSudo.Debian)]
        [InlineData(ContenedorSudo.Alpine)]
        public async Task ConsultarMetadatos_DuenoConBarraIgualAUnSecreto_SeTapaEntero(string distro)
        {
            // Arrange
            await using Entorno entorno = Preparar(distro);
            HerramientasSsh herramientas = entorno.Herramientas();
            (string archivo, _) = PrepararNombresConBarra(entorno);
            try
            {
                ResultadoComando lectura = await herramientas.EjecutarAsync(entorno.Destino, "read -r PW; echo leida", esperarSegundos: 0).ComoComando();
                await EsperasPrueba.EsperarComandoEnviadoAsync(entorno.Gestor, lectura.Id);
                ResultadoComando entrada = await herramientas.EnviarEntradaAsync(lectura.Id, DuenoConBarra, esperarSegundos: 10, secreto: true).ComoComando();
                _ = entrada.Estado.Should().Be(EstadoPeticionEnum.Completado, entrada.Salida);

                // Act
                CallToolResult respuesta = await FiltroPrueba.PorElFiltro(() => herramientas.ConsultarMetadatosHerramientaAsync(entorno.Destino, archivo));
                string texto = respuesta.Content.OfType<TextContentBlock>().First().Text;
                ResultadoMetadatos resultado = JsonSerializer.Deserialize<ResultadoMetadatos>(texto, ContextoJsonNativeSsh.OpcionesHerramientas)!;

                // Assert
                using (new AssertionScope())
                {
                    _ = resultado.Propietario.Should().Be(FiltroPrueba.Marca);
                    _ = resultado.Grupo.Should().Be(GrupoConBarra);
                    _ = texto.Should().NotContain("due");
                }
            }
            finally
            {
                QuitarNombresConBarra(entorno);
            }
        }
    }
}
