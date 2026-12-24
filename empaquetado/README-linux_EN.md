# native_ssh @VERSION@ for Linux x64 (@VARIANTE@)

[Español](README-linux.md) · The tool descriptions, the errors and the skill of native_ssh are in Spanish, and are quoted here as they are.

native_ssh is an MCP server that gives an MCP client @HERRAMIENTAS@ tools for working on Linux servers over SSH: one persistent shell per server (`ssh_exec`, with its variables and the `ssh_set_cwd` directory kept between commands), reading and searching files through separate channels, without going through the shell, writing and editing files, copying files between the local machine and the server, service logs and session control. It is a single native binary, with no .NET dependencies.

This README explains how to install and configure it. It is written so that whoever configures the MCP client, be it a person or the model itself, can follow it step by step.

## Version

This package is **version @VERSION@**. To check it, once it is installed (see "Installation"):

```bash
~/.local/share/native_ssh/NativeSsh --version
```

It prints `native_ssh @VERSION@` and ends with code 0, without starting the server (it is the same name and version that `serverInfo` gives to the MCP client).

## Package contents

| Path | What it is |
|---|---|
| `NativeSsh` | The MCP server (Linux x64 binary, @NIVEL@). |
| `skill-native-ssh/` | Skill with the guidelines for combining the tools (large outputs, parallelism, rejections). See "Installing the skill". |
| `README_EN.md` | This file (in Spanish, `README.md`). |
| `LICENSE`, `THIRD-PARTY-NOTICES.md` | native_ssh's license (MIT) and notices of the third-party libraries included in the binary. |

## Which package to choose

There are three Linux packages with the same program; only the CPU instruction set it was compiled for changes:

- **`native_ssh-@VERSION@-linux-x64.tar.gz`**: default level (base x86-64). It works on any x64 CPU and in any virtual machine. It is the fallback.
- **`native_ssh-@VERSION@-linux-x64-v3.tar.gz`**: compiled for x86-64-v3 (AVX2, BMI1, BMI2, FMA, LZCNT, MOVBE, F16C): Intel from Haswell (2013) on, AMD from Excavator on and every Zen. It doesn't start on older CPUs or in virtual machines with a generic CPU (e.g. `qemu64`).
- **`native_ssh-@VERSION@-linux-x64-v4.tar.gz`**: compiled for x86-64-v4 (what v3 has plus AVX-512 F, BW, CD, DQ and VL): AMD from Zen 4 on and Intel with AVX-512 (Xeon from Skylake-SP on, Ice Lake, Tiger Lake, Rocket Lake…; not the 12th to 14th generation Core CPUs, which have it disabled).

The gain from v3 and v4 is small: native_ssh spends almost all its time waiting for the network. When in doubt, the default-level one.

To find out which levels the CPU supports (glibc 2.33 or later):

```bash
/lib64/ld-linux-x86-64.so.2 --help | grep -E 'x86-64-v[34]'
```

If it says `x86-64-v4 (supported, searched)`, the `-v4` one will do; if only `x86-64-v3 (supported, searched)`, the `-v3` one. If neither comes out as `supported`, use the default-level one.

**If the `-v3` or the `-v4` one doesn't start:** the process ends as soon as it begins (code 134, signal SIGABRT) and writes to its error output:

```
The required instruction sets are not supported by the current CPU.
```

In the MCP client, all you see is that the server doesn't connect or closes on startup. It is enough to replace it with the binary of a lower level (the `-v3` one or the one in the package `native_ssh-@VERSION@-linux-x64.tar.gz`), with the same configuration.

### Building for your CPU

From the source code ([Building](https://github.com/jcarrillo-dev/native_ssh/blob/v@VERSION@/docs/compilacion_EN.md), in the repository) it can be compiled for the exact instructions of the CPU of the machine that compiles it:

```bash
dotnet publish native_ssh/native_ssh.csproj -c Release -r linux-x64 -p:IlcInstructionSet=native -o artefactos
```

**That binary only works on that CPU or on another one that has all its instructions**; on any other it aborts on startup with "The required instruction sets are not supported by the current CPU.". Don't distribute it to other machines: that is what the normal, `-v3` and `-v4` packages are for.

## Requirements of the machine where native_ssh runs

- Linux x86-64 with **glibc 2.34 or later** (e.g. Debian 12, Ubuntu 22.04, Fedora 35, RHEL 9 or newer). It doesn't work on distributions with musl (Alpine).
- **OpenSSL** (`libssl.so.3`, or `libssl.so.1.1`): without it, the process closes on the first connection with `No usable version of libssl was found`. It comes installed on almost all distributions; in a minimal image, install `libssl3` (Debian/Ubuntu) or `openssl-libs` (Fedora/RHEL).
- **Optional, the OpenSSH `ssh` client** (`openssh-client` on Debian and Ubuntu, `openssh-clients` on Fedora and RHEL): if it is in the `PATH`, native_ssh resolves each target with `ssh -G`, so the aliases in `~/.ssh/config` can be used (`HostName`, `User`, `Port`, `IdentityFile`). It is also what saves the key of a new server (see "Credentials and `known_hosts`"). Without it, the target is used as it is (`usuario@servidor[:puerto]`: the user, the server and, optionally, the port), and read-only mode needs `NATIVE_SSH_CONFIG_SSH=none` (see "Read-only mode").
- **On the remote server:** Linux with `bash` (4.2 or later), `tr`, and `env`, `stty` and `base64` (the last three in `/usr/bin` or in `/bin`; see "Differences and limits").

## Installation

**If you are upgrading from another version,** first check in the [changelog](https://github.com/jcarrillo-dev/native_ssh/blob/v@VERSION@/CHANGELOG_EN.md) what can stop working.

Run these commands in the folder where you downloaded the package, not inside the unpacked one. The second one deletes the skill of an earlier version, if there is one, and the last one must say `native_ssh @VERSION@`:

```bash
mkdir -p ~/.local/share/native_ssh
ls @ZIP@ && rm -rf ~/.local/share/native_ssh/skill-native-ssh
tar -xzf @ZIP@ -C ~/.local/share/native_ssh --strip-components=1
chmod +x ~/.local/share/native_ssh/NativeSsh
~/.local/share/native_ssh/NativeSsh --version
```

**If you are upgrading,** after those commands, and in this order:

1. If you use HTTP mode, stop the server (`NativeSsh --http`) and start it again with the same variables (see "HTTP mode with a token"): until then the previous version is the one that responds, even though `--version` already gives the new one.
2. Also replace the skill the client has (see "Installing the skill").
3. Restart the client: a session that was already open keeps the tools of the previous version.

Don't register native_ssh again if the path is the same: the registration still works, and in agy you would lose its variables.

MCP clients need the **absolute path** of the binary: here, `/home/usuario/.local/share/native_ssh/NativeSsh`, with your user name.

### Credentials and `known_hosts`

- **Keys:** by default, `~/.ssh/id_ed25519`, `~/.ssh/id_ecdsa` and `~/.ssh/id_rsa`, or the `IdentityFile` entries in `~/.ssh/config`. `ssh-agent` isn't used. A key with a passphrase needs `NATIVE_SSH_PASSPHRASE_FICHERO` (see "Environment variables").
- **`known_hosts`:** each server's key has to be in `~/.ssh/known_hosts` (or `known_hosts2`) already. native_ssh **doesn't accept new host keys**: if the server isn't there, it fails with an error that says `… no está en ninguno de estos known_hosts …` and gives the fingerprint. The user must then check that fingerprint and connect once by hand themselves with the OpenSSH client (`ssh usuario@servidor`), which saves it. The model must never add it on its own or disable the check.

## Registering it with the MCP client (stdio)

This is only needed the first time or to change the registration. In the commands, the shell replaces `~` with your home folder and the client saves the absolute path; in a JSON file, write it in full. Afterwards, restart the client or open a new session: the ones that were already open go on without native_ssh or with the earlier variables.

### Claude Code

```bash
claude mcp add --scope user native_ssh -- ~/.local/share/native_ssh/NativeSsh
```

If `native_ssh` is already registered, remove it before changing it (to give it variables or move it to HTTP) with `claude mcp remove native_ssh`: otherwise the command fails with `already exists`. Its variables go with it: note them down first (`claude mcp get native_ssh` shows them: `NATIVE_SSH_PASSPHRASE` in the clear, `NATIVE_SSH_PASSWORD` hidden) and repeat them all. A registration made without `--scope user`, like the ones in the 2.0.0 README, only applies in the project where it was made, and there it overrides the new one, without a warning if the path or the address is the same: remove it by running `claude mcp remove --scope local native_ssh` in that project.

With environment variables, each one with `-e` after the name (before it, Claude Code takes the name for another variable and fails). The one in the example makes a server read-only: replace `prod.ejemplo.com` with yours, because a name that doesn't resolve blocks `ssh_exec` and writes on all the targets. If the `ssh` client isn't on this machine, the same happens even if you put an IP: also add `-e NATIVE_SSH_CONFIG_SSH=none` (see "Read-only mode"):

```bash
claude mcp add --scope user native_ssh -e NATIVE_SSH_SOLO_LECTURA=prod.ejemplo.com -- ~/.local/share/native_ssh/NativeSsh
```

### Gemini CLI and agy

agy (Google's Antigravity CLI). If `native_ssh` is already registered, this command replaces the whole entry without a warning: the variables you don't repeat are lost, `NATIVE_SSH_SOLO_LECTURA` included (the ones you have are in `~/.gemini/config/mcp_config.json`):

```bash
agy mcp add native_ssh ~/.local/share/native_ssh/NativeSsh
```

The environment variables, each one with `-e CLAVE=valor` (key=value), go before the name.

Gemini CLI: add the entry to the `mcpServers` block of `~/.gemini/settings.json`, in the format of the next section.

### Other clients with `mcpServers`

```json
{
  "mcpServers": {
    "native_ssh": {
      "command": "/home/usuario/.local/share/native_ssh/NativeSsh",
      "env": {
        "NATIVE_SSH_NIVEL_LOG": "Warning"
      }
    }
  }
}
```

`env` is optional. For a specific project, the same block goes in a `.mcp.json` at its root (Claude Code reads it from there, and asks you to approve it the first time). There it overrides the registration made with `--scope user`, whose variables no longer apply: repeat `NATIVE_SSH_SOLO_LECTURA` in it, but no passwords, because that file is shared with the project.

## HTTP mode with a token (optional)

In addition to stdio, native_ssh can serve MCP over HTTP (Streamable HTTP) on `127.0.0.1` and `[::1]`, with a mandatory token. The first command creates it, if there isn't one yet. The second one is the server and doesn't return: run the third one in another terminal, with it still running. If `native_ssh` was already registered, remove that registration first (see "Claude Code"); if it was over stdio, note down its variables, which go in the second command.

```bash
(umask 077; mkdir -p ~/.config; [ -s ~/.config/native_ssh_token ] || head -c 32 /dev/urandom | base64 > ~/.config/native_ssh_token)
NATIVE_SSH_TOKEN_HTTP_FICHERO=$HOME/.config/native_ssh_token ~/.local/share/native_ssh/NativeSsh --http
claude mcp add --scope user --transport http native_ssh http://localhost:8722/mcp --header "Authorization: Bearer $(cat ~/.config/native_ssh_token)"
```

- Port: `--puerto N` or `NATIVE_SSH_PUERTO_HTTP` (8722 by default).
- The token (at least 16 characters) goes in `NATIVE_SSH_TOKEN_HTTP_FICHERO` (a file of your own with `chmod 600`, recommended) or in `NATIVE_SSH_TOKEN_HTTP`; never both. Each request carries `Authorization: Bearer <token>`.
- The other environment variables, `NATIVE_SSH_SOLO_LECTURA` included, are given to the server, in front of its command (the second one). In the client's registration they have no effect.
- The server stops when you close its terminal or shut the machine down. To start it again, run the second command with the same variables in front: without `NATIVE_SSH_SOLO_LECTURA` it starts all the same, without a warning, and those servers accept writes.
- All the HTTP clients share the same SSH sessions (shell, variables, directory).
- `--http-unsecure` listens on all interfaces **without encryption**: only on a fully trusted network or behind a proxy with TLS.
- The token is left in the clear in the client's configuration: protect it like the token itself.

## Environment variables

| Variable | What it is for |
|---|---|
| `NATIVE_SSH_DIRECTORIO_SSH` | Directory of the keys, `known_hosts` and `config` (`~/.ssh` by default). |
| `NATIVE_SSH_IDENTIDADES` | Paths of private keys separated by `:`. If it is set, it takes precedence over the `IdentityFile` entries. |
| `NATIVE_SSH_PASSPHRASE_FICHERO` | File (your own, `chmod 600`) with the passphrase of the encrypted keys. Recommended over `NATIVE_SSH_PASSPHRASE`; never both. |
| `NATIVE_SSH_PASSPHRASE` | Passphrase in the variable itself. Your user's other processes can't read native_ssh's environment (it marks itself as non-dumpable on startup), except in its first 10 to 20 ms; root can. |
| `NATIVE_SSH_PASSWORD` | SSH password, if the server doesn't use keys. |
| `NATIVE_SSH_CONFIG_SSH` | ssh configuration file used to resolve the targets, or `none` to use none. |
| `NATIVE_SSH_SOLO_LECTURA` | Read-only targets, separated by commas (see below). |
| `NATIVE_SSH_SOLO_LECTURA_ACTIVO` | `true` (default) or `false`: with `false` the list above is kept but not applied; any other value prevents startup. |
| `NATIVE_SSH_BANDEJA` | The tray, a local folder, as an absolute path (by default `/tmp/native_ssh-<usuario>`, with your user name, or inside `$TMPDIR` if it is set): the one for `ssh_upload_file` (what is uploaded is put in its `send` subfolder first) and `ssh_download_file` (what is downloaded ends up in `recv`), the one for the large content of `ssh_write_file` (more than 320 KiB) and the one for the files of `ssh_logs` with `guardarLocal`. |
| `NATIVE_SSH_MAX_BYTES_TRANSFERENCIA` | Maximum size of a transferred file (`512M` by default; `K`, `M` or `G` optional). |
| `NATIVE_SSH_RESERVAR_BAJADAS` | `true` or `false` (default): with `true`, each new download reserves the full size of the file on the tray's disk when it starts, so as not to run out of space halfway (not when resuming). On btrfs with compression, what is reserved isn't compressed; with the tray on tmpfs (`/tmp`), it takes up memory. If the value isn't understood, downloads fail with that error. |
| `NATIVE_SSH_NIVEL_LOG` | `Trace`, `Debug`, `Information` (default), `Warning`, `Error`, `Critical` or `None`. The log always goes to the error output. Below `Information`, only native_ssh writes: the MCP SDK stays at `Information` and the HTTP server (Kestrel), at `Warning`. |
| `NATIVE_SSH_PUERTO_HTTP`, `NATIVE_SSH_TOKEN_HTTP`, `NATIVE_SSH_TOKEN_HTTP_FICHERO` | HTTP mode (see above). |

No tool accepts the SSH password, the passphrase or the HTTP token: they go only in these variables (the `sudo` password, if it asks for one, is answered with `ssh_input` and `secreto=true`).

### Read-only mode

`NATIVE_SSH_SOLO_LECTURA="prod.ejemplo.com, deploy@10.0.0.7:2222"` (or `*` for all) rejects on those targets `ssh_exec`, `ssh_input`, `ssh_write_file`, `ssh_replace_file_content` and `ssh_upload_file` before connecting or sending anything; the reads (`ssh_read_file`, `ssh_search`, `ssh_find`, `ssh_list_dir`, `ssh_stat`), `ssh_download_file`, `ssh_logs` (except podman, or a docker that is podman or for which it can't be checked that it isn't), `ssh_set_cwd` and `ssh_status` keep working. It is local configuration: no tool changes or removes it (`ssh_set_readonly` only adds targets until native_ssh is restarted), and `NATIVE_SSH_SOLO_LECTURA_ACTIVO=false` disables it without deleting it.

- **What an entry covers:** without a user, it applies to all the users of that server; without a port, to all its ports. With `deploy@10.0.0.7`, `root@10.0.0.7` still accepts writes: to protect a whole server, put just its name or its IP; if it can be reached at more than one address (public, private, VPN…), list them all.
- **If an entry is wrong:** with an invalid format (`@prod`, `prod:0`, `*.ejemplo.com`…), native_ssh doesn't start. A name that can't be resolved, for example a misspelled one, blocks `ssh_exec`, writes and `ssh_set_cwd`, for safety, on all the targets with its user and port until it is corrected (if in doubt, use the IP). Without the OpenSSH `ssh` client the same happens with any entry, even an IP, because it could be an alias: install it or, if you don't use the ssh configuration, also set `NATIVE_SSH_CONFIG_SSH=none`.
- **Check that it is set** every time you change it, register native_ssh again or start the HTTP server: with the client already restarted, call `ssh_status` and see that the response carries `soloLectura` with your list. If it doesn't, it isn't set: a misspelled variable name gives no warning. Also try `ssh_exec` with `echo ok` on a target that isn't in the list: if it is rejected, some entry can't be resolved.

## Checking that it works

1. `--version` gives `native_ssh @VERSION@` (see "Version").
2. The binary starts and responds (a JSON with `"serverInfo":{"name":"native_ssh","version":"@VERSION@"}` must appear; if nothing does, remove `2>/dev/null` to see the reason):

   ```bash
   { printf '%s\n' '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"prueba","version":"1"}}}'; sleep 2; } | ~/.local/share/native_ssh/NativeSsh 2>/dev/null
   ```

3. The client sees it: `/mcp` inside Claude Code shows `native_ssh` connected, with @HERRAMIENTAS@ tools. If there are fewer, the HTTP server or that session is from before the upgrade: restart the server, with the same variables, and then the client. `claude mcp list` also says whether it connects, if you run it in a folder where you use Claude Code: in another one, such as the downloads one, it may say `Not checked` or `No MCP servers configured` without anything being wrong. `agy mcp list` only shows what is registered, whether it connects or not: with agy, step 4 confirms it.
4. First real test: ask the model to call `ssh_exec` with `destino` = `usuario@servidor` (or an alias from `~/.ssh/config`) and `comando` = `echo ok`. If it fails because of `known_hosts`, see "Credentials and `known_hosts`".

## Installing the skill

The `skill-native-ssh/` folder (with `SKILL.md`) teaches the model to combine the tools. Copy it to the client's skills folder with the name `native-ssh`. These commands first delete the one from an earlier version, if there is one: otherwise `cp` would put the new one inside it and the client would go on reading the old one. If you had changed something in it, save it first. Afterwards, restart the client or open a new session.

- Claude Code: `ls ~/.local/share/native_ssh/skill-native-ssh/SKILL.md && rm -rf ~/.claude/skills/native-ssh && mkdir -p ~/.claude/skills && cp -r ~/.local/share/native_ssh/skill-native-ssh ~/.claude/skills/native-ssh` (or to `.claude/skills/native-ssh` in a project).
- agy: `ls ~/.local/share/native_ssh/skill-native-ssh/SKILL.md && rm -rf ~/.gemini/config/skills/native-ssh && mkdir -p ~/.gemini/config/skills && cp -r ~/.local/share/native_ssh/skill-native-ssh ~/.gemini/config/skills/native-ssh`.
- Other clients with skills: the folder that client uses. Without skill support, the tool descriptions are enough to use the tools one by one, and the `ssh_guide` tool returns the same topics as the skill (`skill-native-ssh/temas/`).

## Differences and limits (Linux)

- Only **Linux servers** as targets, with `bash` (4.2 or later), `tr`, and `env`, `stty` and `base64` in `/usr/bin` or in `/bin`; a Windows server (OpenSSH for Windows) is detected and rejected without executing anything.
- If the remote user's login shell is **zsh and has no startup file** (`.zshenv`, `.zprofile`, `.zshrc`, `.zlogin`), zsh opens its assistant for new users; native_ssh sends it a line break first and the shell initializes (tested with zsh 5.9). If the assistant is still left waiting, the initialization uses up its 15 s with an error that says so. Fix: create a `~/.zshrc`, even an empty one. Reads aren't affected.
- No `ProxyJump`/`ProxyCommand` (a target that uses them is rejected), no host certificates (`@cert-authority`) and no `ssh-agent`.
- At most 4 new connections every 30 s per server and port (so as not to trigger a `ufw limit`); sessions stay open until `ssh_disconnect` or until native_ssh ends.
- No full-terminal interfaces (`vim`, `top`, `less`).
- `NATIVE_SSH_PASSPHRASE_FICHERO` and `NATIVE_SSH_TOKEN_HTTP_FICHERO` only exist on Linux.
