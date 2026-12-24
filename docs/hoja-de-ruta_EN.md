# Roadmap

[Español](hoja-de-ruta.md) · The tool descriptions, the errors and the skill of native_ssh are in Spanish, and are quoted here as they are.

## 13. Pending lines of optimization

- **Transfers over sftp with latency.** Measured (one run per configuration, 64 MiB, a Debian container with 50 ms of round-trip time added with netem, 3 channels, 8 MiB chunks): download 19.7 MiB/s and upload 19.8 MiB/s over sftp; 26.3 and 21.0 MiB/s through the exec route; without latency, on the order of 180–250 MiB/s when downloading and 60–90 MiB/s when uploading (the upload includes the sha256 of the local file, two sha256 on the server and putting the file in place through the shell). With 1 channel and 4 MiB chunks, the sftp download at 50 ms stayed at 6.6 MiB/s: each chunk opened the file and started the read-ahead of `SftpFileStream`. **Done:** each chunk is now read with `SftpClient.ReadFile`, with its reads in flight from the beginning, up to 100 (measured against a server at 36 ms: from 296 to 376 Mbps, compared with 402 for OpenSSH); the measurements at 50 ms in this paragraph haven't been repeated. These measurements were used to settle on 3 channels and 8 MiB chunks (at 50 ms, 3 channels beat 2 and 1 in all the combinations, and going from 4 to 8 MiB gives up to 32% more; from 8 to 16 MiB, at most 18%, with twice as much to send again when resuming).

- **Allocations per command:** the `Peticion`, its `TaskCompletionSource`, the `CancellationTokenSource` objects and the `string` of each page of output.
- **AOT versus JIT:** without dynamic PGO, some paths (`LimpiarAnsi`) are somewhat slower in Native AOT (see the benchmark table).

## 14. Roadmap

These are plans, not commitments: the order and the content may change.

**v2.5 (published; the details are in the CHANGELOG)**
- File transfer (`ssh_upload_file` and `ssh_download_file`) over SFTP or, on minimal servers without SFTP, over `exec` channels, with resuming by chunks, progress and trays, which are local folders.
- `ssh_logs`, to query journalctl, pm2, docker and podman (podman, not on read-only targets), and `ssh_info`.
- `ssh_input` secrets are masked in what the server returns, with copies in memory only in the measured cases in `seguridad_EN.md` ("Secrets in memory").
- Large writes through separate channels, up to 64 MiB per message.
- Improvements to `ssh_search`, `ssh_stat` and the antipattern detector.
- Read-only mode that the client itself can activate.
- `ssh_guide`, with the skill's topics inside the binary, for clients without the skill.
- `ssh_replace_file_content` edits files with mixed CRLF and LF line breaks (`saltos`).

**v3: transport behind an abstraction, libssh and macOS.** The SSH transport and the other input and output boundaries move behind an abstraction, so that the tests cover the queue, the transfers, the reads and the network failures on each system without a server. Behind it, libssh instead of SSH.NET, with what is missed most: ssh-agent (and Pageant on Windows), ProxyJump and certificates. And experimental support for macOS (Apple Silicon and Intel): there is no Mac available, so the binary will be built and tested in GitHub's CI, and reports from whoever uses it will be welcome.

SSH.NET isn't being replaced out of dislike, quite the opposite: thanks to SSH.NET, native_ssh was able to exist without writing an SSH client from scratch. As long as native_ssh uses it (until v3), the fixes and improvements made in its fork, above all the security ones, will be proposed to SSH.NET, so that they make it into the official package. The same will be done with libssh.

**v3.5: a minimal SSH and SFTP client of its own, replacing libssh, in stages.** Native AOT, only with what native_ssh uses (and extensible when needed), cryptography from proven libraries, minimal allocations and secrets erased from memory. It is replaced from the top down, behind the same abstraction: first SFTP, which travels inside a channel, and then the SSH core (transport, key exchange, authentication and channels), once it passes the same suite. A reduced client is easier to audit, to patch when there is a security problem and to extend with whatever it needs. For those who use native_ssh, nothing changes.

**v4: Windows as a target server, with Git Bash** as the OpenSSH shell (ConPTY, paths, command line limits). cmd and PowerShell as the server's shell will still be unsupported, because native_ssh is designed for bash. It comes after v3.5 because those particularities are easier to handle with its own client.

**v5 (in the future): new architectures (ARM64; musl if requested).** There is no ARM hardware to test on, so development will be emulated (QEMU), and each test will take a long time; the final validation will be done on real ARM hardware (GitHub runners). That is why it is a long-term goal, without a date.
