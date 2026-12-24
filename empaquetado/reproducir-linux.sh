#!/usr/bin/env bash
# Recompila los binarios de Linux de una Release como el workflow y los compara con los de sus paquetes.
# Uso, en la raíz de un clon de GitHub en la etiqueta de la Release (con el submódulo):
#   git clone --recurse-submodules --branch vX.Y.Z https://github.com/jcarrillo-dev/native_ssh.git && cd native_ssh
#   bash empaquetado/reproducir-linux.sh native_ssh-X.Y.Z-linux-x64.tar.gz [native_ssh-X.Y.Z-linux-x64-v3.tar.gz ...]
# Lanza con podman (o docker) el mismo contenedor Debian 12 que .github/workflows/release.yml (digest y sha512 del SDK
# leídos del workflow), instala los mismos paquetes y el mismo SDK, y compila con NativeSshCompilacionReproducible=true
# (ver Directory.Build.props) las variantes de los paquetes dados, en reproducido/. Sale con 0 si cada binario es idéntico
# byte a byte al del paquete. El clon tiene que venir de GitHub: la URL del submódulo en .git/config entra en el SourceLink
# y con ella en el binario. Los paquetes de Debian se instalan con apt-get update como en el workflow: si Debian 12 ha
# publicado otra versión de clang, binutils o libc6-dev desde la Release, el binario puede cambiar (el workflow y este
# script escriben las versiones usadas).
set -euo pipefail

if [ "${1:-}" = "--dentro" ]; then
  shift
  [ -f /run/.containerenv ] || [ -f /.dockerenv ] || { echo "--dentro solo se usa dentro del contenedor" >&2; exit 2; }
  apt-get update -qq
  DEBIAN_FRONTEND=noninteractive apt-get install -y -qq --no-install-recommends \
    clang zlib1g-dev git ca-certificates libicu72 binutils curl python3 >/dev/null
  git config --global --add safe.directory '*'
  DOTNET_DESTINO=/opt/dotnet bash empaquetado/instalar-sdk-linux.sh
  export PATH="/opt/dotnet:$PATH" DOTNET_ROOT=/opt/dotnet DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
  NativeSshCompilacionReproducible=true bash empaquetado/publicar-linux.sh reproducido "$@"
  exit 0
fi

[ $# -gt 0 ] || { echo "uso: reproducir-linux.sh <paquete-linux.tar.gz> [...]" >&2; exit 2; }
[ -f .github/workflows/release.yml ] && [ -f externo/SSH.NET/version.json ] || {
  echo "ejecútalo en la raíz del clon, con el submódulo inicializado" >&2; exit 2; }
motor="$(command -v podman || command -v docker || true)"
[ -n "$motor" ] || { echo "hace falta podman o docker" >&2; exit 2; }

flujo=.github/workflows/release.yml
imagen="$(grep -o 'docker.io/library/debian@sha256:[0-9a-f]*' "$flujo" | head -n 1)"
sdk_version="$(sed -n 's/^  SDK_VERSION: "\(.*\)"/\1/p' "$flujo")"
sdk_sha512="$(grep -m1 -o 'SDK_SHA512: [0-9a-f]*' "$flujo" | cut -d' ' -f2)"
[ -n "$imagen" ] && [ -n "$sdk_version" ] && [ -n "$sdk_sha512" ] || { echo "no se pudo leer el workflow" >&2; exit 1; }

# Variante de cada paquete por su nombre: …-linux-x64.tar.gz normal, …-linux-x64-v3.tar.gz v3, …-v4.tar.gz v4.
declare -A paquetes=()
for p in "$@"; do
  case "$(basename "$p")" in
    *-linux-x64.tar.gz) v=normal ;;
    *-linux-x64-v3.tar.gz) v=v3 ;;
    *-linux-x64-v4.tar.gz) v=v4 ;;
    *) echo "no es un paquete de Linux de una Release: $p" >&2; exit 2 ;;
  esac
  [ -f "$p" ] || { echo "no existe: $p" >&2; exit 2; }
  paquetes[$v]="$(cd "$(dirname "$p")" && pwd)/$(basename "$p")"
done

"$motor" run --rm -v "$PWD:/src" -w /src -e SDK_VERSION="$sdk_version" -e SDK_SHA512="$sdk_sha512" "$imagen" \
  bash empaquetado/reproducir-linux.sh --dentro "${!paquetes[@]}"

estado=0
for v in "${!paquetes[@]}"; do
  esperado="$(tar -xzOf "${paquetes[$v]}" --wildcards '*/NativeSsh' | sha256sum | cut -d' ' -f1)"
  obtenido="$(sha256sum "reproducido/$v/NativeSsh" | cut -d' ' -f1)"
  if [ "$esperado" = "$obtenido" ]; then
    echo "$v: idéntico ($obtenido)"
  else
    echo "$v: DISTINTO: paquete $esperado, recompilado $obtenido"
    estado=1
  fi
done
exit $estado
