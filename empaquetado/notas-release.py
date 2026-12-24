"""Escribe las notas de una Release de native_ssh a partir de los estados del humo (humo/*.json) y del CHANGELOG.

Uso: python3 empaquetado/notas-release.py --version X.Y.Z --humo DIR --repo DUEÑO/REPO > notas.md
"""
import argparse
import glob
import json
import os
import re

ORDEN = {"normal": 0, "v3": 1, "v4": 2}
CHANGELOG = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "CHANGELOG.md")


def al_actualizar(version):
    """El título y los puntos del apartado «Al actualizar…» de esa versión del CHANGELOG, o None si no lo tiene."""
    with open(CHANGELOG, encoding="utf-8") as f:
        texto = f.read()
    seccion = re.search(rf"^## \[{re.escape(version)}\].*?(?=^## |\Z)", texto, re.M | re.S)
    if seccion is None:
        raise SystemExit(f"el CHANGELOG no tiene la versión {version}")
    apartado = re.search(r"^### (Al actualizar[^\n]*)\n.*?(^- .*?)(?=^### |\Z)", seccion[0], re.M | re.S)
    return None if apartado is None else (apartado[1], apartado[2].strip())


def main():
    p = argparse.ArgumentParser()
    p.add_argument("--version", required=True)
    p.add_argument("--humo", required=True)
    p.add_argument("--repo", required=True)
    a = p.parse_args()

    estados = []
    for ruta in glob.glob(os.path.join(a.humo, "*.json")):
        with open(ruta, encoding="utf-8") as f:
            e = json.load(f)
        e["sistema"] = os.path.basename(ruta).split("-", 1)[0]
        estados.append(e)
    estados.sort(key=lambda e: (e["sistema"], ORDEN.get(e["variante"], 9)))
    if not estados:
        raise SystemExit("no hay estados de humo")
    apartado = al_actualizar(a.version)

    v = a.version
    print(f"native_ssh {v}: servidor MCP para trabajar en servidores Linux por SSH (Native AOT, un único binario).")
    print()
    cambios = f"https://github.com/{a.repo}/blob/v{v}/CHANGELOG.md"
    print(f"Todos los cambios, y los [fallos conocidos]({cambios}#fallos-conocidos) con su rodeo, en el [CHANGELOG]({cambios}).")
    print()
    print(f"In English: [README](https://github.com/{a.repo}/blob/v{v}/README_EN.md) and "
          f"[changelog](https://github.com/{a.repo}/blob/v{v}/CHANGELOG_EN.md), with what can stop working when upgrading and the known issues. "
          f"How to verify the download, also on Windows, is in the [README](https://github.com/{a.repo}/blob/v{v}/README_EN.md#downloads). "
          "The notes below are in Spanish.")
    print()
    if apartado is not None:
        print(f"## {apartado[0]}")
        print()
        print("Lo principal que puede dejar de funcionar o cambiar de sentido:")
        print()
        print(apartado[1])
        print()
    print("## Paquetes")
    print()
    print("| Sistema | Normal (x86-64 base) | x86-64-v3 | x86-64-v4 |")
    print("|---|---|---|---|")
    print(f"| Linux x64 (glibc 2.34 o posterior) | `native_ssh-{v}-linux-x64.tar.gz` | `native_ssh-{v}-linux-x64-v3.tar.gz` | `native_ssh-{v}-linux-x64-v4.tar.gz` |")
    print(f"| Windows x64 | `native_ssh-{v}-win-x64.zip` | `native_ssh-{v}-win-x64-v3.zip` | `native_ssh-{v}-win-x64-v4.zip` |")
    print()
    print("Ante la duda, el normal. Un `-v3` o `-v4` en una CPU sin sus instrucciones no arranca y dice "
          "«The required instruction sets are not supported by the current CPU.». Cada paquete lleva el binario, la skill "
          "`skill-native-ssh/`, un README (en español y en inglés) con la instalación y el registro en el cliente MCP, `LICENSE` y "
          "`THIRD-PARTY-NOTICES.md`. No hay paquete de macOS.")
    print()
    print("## Humo de esta Release")
    print()
    print("Cada binario se ha comprobado en el runner de GitHub con `--version`, `initialize` y `tools/list`, sin conectar "
          "a ningún servidor. La suite completa se pasa en local antes de etiquetar.")
    print()
    print("| Sistema | Variante | Resultado |")
    print("|---|---|---|")
    no_ejecutados = []
    for e in estados:
        if e["resultado"] == "ejecutado":
            texto = f"correcto ({e['herramientas']} herramientas)"
        else:
            texto = f"**compilado pero no ejecutado**: {e.get('motivo', 'la CPU del runner no tiene sus instrucciones')}"
            no_ejecutados.append(e)
        print(f"| {e['sistema']} | {e['variante']} | {texto} |")
    if no_ejecutados:
        print()
        print("Las variantes «no ejecutadas» se compilaron igual que las demás, pero la CPU del runner no tenía sus "
              "instrucciones: se comprobó solo que abortan con el mensaje esperado.")
    print()
    print("## Verificar la descarga")
    print()
    print("```bash")
    print("sha256sum -c SHA256SUMS --ignore-missing")
    print(f"gh attestation verify native_ssh-{v}-linux-x64.tar.gz --repo {a.repo}")
    print("```")
    print()
    print("En Windows el hash se mira con otra orden, y `gh` pide haber iniciado sesión: ver «Verificar la descarga» en el "
          f"[README](https://github.com/{a.repo}/blob/v{v}/README.md#descargas).")
    if os.path.exists(os.path.join(os.path.dirname(CHANGELOG), "allowed_signers")):
        print()
        print("`SHA256SUMS.sig`, que el autor sube después de publicar, es su firma de `SHA256SUMS`; el README dice cómo comprobarla.")
    print()
    print("## Compilación reproducible")
    print()
    print("**Linux: sí.** Los binarios de Linux se compilan con `ContinuousIntegrationBuild` (rutas del código fuente "
          "normalizadas) en un contenedor Debian 12 fijado por digest, con el SDK fijado por sha512 y los paquetes de NuGet "
          "fijados por `packages.lock.json`: recompilados desde esta etiqueta salen idénticos byte a byte, sea cual sea la "
          "carpeta donde se compilen. `empaquetado/reproducir-linux.sh` lo hace con podman o docker y compara cada binario "
          "con el del paquete:")
    print()
    print("```bash")
    print(f"git clone --recurse-submodules --branch v{v} https://github.com/{a.repo}.git native_ssh-{v}")
    print(f"cd native_ssh-{v}")
    print(f"bash empaquetado/reproducir-linux.sh ../native_ssh-{v}-linux-x64.tar.gz")
    print("```")
    print()
    print("El clon tiene que venir de GitHub (la URL del submódulo entra en el binario por SourceLink). Los paquetes de "
          "Debian se instalan con `apt-get update`, como en el workflow: si Debian 12 publica otra versión de clang, "
          "binutils o libc6-dev después de esta Release, el binario puede cambiar; el registro del trabajo «Linux x64» "
          "dice las versiones usadas.")
    print()
    print("**Windows: no comprobado.** Los binarios de Windows se compilan con la misma configuración en `windows-latest`, "
          "pero no se ha comprobado que una recompilación salga idéntica.")


if __name__ == "__main__":
    main()
