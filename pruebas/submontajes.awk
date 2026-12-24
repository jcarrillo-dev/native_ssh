# Los puntos de montaje que hay por debajo del directorio H (con su '/' final; va en la variable de entorno H) en un
# mountinfo del núcleo, uno por línea, con sus escapes deshechos: el núcleo escribe un espacio como \040, un tabulador como
# \011, un salto de línea como \012 y una barra invertida como \134. H va por el entorno y no con -v, que deshace los escapes
# de C de su valor (una barra invertida del home dejaba de casar). Un punto de montaje con un salto de línea no cabe en una
# salida por líneas: sale con 2 y lo dice. Lo usa confinar.sh (sshd-local.sh), con LC_ALL=C.
function desescapar(s,    r) {
    r = ""
    while (match(s, /\\[0-7][0-7][0-7]/)) {
        r = r substr(s, 1, RSTART - 1) sprintf("%c", substr(s, RSTART + 1, 1) * 64 + substr(s, RSTART + 2, 1) * 8 + substr(s, RSTART + 3, 1))
        s = substr(s, RSTART + 4)
    }
    return r s
}
BEGIN { h = ENVIRON["H"] }
{
    m = desescapar($5)
    if (h == "" || index(m, h) != 1)
        next
    if (index(m, "\n") > 0) {
        print "submontajes.awk: el punto de montaje " $5 " lleva un salto de línea" > "/dev/stderr"
        exit 2
    }
    print m
}
