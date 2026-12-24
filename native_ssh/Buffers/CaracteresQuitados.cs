using System.Buffers;
using System.Globalization;
using System.Text;

namespace NativeSsh.Buffers
{
    // Lo que quitan de un texto del servidor las dos limpiezas que lo citan sin escaparlo, y lo que cambia el escape del que se
    // cita escapado, en un solo sitio: la limpieza o el escape, la búsqueda de un secreto a través de eso (FiltroTapado) y la
    // forma de cada secreto sin eso (SecretosSesion) usan el mismo predicado, así que no pueden separarse.
    // - RespuestaSinBash.Limpiar (lo último que escribió el login y la respuesta de un servidor sin bash): los controles
    //   (IsControl) y los separadores de línea y de párrafo de Unicode (IsSeparador). Juntos, IsQuitadoAlLimpiar. Son también los
    //   que cambia el escape (EscapeControles y el de un nombre de un listado, HerramientasSsh.EscaparNombre).
    // - HerramientasSsh.Sanear (los valores del servidor de ssh_info y otros avisos): IsQuitadoAlSanear.
    // Las dos quitan los controles, y de un ESC, la secuencia de escape entera que empieza en él (FiltroTapado.TaparYQuitar).
    // Un secreto que el servidor escribe partido por algo de eso se recompone al quitarlo; si él mismo lleva algo de eso (un
    // separador, una «), lo que se recompone es él sin eso, su forma quitada, que el tapado de después de quitar también reconoce.
    internal static class CaracteresQuitados
    {
        internal static bool IsControl(Rune runa) => Rune.IsControl(runa);

        internal static bool IsSeparador(Rune runa) => runa.Value is 0x2028 or 0x2029;

        internal static bool IsQuitadoAlLimpiar(Rune runa) => IsControl(runa) || IsSeparador(runa);

        // Los mismos (todos son del plano básico), para mirar un texto entero de una vez: si no lleva ninguno, no hay nada que
        // escapar ni secreto partido por uno. Hechos del predicado y no escritos aparte: la búsqueda solo miraba los controles, el
        // escape cambiaba también los separadores, y un secreto partido por uno salía en sus dos mitades.
        internal static readonly SearchValues<char> QuitadosAlLimpiar = SearchValues.Create(DelPlanoBasico(IsQuitadoAlLimpiar));

        private static string DelPlanoBasico(Func<Rune, bool> isQuitado)
        {
            StringBuilder caracteres = new();
            for (int codigo = 0; codigo <= char.MaxValue; codigo++)
                if (Rune.IsValid(codigo) && isQuitado(new Rune(codigo)))
                    _ = caracteres.Append((char)codigo);
            return caracteres.ToString();
        }

        // Lo que Sanear no pasa a la respuesta: control (saltos de línea incluidos), formato invisible (Unicode Cf: marcas de
        // dirección U+200E/F, U+202A-E, U+2066-9 y U+061C, U+200B-D, U+2060, U+FEFF, U+00AD y las etiquetas U+E0000-E007F, texto
        // que el LLM lee y el usuario no ve), los separadores de línea y de párrafo (U+2028, U+2029), « » (la cita de la respuesta)
        // y los invisibles que no son Cf: los selectores de variación (U+FE00-FE0F, U+E0100-E01EF, Mn: esconden un byte cada uno
        // tras un carácter visible), U+034F, U+180B-180F, los rellenos hangul (U+115F, U+1160, U+3164, U+FFA0) y el braille en
        // blanco (U+2800), las vocales jemer invisibles (U+17B4, U+17B5) y los puntos de código sin asignar (Cn: entre ellos los
        // ignorables por defecto reservados, que una versión posterior de Unicode puede asignar). El uso privado y otras comillas
        // se quedan: se ven y quedan dentro de «».
        internal static bool IsQuitadoAlSanear(Rune runa) =>
            runa.Value is '«' or '»' or 0x034F or (>= 0x180B and <= 0x180F) or (>= 0xFE00 and <= 0xFE0F) or (>= 0xE0100 and <= 0xE01EF) or 0x115F or 0x1160 or 0x3164 or 0xFFA0 or 0x2800 or 0x17B4 or 0x17B5
            || Rune.GetUnicodeCategory(runa) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.OtherNotAssigned;
    }
}
