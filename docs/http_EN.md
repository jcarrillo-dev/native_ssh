# Startup modes and HTTP

[Español](http.md) · The tool descriptions, the errors and the skill of native_ssh are in Spanish, and are quoted here as they are.

## 5. Startup modes and HTTP transport

```bash
NativeSsh [--http | --http-unsecure] [--puerto N]
NativeSsh --version
```

| Mode | Listens on | Authentication | Log on startup |
|---|---|---|---|
| *(no arguments)* | stdio | — | — |
| `--http` | `127.0.0.1` and `[::1]` (`ListenLocalhost`), with a filter on the `Host` header | Mandatory token (`Authorization: Bearer <token>`) | `MCP escuchando en http://localhost:<puerto>/mcp (solo loopback, con token).` |
| `--http-unsecure` | All interfaces (`ListenAnyIP`) | Mandatory token, **unencrypted** | `--http-unsecure: MCP escuchando en todas las interfaces … SIN cifrar …` (level `Warning`) |

- **Version:** `--version`, as the only argument, prints `native_ssh 2.5.0` on stdout (the same name and version as `serverInfo` in the response to `initialize`) and exits with 0, without starting the server or reading its configuration. Together with other arguments it is a usage error (code 2).
- **Port:** `--puerto N` or `NATIVE_SSH_PUERTO_HTTP` (8722 by default; `--puerto` takes precedence). An empty variable is equivalent to an undefined one. An invalid port (`Puerto no válido: 'abc'.`), an unknown argument or `--http` together with `--http-unsecure` prevents startup with code 2, **also in stdio**. If the port is in use, the server exits with code 1 and, after the Kestrel trace in the log, `Error al iniciar el servidor HTTP en el puerto N: … address already in use.`
- **Only its own settings:** native_ssh listens on the port and the addresses in the table, and on nothing else. It doesn't read the ASP.NET configuration: neither an `appsettings.json` in the folder it is launched from nor the variables `ASPNETCORE_URLS`, `DOTNET_URLS` or `Kestrel__…`.
- **Environment variables:** the ones that count are those the server process has when it starts, and it has to be given them every time it is started: without `NATIVE_SSH_SOLO_LECTURA` it starts all the same, without a warning, and those servers accept writes. Those set in the client's registration have no effect over HTTP. `ssh_status` says which read-only list is set.
- **When upgrading:** the server keeps running the version it was started with until it is stopped and started again, even if the binary on disk is already another one. The client is restarted after it: a session that was already open keeps the tools of the previous version. The response to `initialize` says in `serverInfo` which one it is.
- **Token:** mandatory in both HTTP modes, from `NATIVE_SSH_TOKEN_HTTP` or from `NATIVE_SSH_TOKEN_HTTP_FICHERO` (never both), of at least 16 characters; without it, or with a file that doesn't meet the requirements, it doesn't start (code 2 and the reason on `stderr`). Each request (POST, the GET of the SSE stream, the DELETE) must have the exact `Authorization: Bearer <token>`; if not, `401` with `Unauthorized: falta la cabecera 'Authorization: Bearer <token>' …` or `Unauthorized: el token de la cabecera Authorization no es el configurado en el servidor.` The token is compared in constant time (by its SHA-256). Put it only in that header: in the address of the request (`/mcp?token=…`) it stays in the log, which at the default level records the whole address. If it is also written on an SSH server and the server returns it, it isn't masked (see [Known limitations](limitaciones_EN.md)). Rejections are recorded in the log at most 10 times per minute (a fixed window that starts with the first rejection after the previous one: at the change of window up to 20 in a row may come out); the omitted ones are counted in the next warning that is recorded.
- **`Host` filter (`--http`):** only `localhost`, `127.0.0.1` and `[::1]` are allowed; any other gets `400 Bad Request: Host no permitido.` before the token is looked at (against *DNS rebinding* from a browser).
- **Stateless:** the Streamable HTTP transport of the MCP SDK for C# 2.2.0 is used as is; the response to `initialize` has no `Mcp-Session-Id` header.
- **A single state for all clients:** all the HTTP clients share the same SSH sessions, and with them the shell of each target, its variables, its queue, its working directory (`ssh_set_cwd`), the `ssh_status` history and the connection quota: an `ssh_set_cwd` or an `export` from one client is seen by the others, and a long command from one holds up the queue of the others on that target.
- **Windows:** HTTP mode doesn't exist, wherever the token comes from (also with `NATIVE_SSH_TOKEN_HTTP`, which does work on macOS): `El modo HTTP solo está disponible en Linux y macOS: en Windows no arranca, venga el token de NATIVE_SSH_TOKEN_HTTP o de un fichero.` (code 2). It is a product decision, not a limit of the token: on Windows it isn't checked that the file is restricted to its owner, and HTTP mode isn't offered there in any form. On macOS, the token only with `NATIVE_SSH_TOKEN_HTTP`: `NATIVE_SSH_TOKEN_HTTP_FICHERO` is only for Linux.

> [!WARNING]
> `--http-unsecure` exposes on the network, over unencrypted HTTP, a service that executes commands on the configured servers: the token and everything sent (commands, files, `ssh_input` passwords) travel in the clear. Only for fully trusted networks or behind a reverse proxy with TLS.
