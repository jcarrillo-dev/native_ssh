# Windows

[Español](windows.md) · The tool descriptions, the errors and the skill of native_ssh are in Spanish, and are quoted here as they are.

## 7. native_ssh on Windows

native_ssh is also built and tested for Windows (x64). Differences from Linux:

- **Home directory:** `~/.ssh` (the default directory of the keys and of `known_hosts`) and the expansion of `~` and `%d` in the `IdentityFile` entries come from `USERPROFILE`. The ssh of Git for Windows uses `HOME` and the one in System32 doesn't: if `HOME` points somewhere else, Git's ssh and native_ssh may read different configurations.
- **`ssh` program:** it is looked for only in the absolute entries of `PATH` (with `.exe` if the name has no extension) and launched by its full path: an `ssh.exe` in the current directory or next to `NativeSsh.exe` is no longer executed. Without `ssh` in the `PATH`, the targets are used as they are (with read-only entries the writes are rejected: see [Read-only mode](solo-lectura_EN.md)), and an alias gives an unresolved-host error, with the hint `No se encontró la dirección de '<alias>'. Si es un alias de la configuración de ssh, native_ssh no la pudo leer con 'ssh -G' (p. ej. el programa ssh no está en su PATH; su log lo dice) y lo usó tal cual como nombre.`
- **`ssh -G` on Windows:** the `ssh.exe` of OpenSSH for Windows blocks when it writes several times to its error output if that is a pipe, so it is launched with `-T` and with `-E <fichero>`: its messages go to a file in `%TEMP%` that belongs to each run, which is read as its error output and deleted. If `%TEMP%` doesn't exist or isn't writable, the target gives ssh's error (`Couldn't open logfile …`): correct `TEMP` or use `NATIVE_SSH_CONFIG_SSH=none`.
- **`IdentityFile /c/…`:** it is read as `C:\…` only if the ssh that read the configuration is an MSYS one (that of Git for Windows, which has `msys-2.0.dll` in its folder); with the one in System32, as is (as that ssh would read it).
- **No `ssh-agent`:** neither `ssh-agent` nor Pageant is supported; `IdentityAgent` in the configuration is ignored (same as on Linux).
- **`Match exec`:** the command is executed by ssh itself with its interpreter, not by native_ssh. With Git's ssh and `SHELL=cmd.exe` in the environment, every `Match exec` evaluates to true without being executed (behavior of that ssh); a `bash` in the command may resolve to WSL's `bash.exe` in System32, depending on the `PATH`.
- **Job object:** `ssh -G` enters a job object of its own on startup, and when it times out (5 s) the whole job is terminated: this way, what a `Match exec` launched dies too even if its parent no longer exists (the MSYS `sh` exits as soon as it starts the program). Without `JOB_OBJECT_LIMIT_BREAKAWAY_OK`: a `Match exec` program that asks to leave the job (`CREATE_BREAKAWAY_FROM_JOB`) fails with access denied and that `Match` evaluates to false (allowing it let what Git's ssh launches escape, since that ssh asks for it on its own). Without `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`: if `ssh -G` ends well, what it left in the background without holding on to its output stays alive (as on Linux), and if native_ssh dies in the middle of an `ssh -G`, ssh and what it launched survive. If the job can't be created or assigned, the process tree is killed and this is recorded in the log (EventId 68). A `Match exec` in the background no longer blocks the resolution.
- **`%TEMP%` is disk:** the default tray, a local folder (`%TEMP%\native_ssh-<usuario>`), is on disk, not in memory like the `tmpfs` of many Linux systems. Besides what is uploaded and downloaded, the large content of `ssh_write_file` (more than 320 KiB) goes there for the duration of the call: the file is opened with `DeleteOnClose` and without sharing, in a directory that belongs only to the user, and it is deleted when closed (also if native_ssh dies), but its bytes pass through the disk. If that matters, `NATIVE_SSH_BANDEJA` can point to another directory (e.g. a RAM disk).
- **The directory that contains the tray isn't checked:** on Linux and other Unix systems, the parent of the default tray must meet certain conditions (see "Transferring files"); on Windows it doesn't have to, because `%TEMP%` is already part of the user's profile. For that reason, a `TMP` that points to a directory writable by everyone is accepted (measured on Windows 11 with Everyone). What is checked is the tray itself: it is created with a protected ACL and, if it already exists, its owner and its entries are looked at. What another user can do with that parent directory hasn't been tested; if this is your case, define `NATIVE_SSH_BANDEJA` with a path of your own.
- **`NATIVE_SSH_IDENTIDADES`** is separated with `;` (the separator of the system's `PATH`), not with `:`.
- **No HTTP mode** (see "Startup modes"), and no `NATIVE_SSH_TOKEN_HTTP_FICHERO` or `NATIVE_SSH_PASSPHRASE_FICHERO` (Linux only).
- **Error output:** if it is a pipe or a file, it is written in UTF-8 without a BOM (as on Linux), whatever the code page of the console.
- **Read-only mode:** the hosts file is `%SystemRoot%\System32\drivers\etc\hosts`, and the resolution by family uses `DnsQuery_W` (see "Read-only mode per target").
- **Build:** the code specific to each system goes in `*.Windows.cs`, `*.Linux.cs` and `*.Unix.cs` files, chosen at build time with `-p:NativeSshSistema=windows|unix|linux` (when it is set this way, the output goes to `bin/<sistema>/` and `obj/<sistema>/`).

### WSL2: the Linux binary from Windows (also for Windows 10)

Another way to use native_ssh on Windows is to run the Linux package inside WSL2 and register it in the Windows MCP client through `wsl.exe`. It is the way for anyone still on Windows 10, which isn't supported with the Windows binary. **WSL1 is neither tested nor recommended,** because it doesn't have a real Linux kernel.

**Tested** on 2026-10-20 on Windows 11 Pro (build 26300) with **WSL 2.7.13.0** (kernel 6.18.33.2-2, WSLg 1.0.73.2) and **Debian 13** (13.5, glibc 2.41), with the `native_ssh-2.0.0-linux-x64.tar.gz` package from the Release and with a development binary of 2.5 built in a Debian 12 container like the one in the workflow (see ["Reproducible build"](compilacion_EN.md#reproducible-build)). This is the minimum tested version: it hasn't been checked with an earlier version of WSL. On Windows 10 it should work the same, but it hasn't been tested there.

**Installation (recommended, with winget):** the same package manager is used to install and to update.

```
winget install -e --id Microsoft.WSL
winget upgrade -e --id Microsoft.WSL
wsl --install -d Debian
```

Alternatives: plain `wsl --install` (WSL with the default distribution) or the Microsoft Store. Inside the distribution, the package is installed as on any Linux: choose one in ["Downloads"](../README_EN.md#downloads) and follow "Installation" in the README inside it.

**Registering it with the MCP client:** the program is `wsl.exe` and the binary goes after `-e`. The native_ssh variables pass from Windows to WSL with `WSLENV`, which lists their names separated by `:`. The `env` block is optional: the one in the example makes a server called `produccion` read-only. Replace it with yours or remove the block, because a name that doesn't resolve blocks `ssh_exec` and writes on all the targets:

```json
{
  "mcpServers": {
    "native_ssh": {
      "command": "wsl.exe",
      "args": ["-e", "/home/<usuario>/.local/share/native_ssh/NativeSsh"],
      "env": {
        "NATIVE_SSH_SOLO_LECTURA": "produccion",
        "WSLENV": "NATIVE_SSH_SOLO_LECTURA"
      }
    }
  }
}
```

The stdio passes through `wsl.exe` unchanged (tested with a scripted MCP client: reads, a write, an edit, a search, `guardarSalida` and both transfers, with UTF-8 text). `wsl -d <distribución> -e …` chooses the distribution if there are several.

**Keys.** By default native_ssh uses the `~/.ssh` inside WSL, which is the recommended option: 0600 keys on the Linux disk, as on any Linux. To use the Windows ones (`C:\Users\<usuario>\.ssh`):

1. **`metadata` in `/etc/wsl.conf`.** Without it, everything in `/mnt/c` is seen as 0777 belonging to the WSL user and `chmod` doesn't change anything. ssh rejects those keys (`bad permissions`), and native_ssh rejects the passphrase file and the transfer tray because their permissions are too open. With this configuration and `wsl --shutdown`, files and directories are seen as 0700 (the passphrase file, the token file and the tray aren't accepted on `/mnt/c` even so: put them on the Linux disk):
   ```ini
   [automount]
   options = "metadata,umask=077,fmask=077"
   ```
   With only `metadata`, without `umask` or `fmask`, the files stay at 0777 until `chmod` is run on them from WSL.
2. **`NATIVE_SSH_DIRECTORIO_SSH=/mnt/c/Users/<usuario>/.ssh`** (default keys and `known_hosts`).
3. **The Windows ssh `config` doesn't work as is:** its `IdentityFile C:\…` entries aren't Linux paths, and native_ssh gives the error "El IdentityFile 'C:\…' de la configuración de ssh de '<alias>' es una ruta relativa…" (that IdentityFile is a relative path). Use `NATIVE_SSH_CONFIG_SSH` with a config of WSL's own, or `none`, and `NATIVE_SSH_IDENTIDADES` with the `/mnt/c/…` paths. An `IdentityFile ~/.ssh/…` is expanded with the `~` of WSL, not with that of Windows.

**The permissions WSL sees aren't those of Windows.** With `metadata`, the Linux mode is stored separately and only WSL applies it: a key that the Users group can read on Windows is seen as 0700 (or 0600 after a `chmod`), and the `chmod` doesn't change its ACL. What protects the key from other Windows users is its ACL. In addition, the owner WSL sees is that of the mount (`uid=1000`, the first user of the distribution), not the Windows one. If the ACL of the key gives access to anyone other than your user, SYSTEM and Administrators, native_ssh doesn't use it (nor if it can't read that ACL): remove that access from Windows (`icacls`, with SIDs: the names of the groups change with the language).

**WSL2 doesn't hide native_ssh from Windows.** Any program of your Windows user can enter the distribution as root, without a password (`wsl -u root`), and read what is inside: the files, the environment and the memory of native_ssh. There, the block on access to its memory that native_ssh activates on Linux works only against the other programs of your Linux user.

### Windows as a target: not supported

A Windows server isn't used as a target, whatever shell it has (cmd, PowerShell, Git Bash or WSL's bash), nor with a Cygwin or MSYS2 sshd. With bash, native_ssh might seem to work, but its tools assume Linux semantics (permissions, `stat`, atomic rename, `sha256sum`, paths, read-only mode) and none of that is tested on Windows. native_ssh detects it in three layers, before executing the requested command or anything of the user's:

- by the version the server announces (OpenSSH for Windows): it doesn't open any channel, neither that of the persistent shell (not even the login profile runs) nor `exec` nor `sftp`;
- in the program of each `exec` channel (here and in the next layer, the server's shell that launches the channel and the native_ssh check, which has to be done in a bash on the server, have already run; which profile files that shell reads in Git Bash hasn't been measured: in a simulation on Linux, the `exec` channel read `~/.bashrc` and not `~/.bash_profile`), by `OSTYPE` (`cygwin` in Git Bash, measured; `msys` in MSYS2) or by `uname -s` (`MINGW*`, `MSYS*`, `CYGWIN*`; `OSTYPE` can come from the environment): it exits before executing its script;
- the same in the first line of the persistent shell after initialization, before any command.

Paths such as `/mnt/c` or `/c/Windows` aren't looked at: WSL's bash in a Linux distribution is Linux.

The messages always contain `Windows como destino no está soportado`. They start with:

- `El servidor <destino> es Windows (OpenSSH for Windows) y …, tampoco con bash (Git Bash, MSYS2, Cygwin o el de WSL) … No se ejecutó nada.` (by the version, with any tool);
- `El servidor <destino> es Windows: su bash es de Git Bash, MSYS2 o Cygwin (OSTYPE cygwin o msys, o uname -s MINGW, MSYS o CYGWIN) … No se ejecutó la orden pedida ni nada del usuario: solo el shell del servidor que la lanza (con la parte de su perfil que ese shell lea) y la comprobación de native_ssh, que hay que hacer en el bash del servidor para saberlo.` (an sshd without the OpenSSH for Windows version).

Apart from native_ssh: in OpenSSH for Windows, a `DefaultShell` in the registry that doesn't exist locks out all the users of that server, also for ssh.
