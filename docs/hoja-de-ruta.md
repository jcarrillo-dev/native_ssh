# Hoja de ruta

[English](hoja-de-ruta_EN.md)

## 13. Líneas de optimización pendientes

- **Transferencias por sftp con latencia.** Medido (una ejecución por configuración, 64 MiB, contenedor Debian con 50 ms de ida y vuelta añadidos con netem, 3 canales, trozos de 8 MiB): bajada 19,7 MiB/s y subida 19,8 MiB/s por sftp; 26,3 y 21,0 MiB/s por la vía exec; sin latencia, del orden de 180–250 MiB/s al bajar y 60–90 MiB/s al subir (la subida incluye el sha256 del archivo local, dos sha256 en el servidor y la colocación por el shell). Con 1 canal y trozos de 4 MiB, la bajada sftp a 50 ms se quedaba en 6,6 MiB/s: cada trozo abría el archivo y arrancaba la lectura adelantada de `SftpFileStream`. **Hecho:** cada trozo se lee ahora con `SftpClient.ReadFile`, con sus lecturas en vuelo desde el principio, hasta 100 (medido contra un servidor a 36 ms: de 296 a 376 Mbps, frente a 402 de OpenSSH); las medidas a 50 ms de este párrafo no se han repetido. Con estas mediciones se fijaron 3 canales y trozos de 8 MiB (a 50 ms, 3 canales superan a 2 y a 1 en todas las combinaciones, y pasar de 4 a 8 MiB sube hasta un 32 %; de 8 a 16 MiB, como mucho un 18 %, con el doble de reenvío al reanudar).

- **Asignaciones por comando:** la `Peticion`, su `TaskCompletionSource`, los `CancellationTokenSource` y el `string` de cada página de salida.
- **AOT frente a JIT:** sin PGO dinámico, algunos caminos (`LimpiarAnsi`) son algo más lentos en Native AOT (ver la tabla de benchmarks).

## 14. Hoja de ruta

Son planes, no compromisos: el orden y el contenido pueden cambiar.

**v2.5 (publicada; el detalle, en el CHANGELOG)**
- Transferencia de ficheros (`ssh_upload_file` y `ssh_download_file`) por SFTP o, en servidores mínimos sin SFTP, por canales `exec`, con reanudación por trozos, progreso y bandejas locales.
- `ssh_logs`, para consultar journalctl, pm2, docker y podman (podman, no en destinos de solo lectura), y `ssh_info`.
- Los secretos de `ssh_input` se tapan en lo que devuelve el servidor, con copias en memoria solo en los casos medidos de `seguridad.md` («Secretos en memoria»).
- Escrituras grandes por canales aparte, hasta 64 MiB por mensaje.
- Mejoras de `ssh_search`, `ssh_stat` y el detector de antipatrones.
- Solo lectura activable por el propio cliente.
- `ssh_guide`, con los temas de la skill dentro del binario, para los clientes sin la skill.
- `ssh_replace_file_content` edita archivos con saltos CRLF y LF mezclados (`saltos`).

**v3: transporte detrás de una abstracción, libssh y macOS.** El transporte SSH y las demás fronteras de entrada y salida pasan detrás de una abstracción, para que las pruebas cubran sin servidor la cola, las transferencias, las lecturas y los fallos de red en cada sistema. Detrás, libssh en lugar de SSH.NET, con lo que más se echa en falta: ssh-agent (y Pageant en Windows), ProxyJump y certificados. Y soporte experimental para macOS (Apple Silicon e Intel): no se tiene Mac, así que el binario se compilará y probará en el CI de GitHub, y los informes de quien lo use serán bien recibidos.

No se sustituye SSH.NET porque no guste, al contrario: gracias a SSH.NET, native_ssh pudo existir sin escribir un cliente SSH desde cero. Mientras native_ssh lo use (hasta la v3), las correcciones y mejoras que se hagan en su fork, sobre todo las de seguridad, se propondrán a SSH.NET, para que entren en el paquete oficial. Con libssh se hará lo mismo.

**v3.5: cliente SSH y SFTP propio, mínimo, en sustitución de libssh, por etapas.** Native AOT, solo con lo que usa native_ssh (y ampliable cuando haga falta), criptografía de bibliotecas contrastadas, asignaciones mínimas y secretos borrados de memoria. Se sustituye de arriba abajo, detrás de la misma abstracción: primero SFTP, que viaja dentro de un canal, y después el núcleo SSH (transporte, intercambio de claves, autenticación y canales), cuando pase la misma suite. Un cliente reducido es más fácil de auditar, de parchear ante un problema de seguridad y de ampliar con lo que necesite. Para quien usa native_ssh no cambia nada.

**v4: Windows como servidor destino, con Git Bash** como shell de OpenSSH (ConPTY, rutas, límites de la línea de órdenes). cmd y PowerShell como shell del servidor seguirán sin soporte, porque native_ssh está pensado para bash. Va después de la v3.5 porque esas particularidades son más fáciles de manejar con un cliente propio.

**v5 (a futuro): nuevas arquitecturas (ARM64; musl si se pide).** No hay hardware ARM para probar, así que el desarrollo será emulado (QEMU), y cada prueba llevará mucho tiempo; la validación final se hará en hardware ARM real (runners de GitHub). Por eso es un objetivo a largo plazo, sin fecha.
