# native_ssh @VERSION@ for Windows x64 (@VARIANTE@)

[Español](README-windows.md) · The tool descriptions, the errors and the skill of native_ssh are in Spanish, and are quoted here as they are.

native_ssh is an MCP server that gives an MCP client @HERRAMIENTAS@ tools for working on Linux servers over SSH: one persistent shell per server (`ssh_exec`, with its variables and the `ssh_set_cwd` directory kept between commands), reading and searching files through separate channels, without going through the shell, writing and editing files, copying files between the local machine and the server, service logs and session control. It is a single native executable, with no .NET dependencies.

This README explains how to install and configure it on Windows. It is written so that whoever configures the MCP client, be it a person or the model itself, can follow it step by step.

## Version

This package is **version @VERSION@**. To check it, once it is installed (see "Installation"), in PowerShell:

```powershell
& "$env:LOCALAPPDATA\native_ssh\NativeSsh.exe" --version
```

It prints `native_ssh @VERSION@` and ends with code 0, without starting the server (it is the same name and version that `serverInfo` gives to the MCP client). Don't look for it in the file's properties: they say 1.0.0 in every version.

## Package contents

| Path | What it is |
|---|---|
| `NativeSsh.exe` | The MCP server (Windows x64, @NIVEL@). |
| `skill-native-ssh\` | Skill with the guidelines for combining the tools (large outputs, parallelism, rejections). See "Installing the skill". |
| `README_EN.md` | This file (in Spanish, `README.md`). |
| `LICENSE`, `THIRD-PARTY-NOTICES.md` | native_ssh's license (MIT) and notices of the third-party libraries included in the binary. |

## Which package to choose

There are three Windows packages with the same program; only the CPU instruction set it was compiled for changes:

- **`native_ssh-@VERSION@-win-x64.zip`**: default level (base x86-64). It works on any x64 CPU and in any virtual machine. It is the fallback.
- **`native_ssh-@VERSION@-win-x64-v3.zip`**: compiled for x86-64-v3 (AVX2, BMI1, BMI2, FMA, LZCNT, MOVBE, F16C): Intel from Haswell (2013) on, AMD from Excavator on and every Zen. It doesn't start on older CPUs or in virtual machines with a generic CPU.
- **`native_ssh-@VERSION@-win-x64-v4.zip`**: compiled for x86-64-v4 (what v3 has plus AVX-512 F, BW, CD, DQ and VL): AMD from Zen 4 on and Intel with AVX-512 (Xeon from Skylake-SP on, Ice Lake, Tiger Lake, Rocket Lake…; not the 12th to 14th generation Core CPUs, which have it disabled).

The gain from v3 and v4 is small: native_ssh spends almost all its time waiting for the network. When in doubt, the default-level one. To find out whether a level works on this CPU, it is enough to run its `NativeSsh.exe --version` (see "Version"): if it starts, it works.

**If the `-v3` or the `-v4` one doesn't start:** the process ends as soon as it begins with code `0xC0000602` (in PowerShell, `$LASTEXITCODE` = `-1073740286`) and writes to its error output:

```
The required instruction sets are not supported by the current CPU.
```

In the MCP client, all you see is that the server doesn't connect or closes on startup. It is enough to replace it with the `NativeSsh.exe` of a lower level (the `-v3` one or the one in the package `native_ssh-@VERSION@-win-x64.zip`), with the same configuration. To check it by hand, in PowerShell: `$null | & "$env:LOCALAPPDATA\native_ssh\NativeSsh.exe"; $LASTEXITCODE` (the default-level one ends with `0`).

### Building for your CPU

From the source code ([Building](https://github.com/jcarrillo-dev/native_ssh/blob/v@VERSION@/docs/compilacion_EN.md), in the repository; on Windows, the Visual Studio C++ tools are also needed) it can be compiled for the exact instructions of the CPU of the machine that compiles it:

```powershell
dotnet publish native_ssh\native_ssh.csproj -c Release -r win-x64 -p:IlcInstructionSet=native -o artefactos
```

**That executable only works on that CPU or on another one that has all its instructions**; on any other it aborts on startup with "The required instruction sets are not supported by the current CPU.". Don't distribute it to other machines: that is what the normal, `-v3` and `-v4` packages are for.

## Requirements

- 64-bit Windows 11 (x64). On Windows 10 this binary isn't supported: use the Linux package inside WSL2 ([how to do it](https://github.com/jcarrillo-dev/native_ssh/blob/v@VERSION@/docs/windows_EN.md#wsl2-the-linux-binary-from-windows-also-for-windows-10)).
- **Optional, the `ssh` client:** the Windows "OpenSSH Client" (`C:\Windows\System32\OpenSSH\ssh.exe`, stock on Windows 10 1809 and later) or that of Git for Windows. If it is in the `PATH`, native_ssh resolves each target with `ssh -G`, so the aliases in `%USERPROFILE%\.ssh\config` can be used. It is also what saves the key of a new server (see "Credentials and `known_hosts`"). Without it, the target is used as it is (`usuario@servidor[:puerto]`: the user, the server and, optionally, the port), and read-only mode needs `NATIVE_SSH_CONFIG_SSH=none` (see "Read-only mode"). It is looked for only in the `PATH`, never in the current folder or next to `NativeSsh.exe`.
- **On the remote server:** Linux with `bash` (4.2 or later), `tr`, and `env`, `stty` and `base64` (the last three in `/usr/bin` or in `/bin`; see "Differences and limits").

## Installation

**If you are upgrading from another version,** first check in the [changelog](https://github.com/jcarrillo-dev/native_ssh/blob/v@VERSION@/CHANGELOG_EN.md) what can stop working, and close the MCP client: Windows doesn't allow replacing an `.exe` in use.

In PowerShell, in the folder where the `.zip` is, not inside the unpacked one. If the browser downloaded it, `Set-Location "$env:USERPROFILE\Downloads"` first is usually enough. The fifth command deletes the skill of an earlier version, if there is one:

```powershell
$destino = "$env:LOCALAPPDATA\native_ssh"
$tmp = Join-Path $env:TEMP ("native_ssh_" + [guid]::NewGuid())
Expand-Archive -Path .\@ZIP@ -DestinationPath $tmp
New-Item -ItemType Directory -Force $destino | Out-Null
if ((Test-Path "$tmp\@CARPETA@") -and (Test-Path "$destino\skill-native-ssh")) { Remove-Item -Recurse -Force "$destino\skill-native-ssh" }
Copy-Item -Recurse -Force "$tmp\@CARPETA@\*" $destino
Remove-Item -Recurse -Force $tmp
Unblock-File "$destino\NativeSsh.exe"
& "$destino\NativeSsh.exe" --version
(Get-Item "$destino\NativeSsh.exe").FullName
```

The last two lines print the version, which must be `native_ssh @VERSION@`, and the **absolute path** of the executable (e.g. `C:\Users\usuario\AppData\Local\native_ssh\NativeSsh.exe`), which is the one MCP clients ask for. If it prints another version, or none, look at the first error: either the file is in use, because a client is still open (`Get-Process NativeSsh*` shows the native_ssh processes running), or that isn't the folder of the `.zip`. Fix it and repeat the commands. `Unblock-File` removes the "downloaded from the Internet" mark so that Windows doesn't block it.

**If you are upgrading,** after those commands also replace the skill the client has (see "Installing the skill") and open the client again. Don't register native_ssh again if the path is the same: the registration still works, and in agy you would lose its variables.

### Credentials and `known_hosts`

- **Keys:** by default, `%USERPROFILE%\.ssh\id_ed25519`, `id_ecdsa` and `id_rsa`, or the `IdentityFile` entries in `%USERPROFILE%\.ssh\config`. Neither `ssh-agent` nor Pageant is used. A key with a passphrase needs `NATIVE_SSH_PASSPHRASE` (see "Environment variables").
- **`known_hosts`:** each server's key has to be in `%USERPROFILE%\.ssh\known_hosts` (or `known_hosts2`) already. native_ssh **doesn't accept new host keys**: if the server isn't there, it fails with an error that says `… no está en ninguno de estos known_hosts …` and gives the fingerprint. The user must then check that fingerprint and connect once by hand themselves from PowerShell (`ssh usuario@servidor`), which saves it in that file. The model must never add it on its own or disable the check.

## Registering it with the MCP client (stdio)

On Windows native_ssh only works over **stdio** (there is no HTTP mode). Registering it is only needed the first time or to change the registration. In the commands, PowerShell replaces `$env:LOCALAPPDATA` with its path and the client saves the absolute path; in a JSON file, write it in full. Afterwards, restart the client or open a new session: the ones that were already open go on without native_ssh or with the earlier variables.

### Claude Code

In PowerShell:

```powershell
claude mcp add --scope user native_ssh -- "$env:LOCALAPPDATA\native_ssh\NativeSsh.exe"
```

If `native_ssh` is already registered, remove it before changing it (for example, to give it variables) with `claude mcp remove native_ssh`: otherwise the command fails with `already exists`. Its variables go with it: note them down first (`claude mcp get native_ssh` shows them: `NATIVE_SSH_PASSPHRASE` in the clear, `NATIVE_SSH_PASSWORD` hidden) and repeat them all. A registration made without `--scope user`, like the ones in the 2.0.0 README, only applies in the project where it was made, and there it overrides the new one, without a warning if the path is the same: remove it by running `claude mcp remove --scope local native_ssh` in that project.

With environment variables, each one with `-e`, between the name and `--scope user`. Elsewhere it may fail: before the name, Claude Code takes the name for another variable; after `--scope user`, it takes the path if you installed it with npm, because PowerShell drops the `--`. The one in the example makes a server read-only: replace `prod.ejemplo.com` with yours, because a name that doesn't resolve blocks `ssh_exec` and writes on all the targets. If the `ssh` client isn't on this machine, the same happens even if you put an IP: also add `-e NATIVE_SSH_CONFIG_SSH=none` (see "Read-only mode"):

```powershell
claude mcp add native_ssh -e NATIVE_SSH_SOLO_LECTURA=prod.ejemplo.com --scope user -- "$env:LOCALAPPDATA\native_ssh\NativeSsh.exe"
```

### Claude Desktop

Open the configuration file from the application itself (Settings → Developer → Edit Config; it is usually `%APPDATA%\Claude\claude_desktop_config.json`) and add the entry to the `mcpServers` block. In JSON, each `\` in the path is written `\\`:

```json
{
  "mcpServers": {
    "native_ssh": {
      "command": "C:\\Users\\usuario\\AppData\\Local\\native_ssh\\NativeSsh.exe",
      "env": {
        "NATIVE_SSH_NIVEL_LOG": "Warning"
      }
    }
  }
}
```

Afterwards, close Claude Desktop completely (also from the system tray icon) and open it again.

### Gemini CLI, agy and other clients with `mcpServers`

- agy (Google's Antigravity CLI), in PowerShell: `agy mcp add native_ssh "$env:LOCALAPPDATA\native_ssh\NativeSsh.exe"`. The environment variables, each one with `-e CLAVE=valor` (key=value), go before the name. If `native_ssh` is already registered, that command replaces the whole entry without a warning: the variables you don't repeat are lost, `NATIVE_SSH_SOLO_LECTURA` included.
- Gemini CLI: the `mcpServers` block of `%USERPROFILE%\.gemini\settings.json`, in the Claude Desktop format.
- Other clients: the same `mcpServers` block in their configuration file. `env` is optional.

## Environment variables

| Variable | What it is for |
|---|---|
| `NATIVE_SSH_DIRECTORIO_SSH` | Directory of the keys, `known_hosts` and `config` (`%USERPROFILE%\.ssh` by default). |
| `NATIVE_SSH_IDENTIDADES` | Paths of private keys separated by **`;`**. If it is set, it takes precedence over the `IdentityFile` entries. |
| `NATIVE_SSH_PASSPHRASE` | Passphrase of the encrypted keys (on Windows the variant with a file doesn't exist). It is left in the clear in the client's configuration: protect that file. |
| `NATIVE_SSH_PASSWORD` | SSH password, if the server doesn't use keys. |
| `NATIVE_SSH_CONFIG_SSH` | ssh configuration file used to resolve the targets, or `none` to use none. |
| `NATIVE_SSH_SOLO_LECTURA` | Read-only targets, separated by commas (see below). |
| `NATIVE_SSH_SOLO_LECTURA_ACTIVO` | `true` (default) or `false`: with `false` the list above is kept but not applied; any other value prevents startup. |
| `NATIVE_SSH_BANDEJA` | The tray, a local folder, as an absolute path (by default `%TEMP%\native_ssh-<usuario>`, with your user name): the one for `ssh_upload_file` (what is uploaded is put in its `send` subfolder first) and `ssh_download_file` (what is downloaded ends up in `recv`), the one for the large content of `ssh_write_file` (more than 320 KiB) and the one for the files of `ssh_logs` with `guardarLocal`. |
| `NATIVE_SSH_MAX_BYTES_TRANSFERENCIA` | Maximum size of a transferred file (`512M` by default; `K`, `M` or `G` optional). |
| `NATIVE_SSH_RESERVAR_BAJADAS` | `true` or `false` (default): with `true`, each new download reserves the full size of the file on the tray's disk when it starts, so as not to run out of space halfway (not when resuming; and if the download is cut off, NTFS releases what was reserved). In an NTFS compressed folder it is still compressed. If the value isn't understood, downloads fail with that error. |
| `NATIVE_SSH_NIVEL_LOG` | `Trace`, `Debug`, `Information` (default), `Warning`, `Error`, `Critical` or `None`. The log always goes to the error output. Below `Information`, only native_ssh writes: the MCP SDK stays at `Information`. |

No tool accepts the SSH password or the passphrase: they go only in these variables (the `sudo` password, if it asks for one, is answered with `ssh_input` and `secreto=true`). The HTTP mode variables (`NATIVE_SSH_TOKEN_HTTP`…) are of no use on Windows: the HTTP mode doesn't start (code 2), wherever the token comes from.

### Read-only mode

`NATIVE_SSH_SOLO_LECTURA="prod.ejemplo.com, deploy@10.0.0.7:2222"` (or `*` for all) rejects on those targets `ssh_exec`, `ssh_input`, `ssh_write_file`, `ssh_replace_file_content` and `ssh_upload_file` before connecting or sending anything; the reads (`ssh_read_file`, `ssh_search`, `ssh_find`, `ssh_list_dir`, `ssh_stat`), `ssh_download_file`, `ssh_logs` (except podman, or a docker that is podman or for which it can't be checked that it isn't), `ssh_set_cwd` and `ssh_status` keep working. It is local configuration: no tool changes or removes it (`ssh_set_readonly` only adds targets until native_ssh is restarted), and `NATIVE_SSH_SOLO_LECTURA_ACTIVO=false` disables it without deleting it.

- **What an entry covers:** without a user, it applies to all the users of that server; without a port, to all its ports. With `deploy@10.0.0.7`, `root@10.0.0.7` still accepts writes: to protect a whole server, put just its name or its IP; if it can be reached at more than one address (public, private, VPN…), list them all.
- **If an entry is wrong:** with an invalid format (`@prod`, `prod:0`, `*.ejemplo.com`…), native_ssh doesn't start. A name that can't be resolved, for example a misspelled one, blocks `ssh_exec`, writes and `ssh_set_cwd`, for safety, on all the targets with its user and port until it is corrected (if in doubt, use the IP; for names, `C:\Windows\System32\drivers\etc\hosts` is also consulted). Without the `ssh` client the same happens with any entry, even an IP, because it could be an alias: install it or, if you don't use the ssh configuration, also set `NATIVE_SSH_CONFIG_SSH=none`.
- **Check that it is set** every time you change it or register native_ssh again: with the client already restarted, call `ssh_status` and see that the response carries `soloLectura` with your list. If it doesn't, it isn't set: a misspelled variable name gives no warning. Also try `ssh_exec` with `echo ok` on a target that isn't in the list: if it is rejected, some entry can't be resolved.

## Checking that it works

1. `--version` gives `native_ssh @VERSION@` (see "Version").
2. The executable starts and responds. In `cmd` (not in PowerShell), a JSON with `"serverInfo":{"name":"native_ssh","version":"@VERSION@"}` must appear (if nothing does, remove `2>nul` to see the reason):

   ```bat
   (echo {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"prueba","version":"1"}}}& ping -n 3 127.0.0.1 >nul) | "%LOCALAPPDATA%\native_ssh\NativeSsh.exe" 2>nul
   ```

3. The client sees it: `/mcp` inside Claude Code shows `native_ssh` connected, with @HERRAMIENTAS@ tools (if there are fewer, that session is from before the upgrade: restart the client); in Claude Desktop, it appears in Settings → Developer without an error. `claude mcp list` also says whether it connects, if you run it in a folder where you use Claude Code: in another one, such as the downloads one, it may say `Not checked` or `No MCP servers configured` without anything being wrong. `agy mcp list` only shows what is registered, whether it connects or not: with agy, step 4 confirms it.
4. First real test: ask the model to call `ssh_exec` with `destino` = `usuario@servidor` and `comando` = `echo ok`. If it fails because of `known_hosts`, see "Credentials and `known_hosts`".

## Installing the skill

The `skill-native-ssh\` folder (with `SKILL.md`) teaches the model to combine the tools. These commands first delete the one from an earlier version, if there is one: otherwise `Copy-Item` would put the new one inside it and the client would go on reading the old one. If you had changed something in it, save it first. Afterwards, restart the client or open a new session.

- Claude Code: in `%USERPROFILE%\.claude\skills\native-ssh`. In PowerShell:

  ```powershell
  $nueva = "$env:LOCALAPPDATA\native_ssh\skill-native-ssh"
  $skills = "$env:USERPROFILE\.claude\skills"
  New-Item -ItemType Directory -Force $skills | Out-Null
  if ((Test-Path $nueva) -and (Test-Path "$skills\native-ssh")) { Remove-Item -Recurse -Force "$skills\native-ssh" }
  Copy-Item -Recurse $nueva "$skills\native-ssh"
  ```

- agy: likewise, with `$skills = "$env:USERPROFILE\.gemini\config\skills"` in the second line.
- Claude Desktop and other clients with skills: compress the folder into a `.zip` and upload it wherever the client accepts custom skills (in Claude Desktop, in Settings → Capabilities, if your version offers it). Without skill support, the tool descriptions are enough to use the tools one by one, and the `ssh_guide` tool returns the same topics as the skill (`skill-native-ssh/temas/`).

## Differences and limits (Windows)

- **Stdio only:** the HTTP mode (`--http`, `--http-unsecure`) doesn't exist on Windows; nor do `NATIVE_SSH_PASSPHRASE_FICHERO` and `NATIVE_SSH_TOKEN_HTTP_FICHERO`.
- **Home directory:** `~\.ssh` and `~` in the `IdentityFile` entries come from `USERPROFILE`. The ssh of Git for Windows uses `HOME`: if `HOME` points somewhere else, the two may read different configurations.
- `NATIVE_SSH_IDENTIDADES` is separated with `;`. An `IdentityFile /c/…` is understood as `C:\…` only if the ssh that read the configuration is that of Git for Windows.
- `ssh -G` writes its messages to a temporary file in `%TEMP%`: if `TEMP` doesn't exist or isn't writable, the target gives the ssh error `Couldn't open logfile …` (correct `TEMP` or use `NATIVE_SSH_CONFIG_SSH=none`).
- Only **Linux servers** as targets, with `bash` (4.2 or later), `tr`, and `env`, `stty` and `base64` in `/usr/bin` or in `/bin`; a Windows server (OpenSSH for Windows) is detected and rejected without executing anything.
- If the remote user's login shell is **zsh and has no startup file** (`.zshenv`, `.zprofile`, `.zshrc`, `.zlogin`), zsh opens its assistant for new users; native_ssh sends it a line break first and the shell initializes (tested with zsh 5.9). If the assistant is still left waiting, the initialization uses up its 15 s with an error that says so. Fix: create a `~/.zshrc` on the server, even an empty one.
- No `ProxyJump`/`ProxyCommand` (a target that uses them is rejected), no host certificates (`@cert-authority`) and no `ssh-agent`/Pageant.
- At most 4 new connections every 30 s per server and port; sessions stay open until `ssh_disconnect` or until native_ssh ends.
- No full-terminal interfaces (`vim`, `top`, `less`).
