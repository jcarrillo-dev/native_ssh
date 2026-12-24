#!/usr/bin/env bash
# Prueba de humo del transporte HTTP: --http (solo loopback) y --http-unsecure (todas las interfaces), los dos con el
# token obligatorio (NATIVE_SSH_TOKEN_HTTP o un fichero 0600 en NATIVE_SSH_TOKEN_HTTP_FICHERO); sin token no arranca.
# Uso: pruebas/humo-http.sh [ruta-binario]   (por defecto artefactos/NativeSsh)
set -euo pipefail
# Sin volcados de memoria de nada de lo que se lanza desde aquí (sshd, sus sesiones, el binario): un aborto deja su
# entrada en coredumpctl, pero no guarda la memoria del proceso.
ulimit -c 0

RAIZ="$(cd "$(dirname "$0")/.." && pwd)"
BINARIO="${1:-$RAIZ/artefactos/NativeSsh}"
# Directorio de estado propio, que se le pasa siempre a sshd-local.sh (al iniciar y al parar) junto con el ForceCommand y
# las líneas extra por defecto y siempre en modo aislado (sin la cuenta de pruebas): lo exportado fuera (NATIVE_SSH_DIR_ESTADO,
# NATIVE_SSH_FORCE_COMMAND, NATIVE_SSH_SSHD_EXTRA, NATIVE_SSH_CUENTA_*)
# no cambia dónde busca el humo la clave y known_hosts, y el humo no para el sshd de las pruebas de este repositorio.
ESTADO="$RAIZ/pruebas/.estado-humo-http"
sshd_local() { NATIVE_SSH_DIR_ESTADO="$ESTADO" NATIVE_SSH_FORCE_COMMAND= NATIVE_SSH_SSHD_EXTRA= NATIVE_SSH_CUENTA_USUARIO= "$RAIZ/pruebas/sshd-local.sh" "$1"; }
PUERTO_HTTP="${NATIVE_SSH_PUERTO_HTTP_PRUEBAS:-18722}"
PID_MCP=""
# Un temporal propio, creado antes del sshd: sus sesiones tienen un /tmp propio y de él solo ven TMPDIR (y el directorio de
# estado y el home de prueba), así que lo que el humo prepara para ellas va aquí. Se borra al salir, tras parar el sshd.
TMPDIR_HUMO="$(mktemp -d -t ns_humo_http_tmp_XXXXXX)"
export TMPDIR="$TMPDIR_HUMO"
# Token de la prueba, en un fichero 0600 propio (se borra al salir).
FICHERO_TOKEN="$(mktemp)"
TOKEN="humo-$(od -An -N16 -tx1 /dev/urandom | tr -d ' \n')"
printf '%s\n' "$TOKEN" > "$FICHERO_TOKEN"
chmod 600 "$FICHERO_TOKEN"
# Directorio propio (ruta canónica) para ssh_stat: nunca /tmp ni nada que dependa de restos ajenos; se borra al salir.
DIRECTORIO_HUMO="$(cd "$(mktemp -d -t ns_humo_http_XXXXXX)" && pwd -P)"
# La bandeja local del binario, dentro: sin NATIVE_SSH_BANDEJA usaría la de serie (<temporal>/native_ssh-<usuario>), la de
# quien pasa el humo si el temporal es el de serie.
export NATIVE_SSH_BANDEJA="$DIRECTORIO_HUMO/bandeja"

parar() {
    [[ -n "$PID_MCP" ]] && kill "$PID_MCP" 2>/dev/null || true
    rm -f -- "$FICHERO_TOKEN"
    rm -rf -- "$DIRECTORIO_HUMO"
    sshd_local parar
    rm -rf -- "$TMPDIR_HUMO"
}
trap parar EXIT
PUERTO_SSH="$(sshd_local iniciar)"
# Como en humo-stdio.sh: el sshd del humo, confinado, y una configuración de ssh propia en todas las llamadas al binario.
[[ -f "$ESTADO/confinado" ]] || { echo "FALLO: el sshd del humo no está confinado ($ESTADO/confinado no existe)" >&2; exit 1; }
CONFIG_SSH="$ESTADO/config_humo"
printf 'Host ns-humo-alias\n  HostName 127.0.0.1\n  Port %s\n  User %s\n' "$PUERTO_SSH" "$USER" > "$CONFIG_SSH"

arrancar() {
    NATIVE_SSH_DIRECTORIO_SSH="$ESTADO" NATIVE_SSH_CONFIG_SSH="$CONFIG_SSH" NATIVE_SSH_IDENTIDADES="$ESTADO/cliente_ed25519" NATIVE_SSH_TOKEN_HTTP_FICHERO="$FICHERO_TOKEN" \
        "$BINARIO" "$1" --puerto "$PUERTO_HTTP" 2>"$ESTADO/mcp-http.log" &
    PID_MCP=$!
    for _ in $(seq 1 50); do
        (exec 3<>"/dev/tcp/127.0.0.1/$PUERTO_HTTP") 2>/dev/null && return 0
        sleep 0.1
    done
    echo "El servidor HTTP no arrancó:" >&2
    cat "$ESTADO/mcp-http.log" >&2
    return 1
}

# Direcciones locales en escucha en el puerto (columna 4 de ss).
escuchas() { ss -Hltn "sport = :$PUERTO_HTTP" | awk '{print $4}' | LC_ALL=C sort | tr '\n' ' '; }

# Para el servidor con SIGTERM (el anfitrión de ASP.NET Core se para en orden) y exige que termine con 0: otro código, o la
# muerte por una señal (128 + n), es un fallo aunque todas las respuestas fueran buenas.
detener() {
    local codigo=0
    kill -TERM "$PID_MCP"
    wait "$PID_MCP" || codigo=$?
    PID_MCP=""
    [[ $codigo == 0 ]] || { echo "FALLO: el servidor HTTP no terminó limpio al pararlo con SIGTERM (código $codigo)" >&2; cat "$ESTADO/mcp-http.log" >&2; exit 1; }
}

# Sin token no arranca (sale con 2 y lo dice) y no abre el puerto; con el fichero legible por otros, tampoco.
set +e
env -u NATIVE_SSH_TOKEN_HTTP -u NATIVE_SSH_TOKEN_HTTP_FICHERO NATIVE_SSH_DIRECTORIO_SSH="$ESTADO" NATIVE_SSH_CONFIG_SSH="$CONFIG_SSH" "$BINARIO" --http --puerto "$PUERTO_HTTP" 2>"$ESTADO/mcp-http.log"
CODIGO=$?
chmod 644 "$FICHERO_TOKEN"
env -u NATIVE_SSH_TOKEN_HTTP NATIVE_SSH_TOKEN_HTTP_FICHERO="$FICHERO_TOKEN" NATIVE_SSH_DIRECTORIO_SSH="$ESTADO" NATIVE_SSH_CONFIG_SSH="$CONFIG_SSH" "$BINARIO" --http --puerto "$PUERTO_HTTP" 2>"$ESTADO/mcp-http-0644.log"
CODIGO_0644=$?
chmod 600 "$FICHERO_TOKEN"
set -e
[[ $CODIGO == 2 ]] && grep -q "NATIVE_SSH_TOKEN_HTTP" "$ESTADO/mcp-http.log" || { echo "FALLO: sin token: código $CODIGO" >&2; cat "$ESTADO/mcp-http.log" >&2; exit 1; }
[[ $CODIGO_0644 == 2 ]] && grep -q "0644" "$ESTADO/mcp-http-0644.log" || { echo "FALLO: fichero 0644: código $CODIGO_0644" >&2; cat "$ESTADO/mcp-http-0644.log" >&2; exit 1; }
[[ -z "$(escuchas)" ]] || { echo "FALLO: sin token se abrió el puerto" >&2; exit 1; }
echo "ok - sin token (o con el fichero 0644) el modo HTTP no arranca y lo dice"

arrancar --http
DIRECCIONES="$(escuchas)"
[[ "$DIRECCIONES" == "127.0.0.1:$PUERTO_HTTP [::1]:$PUERTO_HTTP " ]] || { echo "FALLO: --http escucha en: $DIRECCIONES" >&2; exit 1; }
echo "ok - --http solo en loopback ($DIRECCIONES)"

python3 - "http://127.0.0.1:$PUERTO_HTTP/mcp" "$USER@127.0.0.1:$PUERTO_SSH" "$TOKEN" "$DIRECTORIO_HUMO" "$RAIZ/pruebas/guarda_sudo.py" <<'PY'
import importlib.util, json, sys, urllib.error, urllib.request

# Sin __pycache__ junto a pruebas/guarda_sudo.py (el humo la importa: dejaría ficheros en el árbol).
sys.dont_write_bytecode = True

url, destino, token, directorio = sys.argv[1], sys.argv[2], sys.argv[3], sys.argv[4]
_especificacion = importlib.util.spec_from_file_location("guarda_sudo", sys.argv[5])
guarda_sudo = importlib.util.module_from_spec(_especificacion)
_especificacion.loader.exec_module(guarda_sudo)
sesion = None
siguiente_id = 0

# El binario de este humo corre contra un shell de esta máquina: además del confinamiento del sshd, ningún mensaje pide un
# programa privilegiado (pruebas/guarda_sudo.py). Si alguien lo añade, el humo falla antes de enviarlo.
def exigir_sin_sudo(texto):
    guarda_sudo.exigir(texto)

def enviar(metodo, parametros=None, notificacion=False):
    global sesion, siguiente_id
    mensaje = {"jsonrpc": "2.0", "method": metodo}
    if parametros is not None:
        mensaje["params"] = parametros
    if not notificacion:
        siguiente_id += 1
        mensaje["id"] = siguiente_id
    cabeceras = {"Content-Type": "application/json", "Accept": "application/json, text/event-stream", "Authorization": "Bearer " + token}
    if sesion:
        cabeceras["Mcp-Session-Id"] = sesion
    exigir_sin_sudo(json.dumps(mensaje))
    peticion = urllib.request.Request(url, json.dumps(mensaje).encode(), cabeceras, method="POST")
    with urllib.request.urlopen(peticion, timeout=60) as respuesta:
        sesion = respuesta.headers.get("Mcp-Session-Id") or sesion
        cuerpo = respuesta.read().decode()
    if notificacion:
        return None
    # Streamable HTTP: JSON directo o eventos SSE con líneas 'data:'.
    for linea in cuerpo.splitlines():
        texto = linea[5:].strip() if linea.startswith("data:") else linea.strip()
        if texto.startswith("{"):
            datos = json.loads(texto)
            if datos.get("id") == siguiente_id:
                return datos
    raise SystemExit("FALLO: sin respuesta para " + metodo + ": " + cuerpo)

def comprobar(condicion, mensaje):
    if not condicion:
        raise SystemExit("FALLO: " + mensaje)
    print("ok -", mensaje)

def rechazo(cabeceras):
    cuerpo = json.dumps({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {}}).encode()
    peticion = urllib.request.Request(url, cuerpo, dict({"Content-Type": "application/json", "Accept": "application/json, text/event-stream"}, **cabeceras), method="POST")
    try:
        urllib.request.urlopen(peticion, timeout=10)
        return None, ""
    except urllib.error.HTTPError as e:
        return e.code, e.read().decode()

codigo, texto = rechazo({})
comprobar(codigo == 401 and "Authorization: Bearer" in texto, f"sin token: HTTP {codigo} ({texto})")
codigo, texto = rechazo({"Authorization": "Bearer otro-token-cualquiera-123"})
comprobar(codigo == 401 and "no es el configurado" in texto, f"token incorrecto: HTTP {codigo} ({texto})")

inicio = enviar("initialize", {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "humo-http", "version": "1"}})
comprobar(inicio["result"]["serverInfo"]["name"] == "native_ssh", "initialize por HTTP")
enviar("notifications/initialized", notificacion=True)

# La guarda está en el camino de envío: un ping (no ejecuta nada en el binario) que nombra sudo se para antes de salir.
# Si llegara a enviarse, el envío no pasa por la guarda y el humo falla.
try:
    enviar("ping", {"comprobacion": "sudo -n true"})
except SystemExit as parada:
    if not str(parada).startswith("FALLO: el humo no puede pedir programas privilegiados"):
        raise
else:
    comprobar(False, "la guarda no paró un mensaje que nombra sudo: el envío no pasa por ella")
print("ok - la guarda para lo que nombra un programa privilegiado")

herramientas = sorted(h["name"] for h in enviar("tools/list")["result"]["tools"])
comprobar(len(herramientas) == 21 and herramientas == ["ssh_cancel", "ssh_disconnect", "ssh_download_file", "ssh_exec", "ssh_find", "ssh_guide", "ssh_info", "ssh_input", "ssh_list_dir", "ssh_logs", "ssh_output", "ssh_read_file", "ssh_replace_file_content", "ssh_reset_shell", "ssh_search", "ssh_set_cwd", "ssh_set_readonly", "ssh_stat", "ssh_status", "ssh_upload_file", "ssh_write_file"], f"tools/list por HTTP: {herramientas}")

resultado = enviar("tools/call", {"name": "ssh_guide", "arguments": {"tema": None}})["result"]
comprobar(not resultado.get("isError", False) and resultado["content"][0]["text"].startswith("Temas de ssh_guide"), f"ssh_guide por HTTP: {resultado}")

# Dos bloques de texto: el control (JSON en una sola línea, sin la salida) y la salida tal cual.
resultado = enviar("tools/call", {"name": "ssh_exec", "arguments": {"destino": destino, "comando": "printf 'hola-http\\n\"c\" \\\\\\n'"}})["result"]
bloques = resultado["content"]
datos = json.loads(bloques[0]["text"])
comprobar(len(bloques) == 2 and all(b["type"] == "text" for b in bloques) and "\n" not in bloques[0]["text"] and "salida" not in datos
          and datos["estado"] == "Completado" and bloques[1]["text"] == 'hola-http\n"c" \\\n', f"ssh_exec por HTTP en dos bloques: {bloques}")

resultado = enviar("tools/call", {"name": "ssh_stat", "arguments": {"destino": destino, "ruta": directorio}})["result"]
datos = json.loads(resultado["content"][0]["text"])
comprobar(not resultado.get("isError", False) and datos["existe"] and datos["ruta"] == directorio and datos["tipo"] == "directorio", "ssh_stat por HTTP (contrato por canal exec)")

try:
    peticion_evil = urllib.request.Request(url, b"{}", {"Content-Type": "application/json", "Host": "evil.example.com"}, method="POST")
    urllib.request.urlopen(peticion_evil, timeout=5)
    raise SystemExit("FALLO: Host evil.example.com no devolvió 400")
except urllib.error.HTTPError as e:
    comprobar(e.code == 400, "Host evil.example.com rechazado con HTTP 400")
PY
detener

arrancar --http-unsecure
DIRECCIONES="$(escuchas)"
[[ "$DIRECCIONES" == "*:$PUERTO_HTTP " || "$DIRECCIONES" == "[::]:$PUERTO_HTTP " || "$DIRECCIONES" == "0.0.0.0:$PUERTO_HTTP " ]] || { echo "FALLO: --http-unsecure escucha en: $DIRECCIONES" >&2; exit 1; }
grep -q "SIN cifrar" "$ESTADO/mcp-http.log" || { echo "FALLO: falta el aviso de --http-unsecure en stderr" >&2; exit 1; }
grep -q -- "$TOKEN" "$ESTADO"/mcp-http*.log && { echo "FALLO: el token aparece en los logs" >&2; exit 1; }
echo "ok - --http-unsecure en todas las interfaces ($DIRECCIONES) con aviso"
detener

echo "Humo HTTP correcto."
