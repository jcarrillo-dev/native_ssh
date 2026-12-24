# native_ssh

[Español](README.md) · The tool descriptions, the errors and the skill of native_ssh are in Spanish, and are quoted here as they are.

MCP (*Model Context Protocol*) server in .NET 10 compiled with Native AOT for working on Linux servers over SSH: one persistent bash shell per target for commands and writes, and separate `exec` channels for reads. Stdio or HTTP transport (Streamable HTTP). The SSH client is the SSH.NET library, compiled from the `externo/SSH.NET` submodule, a fork of our own published at [jcarrillo-dev/SSH.NET](https://github.com/jcarrillo-dev/SSH.NET) (see ["Why a fork of SSH.NET"](docs/compilacion_EN.md#why-a-fork-of-sshnet)); the OpenSSH `ssh` client isn't needed, although if it is installed it is used to read its configuration (and without it, [read-only mode](docs/solo-lectura_EN.md) also needs `NATIVE_SSH_CONFIG_SSH=none`).

native_ssh runs on Linux and on Windows (see ["native_ssh on Windows"](docs/windows_EN.md#7-native_ssh-on-windows)); the HTTP mode, only on Linux and macOS. The targets are Linux servers with bash: a Windows server as a target isn't supported and is rejected with a message that says so (see ["Remote server requirements"](docs/configuracion_EN.md#2-remote-server-requirements)).

**Intended use:** administering, diagnosing and deploying on servers of your own or on servers where you are authorized to do so. native_ssh doesn't give access to anything your SSH account doesn't already have: it uses your credentials and your keys, it doesn't connect to a server that isn't in your `known_hosts` and it never adds keys on its own.

## How this project was made

The author wrote the first version (v1) by hand: the folder structure and the base code. From there on, native_ssh's code has been written with AI, improving it iteratively on that base. The architecture, the design and security decisions and the review are human: each change is decided, reviewed and tested (the suite has more than 21,000 tests on Linux, counting the container ones, and is completed with virtual machines) before it goes in.

It is different from the [JCarrillo.AOT.*](https://github.com/jcarrillo-dev/JCarrillo.AOT.Core) libraries, where the author writes the code. native_ssh is a tool: it exists to make the daily, AI-assisted maintenance and deployment of servers easier, and it is published in case it is useful to someone else.

The changes in each version are in the [Changelog](CHANGELOG_EN.md).

## Tested platforms

native_ssh is designed for Linux servers with bash.

**native_ssh as a client** (the machine where the MCP server runs):
- **Linux:** Arch (CachyOS), and containers with Debian 13 and with Ubuntu 26.04.
- **Windows:** Windows 11, with the system's OpenSSH client and also with Git for Windows (bash and its ssh) installed, in both `PATH` orders. It has its peculiarities: see ["native_ssh on Windows"](docs/windows_EN.md#7-native_ssh-on-windows).
- **macOS:** it has never been run, because there is no hardware to test it on, and no binary has ever been generated: it has only been checked by hand, without automation, that it compiles without AOT (`osx-arm64`). It may have bugs, and there is no package.

**Target servers.** In the suite, in containers: Debian 13, Alpine 3.24 (busybox; also one without bash), CentOS Stream 10 and UBI 9, and CentOS 7, Rocky 8 and Ubuntu 20.04 for the old versions of bash (4.2, 4.4 and 5.0). Used occasionally: a Debian 13 server, Ubuntu 24.04 (real use in read-only, without the suite) and Arch (the local sshd of the author's machine). Apart from the suite, before publishing 2.5: Ubuntu 26.04, with `sudo` and almost all the basic utilities in Rust; and, in virtual machines with their own kernel, Debian 11, AlmaLinux 8 and 9, Ubuntu 20.04 and 22.04 and CentOS 7 (all the tools once, and the cancellations).

**Windows servers as targets:** they aren't supported yet, whatever shell they have (cmd, PowerShell or Git Bash): native_ssh detects them and fails fast without executing anything (checked against Windows Server 2025 and Windows 11 with OpenSSH; see ["Windows as a target: not supported"](docs/windows_EN.md#windows-as-a-target-not-supported)). It is planned for a future version (see ["Roadmap"](docs/hoja-de-ruta_EN.md#14-roadmap)).

**Why these.** On Linux, three families are tested on purpose, which are three different ways of distributing software: Arch, a rolling release; Debian, stable and conservative, with Ubuntu as a derivative; and the Red Hat family, with CentOS Stream and UBI. All three are maintained and fix their own bugs, so native_ssh doesn't have to work around them. Alpine, with busybox, is the minimal extreme, and the old versions are there because of their bash.

**Why not Windows 10.** Its general support ended in October 2025: since then, in its ordinary editions, Microsoft only fixes security bugs, and only for those who sign up for its extended program. It makes no sense to release native_ssh updates to work around bugs that the system is no longer going to fix. Anyone still on it can use the Linux package inside WSL2, which is maintained: see ["WSL2"](docs/windows_EN.md#wsl2-the-linux-binary-from-windows-also-for-windows-10).

## Downloads

Each version is published in [Releases](https://github.com/jcarrillo-dev/native_ssh/releases) with six packages, compiled by the `.github/workflows/release.yml` workflow when the tag is created:

| System | Normal (base x86-64) | x86-64-v3 | x86-64-v4 |
|---|---|---|---|
| Linux x64 (glibc 2.34 or later) | `native_ssh-X.Y.Z-linux-x64.tar.gz` | `…-linux-x64-v3.tar.gz` | `…-linux-x64-v4.tar.gz` |
| Windows x64 | `native_ssh-X.Y.Z-win-x64.zip` | `…-win-x64-v3.zip` | `…-win-x64-v4.zip` |

Each package contains the binary, the skill (`skill-native-ssh/`), a `README_EN.md` (in Spanish, `README.md`) with step-by-step installation and registration with the MCP client, `LICENSE` and `THIRD-PARTY-NOTICES.md`.

**How to choose.** The three variants are the same program; only the CPU instruction set it was compiled for changes:
- **normal:** any x64 CPU and any virtual machine. It is the fallback and, when in doubt, the one to use.
- **`-v3`:** AVX2, BMI1, BMI2, FMA, LZCNT, MOVBE and F16C: Intel from Haswell (2013) on, AMD from Excavator on and every Zen.
- **`-v4`:** what v3 has plus AVX-512 (F, BW, CD, DQ and VL): AMD from Zen 4 on and Intel with AVX-512 (Xeon from Skylake-SP on, Ice Lake, Tiger Lake, Rocket Lake…; not the 12th to 14th generation Core CPUs, which have it disabled).

The gain from v3 and v4 is small, because native_ssh spends almost all its time waiting for the network. On Linux, `/lib64/ld-linux-x86-64.so.2 --help | grep -E 'x86-64-v[34]'` says which levels the CPU supports (`supported`). On any system, it is enough to try `NativeSsh --version`: if it starts, it works.

**If the CPU doesn't have the instructions**, the binary ends as soon as it starts (on Linux with SIGABRT, code 134; on Windows with `0xC0000602`) and writes:

```
The required instruction sets are not supported by the current CPU.
```

In the MCP client, all you see is that the server doesn't connect. It is fixed by replacing the binary with that of a lower level, with the same configuration. The notes of each Release (in Spanish) say which variants were run in the runner's smoke test and which were only compiled, because the runner's CPU didn't have their instructions.

**Verifying the download.** Each Release brings `SHA256SUMS` and a GitHub provenance attestation (which workflow and which commit produced each package). In the download folder:

```bash
sha256sum -c SHA256SUMS --ignore-missing
gh attestation verify native_ssh-X.Y.Z-linux-x64.tar.gz --repo jcarrillo-dev/native_ssh
```

On Windows, `Get-FileHash -Algorithm SHA256 .\native_ssh-X.Y.Z-win-x64.zip` gives the hash to compare with its line in `SHA256SUMS`; `gh attestation verify` works the same way. On both systems, `gh` requires you to have logged in (`gh auth login`).

The Release also carries `SHA256SUMS.sig`, the signature of `SHA256SUMS` made with the author's SSH key. The public key is in [`allowed_signers`](allowed_signers), which isn't in the Release: download the file, not its page, to the same folder. The same key is at <https://github.com/jcarrillo-dev.keys>. With the three files together:

```bash
ssh-keygen -Y verify -f allowed_signers -I native_ssh -n native_ssh -s SHA256SUMS.sig < SHA256SUMS
```

In PowerShell, `cmd /c "ssh-keygen -Y verify -f allowed_signers -I native_ssh -n native_ssh -s SHA256SUMS.sig < SHA256SUMS"`: it doesn't accept `<`, and a pipe (`|`) changes the line breaks and the signature doesn't match.

The attestation says which commit each package comes from; the signature, that the author approved the checksums in `SHA256SUMS`: it doesn't look at the package, so check its checksum too. If someone gets into the author's GitHub account, the attestation doesn't protect you, because they can publish with the same workflow; the signature does, unless they change the key as well: compare it with the one you already had.

**Installing.** Unpack the package to read the README inside it: it explains the installation and the registration with the client, step by step. Its commands use the compressed file: run them in the folder you downloaded it to, not in the unpacked one.

## Installing the skill

The [`skill/native-ssh/`](skill/native-ssh/SKILL.md) folder is a skill that teaches the model to combine the tools: what to launch in parallel, how to handle large outputs, how to wait and what to do about rejections. It doesn't replace the tool descriptions, which are still their contract. Its topics (`temas/`) are the same texts that the `ssh_guide` tool returns, so a client without the skill has them too. The Release packages include it as `skill-native-ssh/`.

These commands are for a clone of the repository, run in its root folder; if you use a package, its README gives them with its own paths. The copy commands first delete the skill of an earlier version, if there is one: otherwise `cp` would put the new one inside it and the client would go on reading the old one. If you had changed something in it, save it first.

- **Claude Code:** `ls skill/native-ssh/SKILL.md && rm -rf ~/.claude/skills/native-ssh && mkdir -p ~/.claude/skills && cp -r skill/native-ssh ~/.claude/skills/native-ssh`, for all projects. For a single one, in the `.claude/skills/native-ssh` of that project.
- **Gemini CLI:** `gemini skills install ./skill/native-ssh` (with `--scope workspace`, only for the current project), or directly from the repository: `gemini skills install https://github.com/jcarrillo-dev/native_ssh.git --path skill/native-ssh`.
- **agy (Google's Antigravity CLI):** `ls skill/native-ssh/SKILL.md && rm -rf ~/.gemini/config/skills/native-ssh && mkdir -p ~/.gemini/config/skills && cp -r skill/native-ssh ~/.gemini/config/skills/native-ssh`.

Afterwards, restart the client or open a new session so that it discovers it.

## Registering it with an MCP client

In all the examples, put the absolute path of your binary instead of `/ruta/NativeSsh`. Afterwards, restart the client or open a new session: the ones that were already open go on without native_ssh or with the earlier variables. Over stdio, with the `claude` CLI as an example (with `--scope user`, for all projects; without it, only for the project in which it is run):

```bash
claude mcp add --scope user native_ssh -- /ruta/NativeSsh
```

Over HTTP, with a token in a file of your own. The first command creates it, if there isn't one yet. The second one is the server and doesn't return: run the third one in another terminal, with it still running. The environment variables, such as `NATIVE_SSH_SOLO_LECTURA`, are given to the server, not to the registration. If you had already registered it, remove it first with `claude mcp remove native_ssh` (if it was without `--scope user`, in the project where you did it): otherwise the third one fails with `already exists` or, in that project, the earlier registration still applies.

```bash
(umask 077; mkdir -p ~/.config; [ -s ~/.config/native_ssh_token ] || head -c 32 /dev/urandom | base64 > ~/.config/native_ssh_token)
NATIVE_SSH_TOKEN_HTTP_FICHERO=~/.config/native_ssh_token /ruta/NativeSsh --http
claude mcp add --scope user --transport http native_ssh http://localhost:8722/mcp --header "Authorization: Bearer $(cat ~/.config/native_ssh_token)"
```

With this registration the token is left in the clear in the configuration that the client saves and, for as long as the command lasts, in its command line (visible to any local user unless `/proc` is mounted with `hidepid`): protect that configuration file as you would the token itself.

Other MCP clients are configured with an `mcpServers` JSON like this one (e.g. a project's `.mcp.json`); the format of an HTTP entry varies from one client to another:

```json
{
  "mcpServers": {
    "native_ssh": {
      "command": "/ruta/NativeSsh",
      "env": {
        "NATIVE_SSH_NIVEL_LOG": "Warning"
      }
    }
  }
}
```

## Responsibility

native_ssh is a tool: it executes what it is asked to and answers only for its operation and for its documented guarantees. Its authors accept no responsibility for the use it is put to. What is executed, on which servers and with which permissions is decided by whoever uses it and by the model it is given to, and the responsibility for that use is theirs, just as with `ssh`, `bash` or any other tool. It is distributed as is, without warranties, under the MIT license. The details of what it protects and what it doesn't are in [Security](docs/seguridad_EN.md).

## Documentation

- [Tools](docs/herramientas_EN.md): the 21 tools, their parameters and limits, the execution architecture, the response in two blocks, `guardarSalida`, terminal input, the working directory, file transfers and the antipattern warnings.
- [Requirements, credentials and configuration](docs/configuracion_EN.md): remote server requirements, `~/.ssh/config`, credentials and passphrase, environment variables, connections and limits.
- [Security](docs/seguridad_EN.md): what native_ssh promises and what it doesn't, identity verification (`known_hosts`), security and logs.
- [Why not…?](docs/por-que-no_EN.md): why native_ssh has no lists of forbidden commands, doesn't watch over the model's shell or save new host keys, why the texts the model reads are in Spanish, and other similar questions.
- [Reporting a vulnerability](SECURITY_EN.md): how to do it privately and which versions receive fixes.
- [Read-only mode](docs/solo-lectura_EN.md): `NATIVE_SSH_SOLO_LECTURA` and `ssh_set_readonly`.
- [Startup modes and HTTP](docs/http_EN.md): stdio, `--http` and `--http-unsecure`.
- [Windows](docs/windows_EN.md): native_ssh on Windows and Windows as a target.
- [Building](docs/compilacion_EN.md): building and publishing, building for your CPU, reproducible build and why a fork of SSH.NET.
- [Tests](docs/pruebas_EN.md): the suite, the smoke tests of the binary and the microbenchmarks.
- [Coding standard](docs/desarrollo_EN.md): shared configuration and development guidelines.
- [Known limitations](docs/limitaciones_EN.md).
- [Roadmap](docs/hoja-de-ruta_EN.md): pending lines of optimization and plans.
- [Changelog](CHANGELOG_EN.md), [LICENSE](LICENSE) and [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
