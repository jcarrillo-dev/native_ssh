# Búsqueda: regex según el motor y montajes

## Escribe el patrón para el motor que hay

- La última línea de `ssh_search` dice el motor: `[motor: rg]`, `[motor: grep -P]` o `[motor: grep -E]`. Cada uno tiene su sintaxis de regex: ver [../data/motores-regex.md](../data/motores-regex.md).
- En la PRIMERA búsqueda de un servidor usa un patrón que valga en los tres (literal, `[0-9]`, `[[:space:]]`, alternativas con `|`). Cuando sepas el motor, puedes usar lo suyo.
- Con `[motor: grep -E]` NUNCA uses `\d`, `\w`, `\s`, lookaround ni cuantificadores perezosos: el efecto depende del grep del servidor y casi nunca es un error visible: con GNU grep, `\d` casa la letra «d», `.*?` se lee como `.*` y `(?=…)` casa sin el lookahead, todo con falsos positivos sin aviso; con busybox, `\d` casa dígitos y `(?=…)` da error. Usa las formas POSIX de [../data/motores-regex.md](../data/motores-regex.md).
- Para un texto con caracteres especiales (`.`, `(`, `[`, `$`…), escápalos con `\`.
- «No se encontraron coincidencias» con un aviso de que **pueden faltar** (directorios sin permiso) no es un «no está»: dilo así o busca más acotado.
- Si la respuesta dice `[N archivos casan con el patrón y pueden faltarles líneas: …]`, de esos archivos puede no haber salido todo lo que casa (llevan un byte NUL, cambiaron durante la búsqueda o el motor falló en ellos): léelos con `ssh_read_file`. NUNCA digas que en ellos no hay más.
- `[Puede haber archivos binarios que casan con el patrón y no se nombran: …]` no es un «no está», y con `otros archivos binarios` la lista de arriba no es entera: dilo así o repite con una `ruta` más estrecha o con `extension`.

## Contar y ver contexto

- Para **contar** (cuántos errores, en qué archivos) usa `ssh_search` con `contar=true`: da `ruta:N` de cada archivo y el total, sin las líneas y SIN tope (también más de 200). NUNCA `grep -c` ni `grep … | wc -l` por `ssh_exec`.
- Para **agrupar por tipo** (cuántos de cada error), lo que `contar` no hace, agrega EN EL SERVIDOR por `ssh_exec` y devuelve solo el resumen: `grep -o 'ERROR [A-Za-z]*' app.log | sort | uniq -c | sort -rn`, `awk`, `python3`. Es correcto: `awk` solo está prohibido para editar archivos.
- Para ver **las líneas de alrededor** de cada coincidencia: `contexto=N` (hasta 10) en la misma búsqueda, en lugar de un `ssh_read_file` por coincidencia. `maxResultados` sigue contando coincidencias.
- `maxPorArchivo` limita las coincidencias de cada archivo (por defecto, las de `maxResultados`): úsalo cuando un archivo ruidoso se come el tope de todos.

## `ssh_find` y los montajes

- Si la respuesta acaba en `[montajes_no_explorados: …]`, lo que buscas puede estar en uno de ellos: repite `ssh_find` con `ruta` = cada montaje que interese (de uno en uno).
- Con `ruta='/'` no se recorren `/proc`, `/sys`, `/dev` ni los demás sistemas virtuales; para buscar ahí, `ruta` dentro de ellos. En `/proc` y `/sys`, con un `profundidadMax` de 2 o 3: con el de por defecto agotan los 90 s sin dar nada, también desde una carpeta de dentro (`/sys/class`). `/proc/sys` va bien entero.
- `ssh_find` distingue mayúsculas y mira el nombre, no la ruta. Para lo demás (sin distinguir mayúsculas, por ruta, por fecha, dueño o permisos, o para actuar sobre lo encontrado) usa `find` por `ssh_exec`: ver [../data/find-por-ssh-exec.md](../data/find-por-ssh-exec.md).
- Para liberar disco: `ssh_find` con `tamanoMin` (p. ej. `'100M'`) da los más grandes primero.
- No hay herramienta equivalente a `ls -la` para un directorio entero: para los metadatos de todas sus entradas, `ls -l` por `ssh_exec`; para los de unas cuantas rutas (hasta 50), UN `ssh_stat` con `rutas` (una entrada por ruta, con su fecha de modificación; la que falla lleva `error` y las demás siguen); para los nombres, `ssh_list_dir` (`incluirArchivos=true`). Filtrar un listado con `ls … | grep` también avisa: para localizar por nombre, `ssh_find`.

## Recuento

- En el recuento (`contar=true`) y el contexto, una ruta con un salto de línea, comillas o que empiece por `[` sale entre comillas como una cadena JSON (`"./z:500\nq":2`): es un nombre, no dos líneas.
- `[Sin total: es un archivo binario…]` (una `ruta` que es un archivo binario, con el grep de GNU): casa, pero nadie ha contado sus líneas. NO es un cero ni un «no está».

Archivos con secretos (`.env`, credenciales, claves): tema `secretos` (`temas/secretos.md` o `ssh_guide(secretos)`).
