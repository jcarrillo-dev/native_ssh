"""Segunda capa de los humos frente al sudo del anfitrión, detrás del confinamiento del sshd de las pruebas (sshd-local.sh).

El binario de los humos corre contra un shell de esta máquina: ningún mensaje puede pedir un programa privilegiado (un
argumento sudo que no sea false, o un texto que nombre sudo, sudoedit, pkexec, doas, run0 o systemd-run, o 'su' donde un
shell lo toma por orden). Mira el texto con los escapes de JSON deshechos y, si es JSON, cada nombre y cada cadena por
separado (las claves, las del JSON leído), como native_ssh.Test/Utilidades/Procesos/GuardaSudoBinario.cs. Es una lista de
grafías: lo que no está en ella (una orden partida o construida por el shell, como s''udo o LANG=C su) lo para el
confinamiento, no esta guarda.

Uso como módulo: motivo(texto) da el motivo o None. Como programa (python3 -I guarda_sudo.py --probar): lee un mensaje por
línea de la entrada y escribe por cada uno su motivo o «-».
"""
import json
import re
import sys

PRIVILEGIADOS = ("sudo", "sudoedit", "pkexec", "doas", "run0")
# Los que llevan un guion (las palabras de la guarda lo parten): nombrados enteros, sin una letra, cifra, '_' ni '-' pegados.
PRIVILEGIADOS_CON_GUION = ("systemd-run",)
LANZADORES = ("exec", "env", "command", "builtin", "nohup", "time", "nice", "setsid", "stdbuf", "timeout", "xargs", "eval", "then", "do", "else", "if", "elif", "while", "until", "coproc")
SEPARADORES = ";&|(){`\n\r\"!"
FINES = " \t\n\r\"';&|)`}<>"
_ESCAPES = {"n": "\n", "r": "\r", "t": "\t", "b": "\b", "f": "\f", "/": "/", "\\": "\\", '"': '"'}


def deshacer_escapes(texto):
    salida = []
    i = 0
    while i < len(texto):
        c = texto[i]
        if c != "\\" or i + 1 >= len(texto):
            salida.append(c)
            i += 1
            continue
        siguiente = texto[i + 1]
        if siguiente == "u" and re.fullmatch(r"[0-9A-Fa-f]{4}", texto[i + 2:i + 6] or ""):
            salida.append(chr(int(texto[i + 2:i + 6], 16)))
            i += 6
            continue
        if siguiente in _ESCAPES:
            salida.append(_ESCAPES[siguiente])
            i += 2
            continue
        salida.append(c)
        i += 1
    return "".join(salida)


def _en_posicion_de_orden(texto, inicio):
    if inicio > 0 and texto[inicio - 1] == "/":
        return True
    j = inicio - 1
    while j >= 0 and texto[j] in " \t":
        j -= 1
    if j < 0 or texto[j] in SEPARADORES:
        return True
    fin_previa = j + 1
    while j >= 0 and (texto[j].isascii() and (texto[j].isalnum() or texto[j] == "_")):
        j -= 1
    return texto[j + 1:fin_previa] in LANZADORES


def _entre_comillas_simples(texto, inicio, fin):
    return inicio > 0 and texto[inicio - 1] == "'" and fin < len(texto) and texto[fin] == "'" and _en_posicion_de_orden(texto, inicio - 1)


def motivo_en_texto(texto, crudo):
    # crudo: el mensaje entero, con las claves del JSON en el texto; en una cadena ya leída no hay claves.
    for coincidencia in re.finditer(r'"sudo"', texto if crudo else "", re.I):
        tras = texto[coincidencia.end():].lstrip()
        if tras.startswith(":") and not tras[1:].lstrip().startswith("false"):
            return "lleva el argumento sudo con un valor que no es false"
    for programa in PRIVILEGIADOS_CON_GUION:
        if re.search(r"(?<![A-Za-z0-9_-])" + re.escape(programa) + r"(?![A-Za-z0-9_-])", texto, re.I):
            return "nombra " + programa
    for palabra in re.finditer(r"[A-Za-z0-9_]+", texto):
        inicio, fin, valor = palabra.start(), palabra.end(), palabra.group(0)
        es_clave_sudo = crudo and valor.lower() == "sudo" and inicio > 0 and texto[inicio - 1] == '"' and fin < len(texto) and texto[fin] == '"' and texto[fin + 1:].lstrip().startswith(":")
        if valor.lower() in PRIVILEGIADOS and not es_clave_sudo:
            return "nombra " + valor.lower()
        if valor == "su" and (_en_posicion_de_orden(texto, inicio) or _entre_comillas_simples(texto, inicio, fin)) and (fin == len(texto) or texto[fin] in FINES):
            return "lanza su"
    return None


def _motivo_en_nodo(nodo):
    if isinstance(nodo, dict):
        for nombre, valor in nodo.items():
            if nombre.lower() == "sudo":
                if valor is not False:
                    return "lleva el argumento sudo con un valor que no es false"
                continue
            m = motivo_en_texto(nombre, False) or _motivo_en_nodo(valor)
            if m:
                return m
        return None
    if isinstance(nodo, list):
        for elemento in nodo:
            m = _motivo_en_nodo(elemento)
            if m:
                return m
        return None
    if isinstance(nodo, str):
        return motivo_en_texto(nodo, False)
    return None


def motivo(texto):
    m = motivo_en_texto(deshacer_escapes(texto), True)
    if m:
        return m
    try:
        raiz = json.loads(texto)
    except ValueError:
        return None
    return _motivo_en_nodo(raiz)


def exigir(texto):
    m = motivo(texto)
    if m:
        raise SystemExit("FALLO: el humo no puede pedir programas privilegiados del anfitrión (" + m + "): " + texto[:200])


if __name__ == "__main__":
    if sys.argv[1:] != ["--probar"]:
        raise SystemExit("uso: python3 -I guarda_sudo.py --probar < mensajes")
    for linea in sys.stdin:
        linea = linea.rstrip("\n")
        if linea:
            print(motivo(linea) or "-")
