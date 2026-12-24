using System.Buffers;
using NativeSsh.Buffers;
using NativeSsh.Protocolo.Salida;

namespace NativeSsh.Herramientas.Core
{
    public readonly record struct PaginaSalida(string Texto, long Desde, long Siguiente, long Fin, bool HasDatosDescartados)
    {
        public bool HasMas => Siguiente < Fin;

        // Ver LecturaSalida.IsLiberada.
        public bool IsLiberada { get; init; }
    }

    // Cómo llegó la salida entera de una petición de una herramienta (HerramientasSsh.ReconstruirSalida).
    internal enum SalidaLeidaEnum
    {
        Entera,

        // Pasó del máximo por petición: falta su principio.
        SinPrincipio,

        // native_ssh la descartó antes de que se leyera (HerramientasSsh.PorQueSinSalida): no se sabe qué decía.
        Descartada
    }

    // Convierte un tramo del BufferSalida en texto: sin caracteres UTF-8 partidos y sin secuencias ANSI. isComoTerminal: un
    // '\r' suelto se trata como en un terminal (ConversorTexto.LimpiarAnsi), para lo que ve el cliente de ssh_exec, ssh_output,
    // ssh_input y ssh_cancel; no para la salida de las herramientas por el shell, que se interpreta. Una línea partida entre
    // dos páginas no se colapsa entera: cada página trata lo suyo.
    // Cada tramo tapado (un secreto de ssh_input, BufferSalida) sale como la marca de TapadoSecretos en lugar de sus '*', y
    // la página sigue sin pasar de maxBytes con las marcas: si una no cabe, la página acaba antes de su tramo (que abre la
    // siguiente), salvo que sea lo primero de la página, que va siempre. Un tramo partido entre dos páginas sale con una marca
    // en cada una: nunca queda tapado sin marca (un '\r' de terminal puede borrar una, con el secreto que tapaba).
    // Un secreto que el programa imprime con una secuencia de terminal o un BEL en medio no es ninguna de sus formas en crudo, y
    // la limpieza del ANSI lo recompone: se busca también en lo limpio, antes de decidir dónde acaba la página
    // (SinRecompuestas). Las dos búsquedas van sobre los bytes como llegaron: con los secretos de una sesión que aún los guarda,
    // el búfer no rellena lo que tapa (BufferSalida), y la página tapa la unión. Al sellar la salida, antes de que la sesión
    // libere sus secretos, lo que taparía una lectura entera queda en el búfer (Sellar): desde ahí la página no busca nada.
    public static class PaginadorSalida
    {
        // Lo que se mira hacia atrás de más, por las secuencias de terminal que lleve en medio un secreto partido (SinRecompuestas):
        // con solo lo que ocupa un secreto, una página que empezaba dentro de uno partido por un código de color no veía su
        // principio y daba su final. Por encima de esto, una página pedida dentro de uno puede dar su final: lo mismo que un
        // servidor que lo escribiera así por su cuenta.
        public const int MiradaSecuencias = 4 * 1024;

        public static PaginaSalida Leer(BufferSalida salida, long desde, int maxBytes, bool isFinalizada, bool isComoTerminal = false)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 4);
            long pedido = Math.Max(0, desde);
            // Con secretos en la sesión, lo que llegó antes de registrar uno está en claro en el búfer: la página se busca con lo
            // de alrededor (lo más largo que se busca, menos uno, a cada lado; hacia atrás, además, MiradaSecuencias), para ver
            // la aparición que cruza uno de sus extremos. Sin ellos se lee justo la página, como siempre.
            SecretosSesion? deLaSalida = salida.SecretosDeSesion;
            SecretosSesion? sesion = deLaSalida is { IsLiberado: false, HasRegistrado: true } activa ? activa : null;
            int margen = sesion is null ? 0 : Math.Max(0, sesion.MaxBytes - 1);
            int atras = sesion is null ? 0 : margen + MiradaSecuencias;
            long inicioLectura = Math.Max(0, pedido - atras);
            int largoLectura = (int)(pedido - inicioLectura) + maxBytes + margen;
            using BufferAlquilado buffer = new(largoLectura);
            List<long> tapados = [];
            LecturaSalida leida = salida.Leer(inicioLectura, buffer.Span[..largoLectura], tapados);
            // La sesión liberó sus secretos sin sellar la salida (se sella antes: aquí solo si se liberaron por otro camino): lo
            // que tiene ya no se puede buscar y sale entero como la marca (ante la duda, tapado).
            if (!leida.IsSellada && deLaSalida is { HasRegistrado: true, IsLiberado: true })
                return Tapada(pedido, leida);
            // El búfer soltó lo de delante (pasó de su tope) y lo que queda no da para mirar atrás desde lo pedido: la página
            // empieza 'atras' bytes detrás de lo que queda, que solo sirven para mirar atrás y cuentan como descartados (si lo que
            // queda no llega a tanto, en el final: lo acota desdePagina). Si no, la primera página tras el descarte empezaba donde
            // cayera, dentro de un secreto, y daba su final. Ya sellada no se busca nada, pero salta igual, con lo que medía
            // entonces el secreto más largo de la sesión: lo que no daba con ella abierta (ese final) tampoco sale después.
            int salto = sesion is not null ? atras : leida.MaxSecretoSellado > 0 ? leida.MaxSecretoSellado - 1 + MiradaSecuencias : 0;
            if (salto > 0 && leida.InicioRetenido > 0 && pedido < leida.InicioRetenido + salto)
                return Leer(salida, leida.InicioRetenido + salto, maxBytes, isFinalizada, isComoTerminal) with { HasDatosDescartados = true };
            if (leida.IsLiberada)
                return new PaginaSalida(string.Empty, leida.Fin, leida.Fin, leida.Fin, pedido < leida.Desde) { IsLiberada = true };
            Span<byte> todo = buffer.Span[..leida.Copiados];
            // La página nunca empieza más allá del final de lo leído (pedida más allá, o tras ese salto con menos de 'atras'
            // bytes detrás del descarte): empieza en el final, vacía. Antes empezaba y seguía más allá, y lo que se anota como
            // dado (Peticion.AnotarDado) saltaba la salida que llegara hasta ahí. Acotar el salto en lugar de la página no
            // vale: la página del final vuelve a caer dentro de lo que se mira hacia atrás y el salto se repetiría sin fin.
            long desdePagina = Math.Clamp(pedido, leida.Desde, leida.Fin);
            int inicioPagina = (int)Math.Min(desdePagina - leida.Desde, todo.Length);
            int finPagina = Math.Min(todo.Length, inicioPagina + maxBytes);
            bool hasDescartados = pedido < leida.Desde;
            long fin = leida.Fin;
            // La sesión liberó sus secretos a mitad (ssh_disconnect): lo leído no se compone (llevaría en claro lo que ya no se puede
            // buscar), y se lee otra vez, ya sellada. Antes se componía con lo leído, y la página llevaba en un string lo
            // recompuesto o lo dudoso en claro. Sin nada que dar (todo es lo dudoso del final, en crudo o recompuesto): la página
            // vacía va donde empieza eso, si la pedida caía dentro, y no más allá de lo que se puede dar.
            bool isLiberados = false;
            bool isSinNada = sesion is not null && (!SinTrozoEnLosExtremos(todo, leida, sesion, isFinalizada, inicioPagina, ref finPagina, ref fin, tapados, ref isLiberados)
                || (!isLiberados && !SinRecompuestas(todo, leida, sesion, isFinalizada, inicioPagina, ref finPagina, ref fin, tapados, ref isLiberados)));
            if (isLiberados)
                return Leer(salida, desde, maxBytes, isFinalizada, isComoTerminal);
            if (isSinNada)
            {
                long vacia = Math.Clamp(fin, leida.Desde, desdePagina);
                return new PaginaSalida(string.Empty, vacia, vacia, Math.Max(fin, vacia), hasDescartados);
            }

            Span<byte> datos = todo[inicioPagina..finPagina];
            int saltados = desdePagina > 0 ? ConversorTexto.ContarContinuacionesIniciales(datos) : 0;
            datos = datos[saltados..];

            int utiles = ConversorTexto.AjustarFinUtf8(datos);
            // Una secuencia incompleta al final de una salida terminada no se completará nunca: se entrega tal cual.
            bool isFinReal = desdePagina + saltados + datos.Length == fin;
            if (utiles < datos.Length && isFinReal && isFinalizada)
                utiles = datos.Length;
            // Con la salida en curso, un carácter a medias al final aún no se puede dar: lo que se puede leer acaba delante de él
            // (como lo que puede ser el principio de un secreto), y la página que llega hasta ahí no dice que hay más. Antes 'fin'
            // seguía en lo escrito: la página vacía que empezaba en ese carácter decía que había más sin avanzar, y quien pagina
            // mientras haya más (ssh_output, la salida entera de una petición) daba vueltas hasta que el programa lo completaba.
            else if (utiles < datos.Length && isFinReal)
                fin = desdePagina + saltados + utiles;
            // La página acaba antes del final (la cortó el principio de un secreto, en crudo o recompuesto) y no tiene más que un
            // carácter a medias: lo de detrás ya se conoce y no lo completa (un secreto empieza en un carácter entero), así que se
            // entrega tal cual, como el de una salida terminada. Antes la página quedaba vacía, sin avanzar y diciendo que había
            // más, y quien pagina mientras haya más (ssh_output, la salida entera de una petición) daba vueltas en ella.
            else if (utiles == 0 && datos.Length > 0)
                utiles = datos.Length;

            if (tapados.Count == 0)
            {
                long siguiente = desdePagina + saltados + utiles;
                int longitud = ConversorTexto.LimpiarAnsi(datos[..utiles], isComoTerminal);
                return new PaginaSalida(ConversorTexto.ATexto(datos[..longitud]), desdePagina, siguiente, fin, hasDescartados);
            }

            using BufferAlquilado conMarcas = new(utiles + (tapados.Count / 2 * TapadoSecretos.MarcaUtf8.Length));
            Marcar(datos[..utiles], desdePagina + saltados, tapados, conMarcas.Span, maxBytes, out int consumidos, out int escritos);
            long siguienteConMarcas = desdePagina + saltados + consumidos;
            int limpios = ConversorTexto.LimpiarAnsi(conMarcas.Span[..escritos], isComoTerminal);
            return new PaginaSalida(ConversorTexto.ATexto(conMarcas.Span[..limpios]), desdePagina, siguienteConMarcas, fin, hasDescartados);
        }

        // La página de una salida que no se puede buscar: todo lo que queda desde lo pedido, como una sola marca.
        private static PaginaSalida Tapada(long pedido, LecturaSalida leida)
        {
            long desdePagina = Math.Clamp(pedido, leida.Desde, leida.Fin);
            return new PaginaSalida(desdePagina < leida.Fin ? TapadoSecretos.Marca : string.Empty, desdePagina, leida.Fin, leida.Fin, pedido < leida.Desde);
        }

        // Ver BufferSalida.Sellar (lo llama Peticion.Sellar, antes de que la sesión libere sus secretos).
        public static void Sellar(BufferSalida salida) => salida.Sellar(TapadosAlSellar);

        // Lo que taparía una lectura entera de la salida, ya terminada (BufferSalida.Sellar): las apariciones en crudo y las
        // recompuestas, lo dudoso del final (terminada, sale como la marca) y lo que una interrupción dejó a medias, como pares
        // (inicio, fin) absolutos en 'tapados'. false si la sesión liberó sus secretos a mitad (no se pudo buscar).
        private static bool TapadosAlSellar(ReadOnlySpan<byte> todo, LecturaSalida leida, SecretosSesion sesion, List<long> tapados)
        {
            int finPagina = todo.Length;
            long fin = leida.Fin;
            bool isLiberados = false;
            _ = SinTrozoEnLosExtremos(todo, leida, sesion, isFinalizada: true, 0, ref finPagina, ref fin, tapados, ref isLiberados);
            finPagina = todo.Length;
            if (!isLiberados)
                _ = SinRecompuestas(todo, leida, sesion, isFinalizada: true, 0, ref finPagina, ref fin, tapados, ref isLiberados);
            return !isLiberados;
        }

        // Los extremos de la página [inicioPagina, finPagina) de 'todo' (lo leído con su margen) con la primitiva del corte
        // (TapadoSecretos.CorteSinTrozo): el final cae delante de una aparición que lo cruza, que abre la página siguiente
        // (salvo si empieza en el principio de esta o antes: entonces va en esta, como la marca, que Marcar pone siempre la
        // primera); con la salida en curso y lo leído llegando a lo que hay, lo que al final puede ser el principio de un
        // secreto no se da (como lo retenido del búfer: 'fin', lo que se puede leer, baja a ese punto), y con la salida
        // terminada sale como la marca, como lo que el búfer retuvo y enmascara al cerrarse (BufferSalida.Cerrar, el lado
        // seguro): aquí también si el secreto se registró después de escribirlo, que el búfer no retuvo, porque la página no
        // sabe cuándo se registró. Antes, terminada, salía en claro («ese final es el de verdad»). Cada aparición que
        // toca la página va a 'tapados' (offsets absolutos) y sale como la marca; una que empieza antes del principio pedido,
        // desde él. Antes la página cortaba donde caía: acababa en el principio de un secreto que la frontera no reconocía, y la
        // siguiente empezaba por su resto. false si en la página no queda nada que dar (todo es lo dudoso del final). Si la
        // sesión liberó sus secretos a mitad, 'isLiberados' y nada más (Leer lee otra vez).
        private static bool SinTrozoEnLosExtremos(ReadOnlySpan<byte> todo, LecturaSalida leida, SecretosSesion sesion, bool isFinalizada, int inicioPagina, ref int finPagina, ref long fin, List<long> tapados, ref bool isLiberados)
        {
            if (TapadoSecretos.Tramos(todo, sesion, out List<(int Inicio, int Fin)> tramos) == EstadoSecretosEnum.Liberados)
                return isLiberados = true;

            bool isHastaElFinal = leida.Desde + todo.Length == leida.Fin;
            bool isEnCurso = !isFinalizada && isHastaElFinal;
            int finSeguro = todo.Length;
            if (isHastaElFinal)
            {
                if (TapadoSecretos.CorteSinTrozo(todo, todo.Length, isFinalIncompleto: true, sesion, out int sinDudoso, out _) == EstadoSecretosEnum.Liberados)
                    return isLiberados = true;
                if (sinDudoso < todo.Length)
                {
                    if (isEnCurso)
                        finSeguro = sinDudoso;
                    else
                        tramos.Add((sinDudoso, todo.Length));
                }
            }

            // Lo que una interrupción de native_ssh dejó a medias sale como la marca, aunque detrás llegara algo (FinalesInterrumpidos).
            foreach (int final in FinalesInterrumpidos(todo, leida))
            {
                if (TapadoSecretos.CorteSinTrozo(todo[..final], final, isFinalIncompleto: true, sesion, out int sinDudosoInterrumpido, out _) == EstadoSecretosEnum.Liberados)
                    return isLiberados = true;
                if (sinDudosoInterrumpido < final)
                    tramos.Add((sinDudosoInterrumpido, final));
            }

            if (TapadoSecretos.CorteSinTrozo(todo, finPagina, isFinalIncompleto: false, sesion, out int corte, out _) == EstadoSecretosEnum.Liberados)
                return isLiberados = true;
            if (corte <= inicioPagina)
                corte = finPagina;
            corte = Math.Min(corte, finSeguro);
            // Solo con la salida en curso baja lo que se puede leer: si no, el final de lo leído no es el de la salida, y una
            // página que llega hasta él (la que da entera una recompuesta, SinRecompuestas) se quedaba sin más.
            if (isEnCurso)
                fin = Math.Min(fin, leida.Desde + finSeguro);
            if (corte <= inicioPagina)
                return false;

            finPagina = corte;
            foreach ((int inicio, int final) in tramos)
                if (final > inicioPagina && inicio < finPagina)
                {
                    tapados.Add(leida.Desde + inicio);
                    tapados.Add(leida.Desde + final);
                }

            Juntar(tapados);
            return true;
        }

        // Dónde lo de delante puede ser el principio de un secreto que una interrupción de native_ssh dejó a medias, si detrás llegó
        // algo (BufferSalida.MarcarInterrupcion): el byte en que se mandó el Ctrl+C, si cae dentro de lo leído con algo delante;
        // y, si lo que vino después acaba en saltos de línea (el que escribe bash tras matar el trabajo), lo de delante de esos
        // saltos, por si antes llegó lo que el programa ya había escrito, caiga donde caiga ese byte: dentro de lo leído, en su
        // principio o delante (la página del final puede empezar mucho después). Dónde empiezan esos saltos lo sabe la salida
        // (LecturaSalida.FinSinSaltos), aunque no quepan en lo leído: antes se miraba en lo leído, y con más saltos detrás de los
        // que caben en el margen de la página (lo que ocupa el secreto menos uno) la regla no se aplicaba y su principio salía.
        // Relativos a 'todo'; ninguno si no hubo interrupción o si detrás no llegó nada en lo leído (entonces es el final de lo
        // leído, como siempre).
        private static List<int> FinalesInterrumpidos(ReadOnlySpan<byte> todo, LecturaSalida leida)
        {
            List<int> finales = [];
            if (leida.Interrupcion is not { } interrupcion || interrupcion >= leida.Desde + todo.Length)
                return finales;

            int enLoLeido = (int)Math.Max(0, interrupcion - leida.Desde);
            if (enLoLeido > 0)
                finales.Add(enLoLeido);
            long sinSaltos = leida.FinSinSaltos;
            if (sinSaltos > leida.Desde + enLoLeido && sinSaltos < leida.Fin && sinSaltos <= leida.Desde + todo.Length)
                finales.Add((int)(sinSaltos - leida.Desde));
            return finales;
        }

        // La segunda búsqueda, en lo limpio. La limpieza de la página (ConversorTexto.LimpiarAnsi) quita las secuencias de
        // terminal y los BEL, y un secreto que el programa imprimió con una en medio se recompone al quitarla: en crudo no es
        // ninguna de sus formas, y la página lo enseñaba entero o, si su borde caía dentro, su principio (y la siguiente, su
        // final). Cada aparición recompuesta se trata como una de crudo (SinTrozoEnLosExtremos): la página acaba delante de la
        // que cruza su final o, si empieza en el principio de la página, llega hasta su final (sale entera, como la marca); y
        // la que toca la página sale como la marca, con lo de en medio. Se busca desde el principio de la página, que es como la
        // limpia la página (desde el margen de delante, una OSC que empieza en él se come lo que la página sí enseña), y otra
        // vez desde el margen, para la que empieza antes de la página y entra en ella. Lo del final de lo leído que puede ser
        // el principio de una recompuesta, si la salida sigue, no se da: la página acaba delante; si la página empieza en ello,
        // con la salida en curso y lo leído llegando a lo que hay no se da nada aún (como lo dudoso en crudo) y si no sale como
        // la marca. Con la salida terminada y lo leído llegando a su final, sale como la marca (como en crudo, donde el búfer
        // enmascara al cerrarse lo que retuvo): antes salía en claro, y con un color en medio salía más que sin él. false si en
        // la página no queda nada que dar. Límite: en una página pedida desde dentro de una recompuesta,
        // su principio puede caer fuera del margen de delante, que cubre lo que ocupa un secreto y no lo que ocupen las
        // secuencias de en medio.
        private static bool SinRecompuestas(ReadOnlySpan<byte> todo, LecturaSalida leida, SecretosSesion sesion, bool isFinalizada, int inicioPagina, ref int finPagina, ref long fin, List<long> tapados, ref bool isLiberados)
        {
            bool isFinDeVerdad = isFinalizada && leida.Desde + todo.Length == leida.Fin;
            if (Recompuestas(todo, inicioPagina, sesion, isConDudoso: true, out List<(int Inicio, int Fin)> enLaPagina, out int dudoso, out _) == EstadoSecretosEnum.Liberados)
                return isLiberados = true;

            List<(int Inicio, int Fin)> marcar = [];
            bool isEnCurso = !isFinalizada && leida.Desde + todo.Length == leida.Fin;
            if (inicioPagina > 0)
            {
                if (Recompuestas(todo, 0, sesion, isConDudoso: true, out List<(int Inicio, int Fin)> desdeElMargen, out int dudosoDesdeElMargen, out int principioDesdeElMargen) == EstadoSecretosEnum.Liberados)
                    return isLiberados = true;
                foreach ((int inicio, int final) in desdeElMargen)
                    if (inicio < inicioPagina && final > inicioPagina)
                        marcar.Add((inicio, final));
                // Lo dudoso del final medido desde el margen: una página que empieza dentro (pedida con un desdeByte que no es
                // ningún siguienteByte, o la que sigue a una que acabó al final de una aparición que lo solapa), con la salida en
                // curso, no da nada de ello, como lo dudoso en crudo. Medido solo desde el principio de la página no lo veía: su
                // principio quedaba delante, y la página daba el resto en claro. Cuenta dónde empieza (principio), no dónde lo deja
                // esa aparición (dudoso): con eso, la página siguiente empezaba justo ahí y daba lo que la anterior había retenido.
                if (isEnCurso && principioDesdeElMargen < inicioPagina)
                {
                    fin = Math.Min(fin, leida.Desde + Math.Min(dudosoDesdeElMargen, inicioPagina));
                    return false;
                }

                // Terminada, la página que empieza dentro de lo dudoso del final es toda de ello: sale como la marca.
                if (isFinDeVerdad && principioDesdeElMargen < inicioPagina)
                    marcar.Add((inicioPagina, todo.Length));
            }

            // Lo que una interrupción de native_ssh dejó a medias sale como la marca, aunque detrás llegara algo (FinalesInterrumpidos).
            foreach (int final in FinalesInterrumpidos(todo, leida))
            {
                if (final <= inicioPagina)
                    continue;
                if (Recompuestas(todo[..final], 0, sesion, isConDudoso: true, out _, out int dudosoInterrumpido, out _) == EstadoSecretosEnum.Liberados)
                    return isLiberados = true;
                if (dudosoInterrumpido < final && dudosoInterrumpido < finPagina)
                    marcar.Add((Math.Max(dudosoInterrumpido, inicioPagina), final));
            }

            // Hasta dónde se puede dar: lo dudoso en crudo ya bajó 'fin'. La que empieza antes de la página y pasa de su final la
            // cubre entera: la página llega hasta su final.
            int legible = (int)Math.Clamp(fin - leida.Desde, 0, todo.Length);
            foreach ((int _, int final) in marcar)
                finPagina = Math.Max(finPagina, Math.Min(final, legible));
            foreach ((int inicio, int final) in enLaPagina)
            {
                if (inicio >= finPagina || final <= finPagina)
                    continue;

                finPagina = inicio > inicioPagina ? inicio : Math.Max(finPagina, Math.Min(final, legible));
            }

            if (dudoso < finPagina && isFinDeVerdad)
                marcar.Add((Math.Max(dudoso, inicioPagina), finPagina));
            else if (dudoso < finPagina)
            {
                if (dudoso > inicioPagina)
                    finPagina = dudoso;
                else if (isEnCurso)
                {
                    fin = Math.Min(fin, leida.Desde + dudoso);
                    return false;
                }
                else
                    marcar.Add((inicioPagina, finPagina));
            }

            if (isEnCurso && dudoso < todo.Length)
                fin = Math.Min(fin, leida.Desde + dudoso);

            marcar.AddRange(enLaPagina);
            foreach ((int inicio, int final) in marcar)
                if (final > inicioPagina && inicio < finPagina)
                {
                    tapados.Add(leida.Desde + inicio);
                    tapados.Add(leida.Desde + final);
                }

            Juntar(tapados);
            return true;
        }

        // Las apariciones de los secretos de 'sesion' en 'todo[desde..]' limpio que la limpieza recompone (en crudo ocupan más que
        // limpias), en crudo (índices de 'todo') y por su inicio. Se limpia sin tratar el CR como un terminal: así solo se
        // quitan bytes y nada se borra, y lo que una página deja ver, la limpie como la limpie, está aquí entero. Con
        // isConDudoso, en 'dudoso' dónde empieza en crudo lo del final que puede ser el principio de una (con algo quitado dentro
        // o detrás, que puede seguir después de lo leído); todo.Length si nada. Lo de en medio va a un array del pool fijado,
        // que vuelve a cero.
        // 'principio': dónde empieza lo dudoso aunque empiece dentro de una aparición entera (que lo deja en su final, 'dudoso').
        private static EstadoSecretosEnum Recompuestas(ReadOnlySpan<byte> todo, int desde, SecretosSesion sesion, bool isConDudoso, out List<(int Inicio, int Fin)> recompuestas, out int dudoso, out int principio)
        {
            recompuestas = [];
            dudoso = todo.Length;
            principio = todo.Length;
            ReadOnlySpan<byte> crudo = todo[desde..];
            if (crudo.IsEmpty)
                return EstadoSecretosEnum.Buscados;

            byte[] limpio = PoolFijado.Alquilar(crudo.Length);
            int[] origen = ArrayPool<int>.Shared.Rent(crudo.Length);
            try
            {
                crudo.CopyTo(limpio);
                int limpios = ConversorTexto.LimpiarAnsi(limpio.AsSpan(0, crudo.Length), isComoTerminal: false, origen.AsSpan(0, crudo.Length));
                ReadOnlySpan<byte> texto = limpio.AsSpan(0, limpios);
                EstadoSecretosEnum estado = TapadoSecretos.Tramos(texto, sesion, out List<(int Inicio, int Fin)> tramos);
                if (estado == EstadoSecretosEnum.Liberados)
                    return estado;

                foreach ((int inicio, int final) in tramos)
                {
                    int crudoInicio = desde + origen[inicio];
                    int crudoFin = desde + origen[final - 1] + 1;
                    if (crudoFin - crudoInicio > final - inicio)
                        recompuestas.Add((crudoInicio, crudoFin));
                }

                // Y un secreto partido por un ESC suelto, que la limpieza no recompone (se come la letra de detrás del ESC). Como
                // arriba, solo las que en crudo llevan algo dentro (un ESC): las enteras las tapa la página.
                List<(int Inicio, int Fin)> sinEsc = [];
                if (TapadoSecretos.TramosSinEscSueltos(crudo, sesion, sinEsc) == EstadoSecretosEnum.Liberados)
                    return EstadoSecretosEnum.Liberados;
                foreach ((int inicio, int final) in sinEsc)
                    if (crudo[inicio..final].Contains((byte)0x1B))
                        recompuestas.Add((desde + inicio, desde + final));
                recompuestas.Sort(static (a, b) => a.Inicio.CompareTo(b.Inicio));

                if (!isConDudoso || limpios == 0)
                    return estado;

                estado = sesion.LongitudPrefijoAlFinal(texto, 0, out int prefijo);
                if (estado == EstadoSecretosEnum.Liberados || prefijo == 0)
                    return estado;

                // Si empieza dentro de una aparición entera, esa se queda (será la marca) y es dudoso solo lo de detrás: la página
                // acaba ahí. Pero 'principio' dice dónde empezó, para la página siguiente (SinRecompuestas).
                int sinMover = limpios - prefijo;
                int movido = TapadoSecretos.FueraDeAparicion(tramos, sinMover, isAlFinal: true);
                if (movido < limpios && crudo.Length - origen[movido] > limpios - movido)
                    dudoso = desde + origen[movido];
                if (crudo.Length - origen[sinMover] > limpios - sinMover)
                    principio = desde + origen[sinMover];
                return estado;
            }
            finally
            {
                PoolFijado.Devolver(limpio);
                ArrayPool<int>.Shared.Return(origen);
            }
        }

        // 'tapados' (pares inicio, fin) ordenados por su inicio y sin solapes: los del búfer y las apariciones de la página
        // pueden tocarse (un secreto con '*', el carácter con que el búfer tapa).
        private static void Juntar(List<long> tapados)
        {
            List<(long Inicio, long Fin)> pares = new(tapados.Count / 2);
            for (int i = 0; i < tapados.Count; i += 2)
                pares.Add((tapados[i], tapados[i + 1]));
            pares.Sort(static (a, b) => a.Inicio.CompareTo(b.Inicio));
            tapados.Clear();
            foreach ((long inicio, long final) in pares)
                if (tapados.Count > 0 && inicio <= tapados[^1])
                    tapados[^1] = Math.Max(tapados[^1], final);
                else
                {
                    tapados.Add(inicio);
                    tapados.Add(final);
                }
        }

        // Copia 'datos' (que empiezan en el offset absoluto 'base') a 'destino' con la marca en cada tramo de 'tapados' (pares
        // inicio, fin absolutos, ordenados), sin pasar de 'maxBytes' escritos salvo por una primera marca. 'consumidos': los
        // bytes de 'datos' que caben (lo demás va en la página siguiente).
        private static void Marcar(ReadOnlySpan<byte> datos, long inicioDatos, List<long> tapados, Span<byte> destino, int maxBytes, out int consumidos, out int escritos)
        {
            consumidos = 0;
            escritos = 0;
            for (int i = 0; i < tapados.Count; i += 2)
            {
                int inicio = (int)Math.Clamp(tapados[i] - inicioDatos, 0, datos.Length);
                int fin = (int)Math.Clamp(tapados[i + 1] - inicioDatos, 0, datos.Length);
                if (fin <= inicio || inicio < consumidos)
                    continue;

                if (!TryCopiar(datos[consumidos..inicio], destino, maxBytes, ref consumidos, ref escritos))
                    return;

                if (escritos > 0 && escritos + TapadoSecretos.MarcaUtf8.Length > maxBytes)
                    return;

                TapadoSecretos.MarcaUtf8.CopyTo(destino[escritos..]);
                escritos += TapadoSecretos.MarcaUtf8.Length;
                consumidos = fin;
            }

            _ = TryCopiar(datos[consumidos..], destino, maxBytes, ref consumidos, ref escritos);
        }

        // Copia 'tramo' entero si cabe; si no, lo que quepa sin partir un carácter UTF-8, y false.
        private static bool TryCopiar(ReadOnlySpan<byte> tramo, Span<byte> destino, int maxBytes, ref int consumidos, ref int escritos)
        {
            int sitio = maxBytes - escritos;
            if (tramo.Length <= sitio)
            {
                tramo.CopyTo(destino[escritos..]);
                escritos += tramo.Length;
                consumidos += tramo.Length;
                return true;
            }

            int caben = sitio <= 0 ? 0 : ConversorTexto.AjustarFinUtf8(tramo[..sitio]);
            tramo[..caben].CopyTo(destino[escritos..]);
            escritos += caben;
            consumidos += caben;
            return false;
        }
    }
}
