#!/usr/bin/env python3
"""Comprueba que cada documento en español tiene su traducción al inglés (X.md y X_EN.md) y que las dos dicen lo mismo, línea a línea.

Uso: python3 pruebas/documentos_en.py [raíz del repositorio]

El español es la fuente. Las dos versiones tienen las mismas líneas, y en cada una tienen que coincidir los títulos, las viñetas, las
tablas, lo que va entre acentos graves, las cifras, las negritas y los enlaces. Un _EN solo enlaza a
documentos _EN, y uno en español, solo a documentos en español, salvo el enlace de idioma de la tercera línea. No comprueba que la
traducción sea buena ni ve un cambio que solo toca palabras: eso hay que leerlo.
"""
import collections
import glob
import os
import re
import sys

RAIZ = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
CODIGO = re.compile(r"(?<!`)(`+)(?!`)(.+?)(?<!`)\1(?!`)")
ENLACE = re.compile(r"\]\(([^)\s]+)\)")
TEXTO = re.compile(r"\[([^\[\]]*)\]\(")
PREFIJO = re.compile(r"\s*(?:>\s*)*(?:(?:[-*+]|\d+\.)\s+)?")
NUMERO = re.compile("\\d+(?:[.,  \u202f\u00a0]\\d+)*")
ESPANOL = re.compile(r"\b(que|los|las|una|para|con|por|está|como|pero|cuando|también|sin|más|del|desde|hasta|donde|porque|así|cada|entre|sobre|según|si|no hay|el|la|de|en|y)\b", re.I)
ETIQUETAS = {"Regla:   ": "Rule:    ", "Bloquea: ": "Blocks:  ", "Pasa:    ": "Passes:  "}
# Páginas de fuera que tienen su versión en inglés.
FUERA = {"https://keepachangelog.com/es-ES/1.1.0/": "https://keepachangelog.com/en/1.1.0/", "https://semver.org/lang/es/": "https://semver.org/"}
AVISO = "the tool descriptions, the errors and the skill of native_ssh are in Spanish, and are quoted here as they are."


def gemelo(ruta):
    return ruta[:-3] + "_EN.md"


def documentos(raiz):
    """Los documentos que se traducen: la raíz (menos los avisos de terceros, ya en inglés), docs/ y los README de los paquetes."""
    r = [f for f in ("README.md", "SECURITY.md", "CHANGELOG.md") if os.path.exists(os.path.join(raiz, f))]
    r += sorted(os.path.relpath(p, raiz).replace(os.sep, "/") for p in glob.glob(os.path.join(raiz, "docs", "*.md")) if not p.endswith("_EN.md"))
    r += sorted(os.path.relpath(p, raiz).replace(os.sep, "/") for p in glob.glob(os.path.join(raiz, "empaquetado", "README-*.md")) if not p.endswith("_EN.md"))
    return r


def cuenta(xs):
    return collections.Counter(xs)


def cifra(x, decimal, millares):
    """El número sin separadores de millares y con punto decimal: 1,5 y 1.5 casan; 1,5 y 15, no. Una versión (2.0.0) se queda como está."""
    x = re.sub("[\u2009\u202f\u00a0]", " ", x)
    for s in (millares, " "):
        if re.fullmatch(rf"\d{{1,3}}({re.escape(s)}\d{{3}})+({re.escape(decimal)}\d+)?", x):
            x = x.replace(s, "")
    return x.replace(decimal, ".")


def falta(a, b):
    """Lo que sobra a cada lado, legible."""
    return f"solo en español {sorted((a - b).elements())[:6]}, solo en inglés {sorted((b - a).elements())[:6]}"


def en_ingles(tramo):
    """Un documento citado por su nombre, entre acentos graves o como texto de un enlace, se cita en inglés por su nombre _EN."""
    return re.sub(r"^((?:(?:\.\./)?docs/)?[a-z-]+|(?:\.\./)?(?:SECURITY|CHANGELOG))\.md$", r"\1_EN.md", tramo)


def compara_linea(es, en, en_valla, final=False):
    """Las diferencias entre una línea y su traducción, como lista de textos (vacía si casan). final: el inglés ya cita los _EN."""
    es, en = es.rstrip("\n"), en.rstrip("\n")
    if (es.strip() == "") != (en.strip() == ""):
        return ["una está vacía y la otra no"]
    if en_valla:
        def orden(t):
            for a, b in ETIQUETAS.items():
                t = t.replace(a, b, 1) if t.startswith(a) else t
            return re.split(r"(?:^|\s+)#\s", t)[0].rstrip()
        return [] if orden(es) == orden(en) else [f"el bloque de código cambia: «{es[:90]}» y «{en[:90]}»"]
    r = []
    if es.startswith("#"):
        a, b = es.split(" ")[0], en.split(" ")[0]
        r += [] if a == b else [f"nivel de título {a} y {b}"]
    elif PREFIJO.match(es)[0] != PREFIJO.match(en)[0]:
        r.append(f"sangría o viñeta: {PREFIJO.match(es)[0]!r} y {PREFIJO.match(en)[0]!r}")
    nombre = str if final else en_ingles
    ce, ci = cuenta(en_ingles(m[1]) for m in CODIGO.findall(es)), cuenta(nombre(m[1]) for m in CODIGO.findall(en))
    r += [] if ce == ci else ["entre acentos graves: " + falta(ce, ci)]
    le, li = cuenta(ENLACE.findall(es)), cuenta(ENLACE.findall(en))
    r += [] if le == li else ["enlaces: " + falta(le, li)]
    if final and (otros := [x for x in TEXTO.findall(en) if en_ingles(x) != x]):
        r.append(f"el texto de un enlace nombra el documento en español: {otros}")
    se, si = (ENLACE.sub("]", CODIGO.sub("`", x)) for x in (es, en))
    ne, ni = cuenta(cifra(x, ",", ".") for x in NUMERO.findall(se)), cuenta(cifra(x, ".", ",") for x in NUMERO.findall(si))
    r += [] if ne == ni else ["cifras: " + falta(ne, ni)]
    r += [] if se.count("**") == si.count("**") else [f"negritas: {se.count('**')} y {si.count('**')} marcas"]
    if es.lstrip().startswith("|") and se.replace("\\|", "").count("|") != si.replace("\\|", "").count("|"):
        r.append("la tabla no tiene las mismas columnas")
    if cuenta(re.findall(r"@[A-Z]+@", es)) != cuenta(re.findall(r"@[A-Z]+@", en)):
        r.append("los marcadores @…@ no coinciden")
    if "«" in si or "»" in si:
        r.append("comillas españolas en el inglés")
    quedan = ESPANOL.findall(re.sub(r"\"[^\"]*\"", "", si))
    if len(quedan) > 2:
        r.append(f"parece que queda español: {quedan[:8]}")
    if len(es) > 60 and not 0.55 <= len(en) / len(es) <= 1.3:
        r.append(f"longitud sospechosa: {len(es)} y {len(en)} caracteres")
    return r


def compara(les, len_, primera=1, final=False):
    """Compara dos listas de líneas. Devuelve [(línea, diferencia)]."""
    if len(les) != len(len_):
        return [(primera, f"no tienen las mismas líneas: {len(les)} y {len(len_)}")]
    r, valla = [], False
    for i, (a, b) in enumerate(zip(les, len_), primera):
        marca = a.lstrip().startswith("```")
        if marca != b.lstrip().startswith("```"):
            return r + [(i, "un bloque de código empieza o acaba en otro sitio")]
        if marca:
            valla = not valla
            r += [] if a.rstrip() == b.rstrip() else [(i, "la marca del bloque de código cambia")]
            continue
        r += [(i, x) for x in compara_linea(a, b, valla, final)]
    return r


def ancla(t):
    import unicodedata
    t = re.sub(r"[`*]", "", re.sub(r"\[([^\]]*)\]\([^)]*\)", r"\1", t)).strip().lower()
    return "".join(c for c in t if c in " -_" or unicodedata.category(c)[0] in "LN").replace(" ", "-")


def titulos(lineas):
    r, valla = [], False
    for x in lineas:
        if x.lstrip().startswith("```"):
            valla = not valla
        elif not valla and (m := re.match(r"(#{1,6}) +(.*?)\s*$", x)):
            r.append((m[1], m[2]))
    return r


def traduce_enlace(u, desde, raiz, anclas):
    """El destino en inglés de un enlace de un documento en español. anclas: {archivo: {ancla en español: ancla en inglés}}."""
    if u in FUERA:
        return FUERA[u]
    m = re.fullmatch(r"(https://github\.com/jcarrillo-dev/native_ssh/blob/[^/]+/)?([^#:]*)(#.*)?", u)
    if not m:
        return u
    fuera, ruta, h = m[1] or "", m[2], m[3] or ""
    real = ruta if fuera else os.path.normpath(os.path.join(os.path.dirname(desde), ruta)).replace(os.sep, "/") if ruta else desde
    if real not in anclas:
        return u
    return fuera + (gemelo(ruta) if ruta else "") + ("#" + anclas[real].get(h[1:], "SIN-ANCLA") if h else "")


def main(raiz):
    mal = 0

    def di(f, i, que):
        nonlocal mal
        mal += 1
        print(f"{f}:{i}: {que}")

    docs = documentos(raiz)
    texto = {}
    for f in docs:
        for x in (f, gemelo(f)):
            if not os.path.exists(os.path.join(raiz, x)):
                di(x, 1, "no existe")
                continue
            with open(os.path.join(raiz, x), encoding="utf-8") as h:
                texto[x] = h.readlines()
    anclas = {}
    for f in docs:
        if gemelo(f) not in texto:
            continue
        te, ti = titulos(texto[f]), titulos(texto[gemelo(f)])
        if [a for a, _ in te] != [a for a, _ in ti]:
            di(gemelo(f), 1, "no tiene los mismos títulos que el español")
        anclas[f] = {ancla(a[1]): ancla(b[1]) for a, b in zip(te, ti)}
    for f in anclas:
        g = gemelo(f)
        nf, ng = os.path.basename(f), os.path.basename(g)
        if texto[f][2:3] != [f"[English]({ng})\n"]:
            di(f, 3, f"tiene que ser el enlace de idioma: [English]({ng})")
        if texto[g][2:3] != [f"[Español]({nf}) · {AVISO[0].upper()}{AVISO[1:]}\n"]:
            di(g, 3, "tiene que ser el enlace de idioma, con el aviso de los textos en español")
        les = [ENLACE.sub(lambda m: "](" + traduce_enlace(m[1], f, raiz, anclas) + ")", x) if i != 2 else "\n" for i, x in enumerate(texto[f])]
        for i, que in compara(les, [x if i != 2 else "\n" for i, x in enumerate(texto[g])], final=True):
            di(g, i, que)
        for i, x in enumerate(texto[f], 1):
            if i != 3 and "_EN.md" in " ".join(ENLACE.findall(x)):
                di(f, i, "un documento en español enlaza a uno en inglés")
    print(f"{len(anclas)} documentos con su traducción; {mal} diferencias")
    return 1 if mal else 0


if __name__ == "__main__":
    sys.exit(main(os.path.abspath(sys.argv[1]) if len(sys.argv) > 1 else RAIZ))
