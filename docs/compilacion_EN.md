# Building

[Español](compilacion.md) · The tool descriptions, the errors and the skill of native_ssh are in Spanish, and are quoted here as they are.

## 10. Building and testing

### Build and publish

Requirements: .NET 10 SDK and the `externo/SSH.NET` submodule initialized. For Native AOT on Linux, `clang` and the development libraries that .NET asks for (`zlib`).

**The submodule is our own fork of SSH.NET**, published at [jcarrillo-dev/SSH.NET](https://github.com/jcarrillo-dev/SSH.NET) (branch `native-ssh-sec`; see ["Why a fork of SSH.NET"](#why-a-fork-of-sshnet)). `.gitmodules` points to it, so it is enough to clone with `--recurse-submodules` or to initialize the submodule afterwards. It needs the submodule's full history (not a shallow clone), because SSH.NET computes its version from it with Nerdbank.GitVersioning. The SDK is pinned in `global.json`: 10.0.405 or a later patch in the 10.0.4xx band. 10.0.405 brings runtime 10.0.16, the first without GHSA-jhxf-6qff-p2jg, and the 10.0.4xx band is the one the Releases workflow uses.

```bash
git clone --recurse-submodules https://github.com/jcarrillo-dev/native_ssh.git
cd native_ssh
# or, in an existing clone: git submodule update --init
dotnet build native_ssh.slnx
dotnet publish native_ssh/native_ssh.csproj -c Release -r linux-x64 -o artefactos
```

`artefactos/NativeSsh` is the binary (about 25 MB). For Windows, `-r win-x64` (on a Windows machine: Native AOT doesn't compile on one operating system for another). The build treats warnings as errors, checks the style in `.editorconfig` and fails if the assembly of a project that isn't a test project uses `System.Linq` (see "Coding standard").

**NuGet lock files.** Each project (`native_ssh`, `native_ssh.Test` and `native_ssh.Benchmarks`) versions its `packages.lock.json`, with the exact version and the content hash of each package, also of the transitive ones. The Releases workflow restores with `dotnet restore native_ssh/native_ssh.csproj --locked-mode` and builds with `--no-restore`: if a package doesn't have the version or the hash in the lock file, the restore fails (`NU1403` if the hash changes, `NU1004` if the dependencies change). The locked restore goes without `-r`: the `native_ssh` lock file has the sections of the two RIDs of the Releases (`RuntimeIdentifiers` = `linux-x64;win-x64` in the csproj), and with `-r` it would only see one and fail.

When the version of a package changes (or the SDK, if the version of the ILCompiler or of the runtime packs changes), the lock files are regenerated and versioned together with the change:

```bash
dotnet restore native_ssh.slnx --force-evaluate
git diff -- '*packages.lock.json'   # review which packages and hashes change before committing
```

A normal build (`dotnet build`, `dotnet publish -r …`) doesn't rewrite the lock files as long as the dependencies don't change. Left out of the lock files are the private analyzers and build tools of the submodule's SSH.NET (StyleCop, Meziantou, Nerdbank.GitVersioning and PolySharp), which the fork restores with its own fixed versions (`Directory.Packages.props`) but without `packages.lock.json`.

### Building for your CPU

From the source code (see ["Build and publish"](#build-and-publish)) you can build for the exact instructions of the CPU of the machine that does the build:

```bash
dotnet publish native_ssh/native_ssh.csproj -c Release -r linux-x64 -p:IlcInstructionSet=native -o artefactos
```

(on Windows, `-r win-x64`). **That binary only works on that CPU or on another one that has all its instructions**; on any other it aborts at startup with "The required instruction sets are not supported by the current CPU.". Don't distribute it to other machines: that is what the normal, `-v3` and `-v4` packages are for.

### Reproducible build

The same commit gives the same Linux binary, byte for byte, under these conditions: the same build environment as the workflow (Debian 12 container by digest, SDK by sha512, NuGet packages by `packages.lock.json`), a clone from GitHub (the submodule's URL in `.git/config` goes into the binary through the PDB's SourceLink) and `ContinuousIntegrationBuild`, which the workflow activates through `GITHUB_ACTIONS` and which is requested locally with `-p:NativeSshCompilacionReproducible=true` (or the environment variable `NativeSshCompilacionReproducible=true`). With that, neither the clone's folder nor the NuGet cache's matters. You have to start without the `obj/` or the `bin/` of another build (those of `native_ssh` and those of `externo/SSH.NET/src/Renci.SshNet`): `dotnet publish` doesn't recompile when the mode changes, and with those of a normal build, asking for the reproducible mode gives the normal binary again. `empaquetado/reproducir-linux.sh` does it all in a container and compares with the packages of a Release (the notes of each Release include the command).

Without `ContinuousIntegrationBuild`, the clone's folder goes into the PDB and, through it, into the AOT binary: in addition to `NativeSsh.dbg`, its checksum in `.gnu_debuglink` and the build-id, a good part of `.rodata` changes. What is left out:
- **Debian packages:** the workflow installs them with `apt-get update`; if Debian 12 publishes another version of clang, binutils or libc6-dev, the binary may change. `publicar-linux.sh` writes the versions used to the log.
- **Windows:** it is built with the same configuration, but it hasn't been checked that a rebuild comes out identical.
- **Submodule analyzers:** see "NuGet lock files".

### Why a fork of SSH.NET

The fork isn't meant to take any credit away from [SSH.NET](https://github.com/sshnet/SSH.NET): it is the foundation that made native_ssh possible, which thanks to it didn't have to write an SSH client from scratch.

It exists because native_ssh uses the library in an unusual way, which leads to edge cases that a typical use (connect, execute and disconnect) almost never touches: persistent sessions for hours, many channels opened and closed in parallel, frequent cancellations in the middle of an operation, key renegotiation under load and minimal servers.

What the fork fixes or adds on top of SSH.NET's `develop` (`b0d6c596`, `2026.0.2-prerelease`; branch `native-ssh-sec`; each change with its test, except `exec` with a pseudo-terminal, `SftpClient.WriteFile`, the concurrent `Dispose` of a subsystem's channel, and the visibility between threads of the disposed flags of `ShellStream` and `BaseClient` and of the cancellation flag of `ConnectAsync`):
- **Key renegotiation:** the two fixes that the fork introduced on top of 2026.0.0 —applying the strict *strict-kex* rule only in the initial exchange, as the OpenSSH specification says (OpenSSH sends `SSH_MSG_IGNORE` when renegotiating and 2026.0.0 cut the connection), and not sending messages unrelated to the key exchange once a renegotiation has started— have already been incorporated by upstream since #1823 (in `develop` and in the published version 2026.0.1); the fork keeps its implementation of `SendMessage` (an equivalent check under the write lock, with the wait outside it, and the same sending as upstream, separated into `SendMessageUnderWriteLock`) and the tests of both cases, which upstream doesn't include.
- **Channel closing:** nothing after `SSH_MSG_CHANNEL_CLOSE` (neither messages nor data); stop waiting for the remote window when the channel is closed; close a channel whose opening is confirmed after `Open` has stopped waiting; keep the session's channel quota until the server closes the channel.
- **Closings that don't block:** `Session.Dispose` doesn't stay waiting for a send that the server doesn't accept, the disconnect message is sent with a time limit, the channel is closed outside the `ShellStream` lock in `Dispose`, and `ShellStream` closes when the session is lost; a client that two threads dispose at the same time is disposed only once, and neither of the two calls fails (before, the second could fail with `ObjectDisposedException`); the second doesn't wait for the first to finish, and until then the client doesn't count as disposed.
- **Secrets in memory:** `ShellStream` zeroes in its write buffer the bytes already sent, so that what is written through the terminal (a sudo password with `ssh_input` and `secreto=true`) doesn't stay in memory after being sent, without clashing with a `Dispose` from another thread. The fork also zeroes what has been read from the buffers of `ShellStream` and `PipeStream`, the file data in the SFTP buffers (also in `DownloadFile` and in the copy of an `SftpFileStream`), each received packet as soon as it is processed, what is left in the session's receive buffer when it is reset and when it is disposed, and the output that nobody read when disposing a command or, with `DisposeAndClear`, a shell, and keeps those buffers in pinned arrays that the garbage collector doesn't move (`PinnedArrayPool`). With the credentials, the same: `PasswordAuthenticationMethod` keeps the password in a pinned array of its own and zeroes it when disposed; `PrivateKeyFile`, its readers (OpenSSH, PKCS#1, PKCS#8, SSH.COM and PuTTY) and bcrypt zero what they read and derive from the key; the Ed25519 and ECDSA keys keep their private part pinned and zero it when disposed; and `PrivateKeyFile.FromFile` and `FromStream` accept the passphrase in UTF-8, so that it doesn't have to go through a string.
- **Cancellation and rejections:** `ConnectAsync` honors its cancellation during the *handshake*, and what fails with the token already canceled comes out as a cancellation (`OperationCanceledException`, with the failure inside): `Socket.ConnectAsync` canceled just as the connect finishes throws `SocketException` (`OperationAborted`) on Linux, and whoever counts the failed connections counted its own cancellation as a server failure; except a failure that the server already decided (the host key, algorithms with none in common, the authentication rejected, its `SSH_MSG_DISCONNECT`), which comes out as is even if the token is canceled at the same time; a rejected `exec` request fails immediately (before, it was waited for indefinitely), with exceptions of its own for the rejected `exec` and for a channel that couldn't be opened.
- **`exec` with a pseudo-terminal.**
- **SFTP on the already open session** (for `ssh_upload_file` and `ssh_download_file`): an sftp channel on the session of an already connected client, with no new connection or authentication (`SftpClient.OpenOnSessionOf`; disposing it closes only its channel); sftp writing at an offset of an existing file with pipelined requests (`SftpClient.WriteFile`); sftp reading of a range of a file, with its reads in flight from the beginning (up to 100) and none beyond its end (`SftpClient.ReadFile`; a response with more data than requested makes the read fail); an exception of its own when the server doesn't start the subsystem (`SshSubsystemRequestRejectedException`); and disconnecting a subsystem's channel wakes up the operations that were waiting for the server, also with a concurrent `Dispose` (before, an sftp read cut off halfway could wait forever).
- **Server text in the errors:** the server names and texts quoted by its errors are escaped and truncated: the algorithms it offers when none matches the client's, its version, the description with which it closes the connection, the type and the names of a key or of a certificate, the names of sftp extensions and attributes, a channel type, a service name and the authentication methods it accepts. Before the host key is checked, anyone in the middle could split those messages into lines, send terminal sequences or write sentences of their own inside them. The same goes for the text of an sftp or scp error and the prompt of a keyboard-interactive authentication that the application left unanswered, which the server sends once its key has been checked. The text of an sftp error and the description with which the server closes the connection also go in the exception exactly as they arrived (`SftpException.ServerErrorMessage` and `SshConnectionException.DisconnectDescription`): native_ssh quotes them from there, having masked, truncated and escaped them itself, because the library's escaping and cutting, which came before the masking, left an `ssh_input` secret unrecognizable. For the same reason, the name of the `exit-signal` signal arrives unescaped and with all its bytes: decoded as UTF-8, and each byte that isn't valid in it as the character with its value (before, decoded as ASCII, each byte that wasn't ASCII came out as "?").
- **Host certificates:** the certificate of a host key is only accepted as PROTOCOL.certkeys requires: a host certificate, with no critical options, before its "valid before" time (which itself no longer counts as valid) and signed by a CA whose key isn't in turn a certificate. native_ssh doesn't negotiate host certificates.
- **Encrypted keys without a passphrase:** an encrypted PKCS#8 key opened without a passphrase fails with `SshPassPhraseNullOrEmptyException`, like the other formats (before, with BouncyCastle's decryption error, "pad block corrupted").

In addition, the fork doesn't use upstream's SonarAnalyzer.CSharp analyzer, because of its license (SONAR Source-Available License v1.0, which isn't open source); StyleCop.Analyzers, Meziantou.Analyzer and the .NET analyzers are still active.

The other fixes will be proposed to SSH.NET, so that they go into the official package and the fork stops being necessary for as long as native_ssh uses SSH.NET (see ["Roadmap"](hoja-de-ruta_EN.md#14-roadmap)).
