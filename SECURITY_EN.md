# Reporting a vulnerability

[Español](SECURITY.md) · The tool descriptions, the errors and the skill of native_ssh are in Spanish, and are quoted here as they are.

**Don't open a public issue.** Use GitHub's private reporting: ["Report a vulnerability"](https://github.com/jcarrillo-dev/native_ssh/security/advisories/new), in the repository's *Security and quality* tab. Only the person who reports it and whoever maintains the project see it, until it is published.

Tell us, if you can:
- the version (`NativeSsh --version`), the package (Linux or Windows; normal, `-v3` or `-v4`) and the system where it runs;
- the server's distribution and its versions of OpenSSH and bash;
- the steps to reproduce it, what you expected and what happened.

Don't include passwords, keys or tokens, or names or addresses of your servers.

## Which versions receive fixes

Only the latest published one: a security fix comes out in a new version and isn't carried over to earlier ones. A single person maintains the project, so there is no guaranteed response time.

## What counts as a vulnerability here

native_ssh failing to do something it promises (["What native_ssh promises and what it doesn't"](docs/seguridad_EN.md#what-native_ssh-promises-and-what-it-doesnt) and, for the HTTP mode, [HTTP](docs/http_EN.md)). For example:
- a write that reaches a read-only target;
- a connection to a server that isn't in the `known_hosts`, or with a key different from the saved one;
- a secret sent with `secreto=true` that comes out in a response or in the log outside the documented cases;
- a command or a piece of data that reaches another session, another user or another server;
- the HTTP mode responding without the token.

It isn't a vulnerability for the model to execute a harmful command that the account allows: native_ssh doesn't filter commands, and that is on purpose ([Why not…?](docs/por-que-no_EN.md)). The limits and the known issues are in [Known limitations](docs/limitaciones_EN.md) (the issues, as a short list, in "Known issues" of the [CHANGELOG](CHANGELOG_EN.md)): if one is more serious than it says there, report it too.

A bug in the SSH library that is also in the [original SSH.NET](https://github.com/sshnet/SSH.NET) is better reported to that project; if it is only in the [fork that native_ssh uses](https://github.com/jcarrillo-dev/SSH.NET), here.
