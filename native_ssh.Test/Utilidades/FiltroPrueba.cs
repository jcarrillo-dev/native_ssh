using ModelContextProtocol.Protocol;
using NativeSsh.Transporte;

namespace NativeSsh.Test.Utilidades
{
    // Una llamada a una herramienta por la frontera de las respuestas (FiltroTapado.Filtro), como la hace el SDK: con su
    // contexto de tapado y, a la salida, los secretos tapados y el aviso de la marca. El aviso va escrito aquí tal cual (no
    // se toma de native_ssh): las pruebas fijan el texto que ve el modelo.
    public static class FiltroPrueba
    {
        public const string Marca = "[native_ssh: secreto oculto]";

        public const string AvisoMarca = "Esta respuesta lleva la marca [native_ssh: secreto oculto], que native_ssh pone en lugar de los secretos enviados con ssh_input (secreto=true). NUNCA escribas esa marca en un archivo (ssh_write_file y ssh_replace_file_content la rechazan): el archivo se quedaría sin el secreto real.";

        public static async Task<CallToolResult> PorElFiltro(Func<Task<CallToolResult>> llamada) =>
            await PorElFiltro(llamada, CancellationToken.None).ConfigureAwait(false);

        // Con 'token' como el de la petición del cliente (el que el SDK cancela cuando el cliente cancela la llamada).
        public static async Task<CallToolResult> PorElFiltro(Func<Task<CallToolResult>> llamada, CancellationToken token) =>
            await FiltroTapado.Filtro(async (_, _) => await llamada().ConfigureAwait(false))(null!, token).ConfigureAwait(false);

        // Un recorte que deja el principio de un texto con relleno de 'X' delante de la marca: lo que sigue a las 'X' empieza
        // por la marca entera o no empieza por un trozo suyo (un trozo del principio de la marca empieza por '[').
        public static bool IsSinTrozoTrasX(string texto)
        {
            string tras = texto[(texto.LastIndexOf('X') + 1)..];
            return tras.StartsWith(Marca, StringComparison.Ordinal) || !tras.StartsWith('[');
        }

        // Un recorte que deja el final de un texto con relleno de 'Z' detrás de la marca: lo que precede a las 'Z' acaba en la
        // marca entera o no acaba en un trozo suyo (un trozo del final de la marca acaba en ']').
        public static bool IsSinTrozoAntesDeZ(string texto)
        {
            int z = texto.IndexOf('Z', StringComparison.Ordinal);
            string antes = z < 0 ? texto : texto[..z];
            return antes.EndsWith(Marca, StringComparison.Ordinal) || !antes.EndsWith(']');
        }

        // Las veces que 'buscado' está en 'texto', sin solaparse.
        public static int Veces(string texto, string buscado)
        {
            int veces = 0;
            for (int desde = texto.IndexOf(buscado, StringComparison.Ordinal); desde >= 0; desde = texto.IndexOf(buscado, desde + buscado.Length, StringComparison.Ordinal))
                veces++;
            return veces;
        }
    }
}
