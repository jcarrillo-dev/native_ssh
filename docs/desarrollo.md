# Estándar de código

[English](desarrollo_EN.md)

## 11. Estándar de código y directrices de desarrollo

La solución comparte la configuración de `JCarrillo.AOT.Core` (.NET 10, C# 14, `Directory.Build.props` y `.editorconfig`):

- Tipado explícito (`var` deshabilitado), sin llaves en bloques de una sola sentencia, operador de rango en lugar de `Slice`, prefijos `Is`/`Has` en booleanos y sufijo `Enum` en los enumerados.
- Advertencias como errores y estilo comprobado al compilar (`EnforceCodeStyleInBuild`); comprobación estricta de vulnerabilidades de los paquetes NuGet (`NuGetAudit`).
- **Sin `System.Linq`** fuera de `native_ssh.Test` (y del proyecto que BenchmarkDotNet genera bajo `native_ssh.Benchmarks/bin/`): las colecciones usan `JCarrillo.AOT.Core` (`PooledListRef`, ValueLINQ). Se comprueba de dos formas: el analizador BannedApiAnalyzers (RS0030 como error) avisa en el editor, y la comprobación definitiva mira el **ensamblado compilado** (`msbuild/ComprobarSystemLinqEnIL.cs`, con System.Reflection.Metadata): cualquier referencia a un tipo de `System.Linq` o de un espacio de nombres bajo él, la escriba quien la escriba (también la que genera el compilador, como `[.. hashSet]` → `Enumerable.ToArray`), hace fallar el build con el método y, si hay PDB, el fichero y la línea. La tarea se compila en cada build en `obj/nslinq/` y corre en un proceso aparte; `dotnet clean` la borra. Necesita las `System.Reflection.Metadata.dll` y `System.Collections.Immutable.dll` de la carpeta `Sdks/Microsoft.NET.Sdk/tools/net472` del SDK: si faltan, el build falla.
- Código dependiente del sistema en ficheros `*.Linux.cs`, `*.Unix.cs` y `*.Windows.cs`, elegidos al compilar (`-p:NativeSshSistema=windows|unix|linux` para compilar en Linux lo de otro sistema; así fijado, la salida va a `bin/<sistema>/` y `obj/<sistema>/` y no pisa la de siempre).
- Fines de línea: los fuentes están en LF, también en Windows: así los saca git (`.gitattributes`), aunque el `.editorconfig` pida CRLF salvo en los `.sh`. Un literal de varias líneas lleva los saltos de su fuente: el que contenga bash va dentro de `PlantillaBash.Crear` o acaba en `.ReplaceLineEndings("\n")`. Lo comprueba `LiteralesDeVariasLineasTests`.
- Documentación: el español es la fuente, y cada `X.md` tiene su traducción en `X_EN.md`, línea a línea. Se cambian las dos en el mismo commit; `python3 pruebas/documentos_en.py` dice qué líneas ya no casan en títulos, viñetas, tablas, código, cifras, negritas o enlaces; si no tienen el mismo número de líneas, solo dice cuántas tiene cada uno. Un cambio que solo toca palabras no lo ve: ese hay que mirarlo. Lo que lee el modelo (instrucciones, descripciones, errores, `ssh_guide`) y la skill, solo en español.

### Advertencia sobre formateo automático (`IDE0010` / `IDE0072`)

No deben aplicarse correcciones automáticas globales de `dotnet format` para `IDE0010` o `IDE0072`: rellenan los `switch` exhaustivos con ramas vacías (`case X: break;`) o `NotImplementedException` antes del caso por defecto, y cambian el comportamiento de la máquina de estados.
