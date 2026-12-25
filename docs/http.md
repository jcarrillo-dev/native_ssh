# Modos de arranque y HTTP

[English](http_EN.md)

## 5. Modos de arranque y transporte HTTP

```bash
NativeSsh [--http | --http-unsecure] [--puerto N]
NativeSsh --version
```

| Modo | Escucha | Autenticación | Log al arrancar |
|---|---|---|---|
| *(sin argumentos)* | stdio | — | — |
| `--http` | `127.0.0.1` y `[::1]` (`ListenLocalhost`), con filtro de la cabecera `Host` | Token obligatorio (`Authorization: Bearer <token>`) | `MCP escuchando en http://localhost:<puerto>/mcp (solo loopback, con token).` |
| `--http-unsecure` | Todas las interfaces (`ListenAnyIP`) | Token obligatorio, **sin cifrar** | `--http-unsecure: MCP escuchando en todas las interfaces … SIN cifrar …` (nivel `Warning`) |

- **Versión:** `--version`, como único argumento, imprime en stdout `native_ssh 2.5.0` (el mismo nombre y versión que `serverInfo` en la respuesta a `initialize`) y sale con 0, sin arrancar el servidor ni leer su configuración. Junto a otros argumentos es un error de uso (código 2).
- **Puerto:** `--puerto N` o `NATIVE_SSH_PUERTO_HTTP` (por defecto 8722; `--puerto` manda). Una variable vacía equivale a no definida. Un puerto no válido (`Puerto no válido: 'abc'.`), un argumento desconocido o `--http` junto con `--http-unsecure` impiden arrancar con código 2, **también en stdio**. Si el puerto está ocupado, el servidor sale con código 1 y, tras la traza de Kestrel en el log, `Error al iniciar el servidor HTTP en el puerto N: … address already in use.`
- **Solo sus propios ajustes:** native_ssh escucha en el puerto y las direcciones de la tabla, y en nada más. No lee la configuración de ASP.NET: ni un `appsettings.json` de la carpeta desde la que se lanza ni las variables `ASPNETCORE_URLS`, `DOTNET_URLS` o `Kestrel__…`.
- **Variables de entorno:** valen las que tiene el proceso del servidor al arrancar, y hay que dárselas cada vez que se arranca: sin `NATIVE_SSH_SOLO_LECTURA` arranca igual, sin avisar, y esos servidores admiten escrituras. Las que se ponen en el registro del cliente no tienen efecto en HTTP. `ssh_status` dice qué lista de solo lectura está puesta.
- **Al actualizar:** el servidor sigue con la versión con la que arrancó hasta que se para y se arranca de nuevo, aunque el binario del disco ya sea otro. El cliente se reinicia después que él: una sesión que ya estaba abierta sigue con las herramientas de la versión anterior. La respuesta a `initialize` dice en `serverInfo` cuál es.
- **Token:** obligatorio en los dos modos HTTP, de `NATIVE_SSH_TOKEN_HTTP` o de `NATIVE_SSH_TOKEN_HTTP_FICHERO` (nunca las dos), de al menos 16 caracteres; sin él, o con un fichero que no cumple los requisitos, no arranca (código 2 y el motivo en `stderr`). Cada petición (POST, el GET del flujo SSE, el DELETE) debe llevar `Authorization: Bearer <token>` exacto; si no, `401` con `Unauthorized: falta la cabecera 'Authorization: Bearer <token>' …` o `Unauthorized: el token de la cabecera Authorization no es el configurado en el servidor.` El token se compara en tiempo constante (por su SHA-256). Ponlo solo en esa cabecera: en la dirección de la petición (`/mcp?token=…`) queda en el log, que con el nivel por defecto la anota entera. Si está escrito también en un servidor SSH y este lo devuelve, no se tapa (ver [Limitaciones conocidas](limitaciones.md)). Los rechazos se anotan en el log como mucho 10 veces por minuto (ventana fija que empieza con el primer rechazo tras la anterior: en el cambio de ventana pueden salir hasta 20 seguidos); los omitidos se cuentan en el siguiente aviso que se anote.
- **Filtro de `Host` (`--http`):** solo se admiten `localhost`, `127.0.0.1` y `[::1]`; cualquier otro recibe `400 Bad Request: Host no permitido.` antes de mirar el token (frente a un *DNS rebinding* desde un navegador).
- **Sin estado:** se usa el transporte Streamable HTTP del SDK de MCP para C# 2.2.0 tal cual; la respuesta a `initialize` no lleva cabecera `Mcp-Session-Id`.
- **Un solo estado para todos los clientes:** todos los clientes HTTP comparten las mismas sesiones SSH, y con ellas el shell de cada destino, sus variables, su cola, su directorio de trabajo (`ssh_set_cwd`), el historial de `ssh_status` y el cupo de conexiones: un `ssh_set_cwd` o un `export` de un cliente lo ven los demás, y un comando largo de uno retiene la cola de los otros en ese destino.
- **Windows:** el modo HTTP no existe, venga el token de donde venga (también con `NATIVE_SSH_TOKEN_HTTP`, que en macOS sí vale): `El modo HTTP solo está disponible en Linux y macOS: en Windows no arranca, venga el token de NATIVE_SSH_TOKEN_HTTP o de un fichero.` (código 2). Es una decisión del producto, no un límite del token: en Windows no se comprueba que el fichero sea solo de su dueño, y el modo HTTP no se ofrece allí en ninguna de sus formas. En macOS, el token solo con `NATIVE_SSH_TOKEN_HTTP`: `NATIVE_SSH_TOKEN_HTTP_FICHERO` es solo de Linux.

> [!WARNING]
> `--http-unsecure` expone en la red, por HTTP sin cifrar, un servicio que ejecuta comandos en los servidores configurados: el token y todo lo enviado (comandos, archivos, contraseñas de `ssh_input`) viajan en claro. Solo para redes de total confianza o detrás de un proxy inverso con TLS.
