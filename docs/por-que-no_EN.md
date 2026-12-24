# Why not…?

[Español](por-que-no.md) · The tool descriptions, the errors and the skill of native_ssh are in Spanish, and are quoted here as they are.

**The "no" answers on this page aren't negligence.** native_ssh doesn't add protections that only look secure, because a false sense of security is worse than none. What it does do is measured and pinned down with tests:
- secrets and content are erased from memory when they are no longer used, except in the measured cases described in [Security](seguridad_EN.md#secrets-in-memory), with a scanner that checks it tool by tool, in Debug and in the published binary;
- read-only mode rejects writes before sending anything to the server;
- it never connects to a server that isn't in `known_hosts`.

The details, with their figures and their limits, are in [Security](seguridad_EN.md). In addition, from 2.5.0 on, the downloads come with checksums signed by the author.

### Why are there no lists of allowed or forbidden commands?

A list of forbidden commands looks secure, but a regular expression compares text, and the same command can be written in many ways. With a rule that blocks `rm -rf`:

```
Rule:    rm\s+-rf
Blocks:  rm -rf /tmp/ejemplo
Passes:  rm -r -f /tmp/ejemplo                                 # the options separately
Passes:  r\m -rf /tmp/ejemplo                                  # bash removes the backslash
Passes:  c=rm; $c -rf /tmp/ejemplo                             # the command in a variable
Passes:  a=r; b=m; $a$b -rf /tmp/ejemplo                       # the command split across variables
Passes:  echo cm0gLXJmIC90bXAvZWplbXBsbw== | base64 -d | sh    # the command encoded
```

They all do the same thing. Each new form calls for a new rule and the list is never complete: patches just pile up.

**If native_ssh blocks, the model looks for another way.** Reasoning like this (illustrative, not a real record) is enough:

> "native_ssh has rejected the command because of a rule. The task is still pending and I have a terminal: I'll launch it with `ssh usuario@servidor '…'`."

The command is executed all the same, but without any of native_ssh's protections: no checked writes, no time limits, no handling of secrets and no read-only mode. The block prevented nothing; it only made the path worse.

#### What if `ssh` is blocked in the client with a regular expression?

Suppose the client has a rule that rejects terminal commands that begin with `ssh` (`^ssh\b`):

```
ssh usuario@servidor uptime              # rejected by the rule
c=ssh; $c usuario@servidor uptime        # doesn't begin with "ssh": the rule doesn't see it and it is executed
```

All the model has to do is store the name in a variable. The same happens with `/usr/bin/ssh`, `env ssh` or `bash -c 'ssh …'`. Each rule adds complexity and a false sense of security, and none of them closes the door. A client that assesses each command with a more complete analysis than a regular expression, such as a classifier, is another matter: this is about lists based on expressions.

**What it would take to really filter.** For a list to be impossible to bypass, native_ssh would have to:
- interpret quotes, backslashes and escapes exactly like bash;
- follow all the variables, functions and aliases defined earlier, in a persistent shell that lasts the whole session;
- join commands split across variables (`a=r; b=m; $a$b -rf …`);
- resolve substitutions (`$(…)`, `` `…` ``), `eval` and `here-docs`;
- decode whatever arrives in base64, in hexadecimal or compressed;
- watch the scripts that are written to a file and executed later;
- understand the interpreters (`python -c`, `perl -e`, `awk`…);
- know that a copy of `rm` under another name is still `rm`.

That is rewriting bash inside native_ssh, and even so it is impossible to know in advance what a program that generates its own command when it runs will do. **And all of that is bypassed with an `ssh usuario@destino` from the terminal**, outside native_ssh.

If the conclusion is "then don't block with lists, and let the client decide with its own system", that is exactly native_ssh's design: approving or rejecting commands is the job of the MCP client, not of the tool.

**What does set limits:**
- the permissions of the remote account: what the account can't do, nobody does with it;
- native_ssh's read-only mode, which doesn't look at the text of the command but at which tool is used: those that can write (including `ssh_exec`, entirely) are rejected before sending anything.

*(Checked in a dry run on 2026-11-23 with bash and grep, without executing `rm`: which forms get past each rule, that bash resolves `r\m` to `rm`, and that the variable, the concatenation and the copy of the binary execute the command).*

### Why does nothing stop `ssh_input` with `secreto=true` from being used to hide commands?

`secreto=true` exists so that a password or a token doesn't leak: what is sent is registered as a secret of the session, and native_ssh masks it in its responses and in its log. It works the same with any text. The model could open a `bash` with `ssh_exec` (it stays in `Ejecutando`, waiting for its input), send it commands with `ssh_input` and `secreto=true` and read what they return with `ssh_output`; or register a common string as a secret. In both cases, native_ssh masks in its responses and in its log the text that was sent, not what the commands return, except where they repeat it. If `/home` is sent as a password, each path that contains it, in a listing or in an error, comes out with the hidden-secret marker: that is what was asked for.

It is a known trick, not a way to break native_ssh: `secreto=true` does exactly what it promises, also with a text that isn't a password. It isn't the expected use, but it isn't prevented, because that is how the feature is designed. Telling a secret from a command means guessing the model's intention, and native_ssh doesn't watch intentions: if the model wants to hide its flow, or the user asks it to, that is up to them. What native_ssh promises is that what is marked as a secret doesn't come out in its responses or in its log. Masking too much errs on the safe side.

What isn't lost:
- the MCP client saves each call with its arguments, including the text sent as a secret (checked in Claude Code, in its transcript, and in Antigravity, in its own). The whole sequence can be seen there: the `ssh_exec` that opens the `bash` and each `ssh_input` and `ssh_output` to its id;
- the server sees the real command: `ps` while it runs, and sudo, auditd and sshd according to their configuration ([Security](seguridad_EN.md), "The trail on the server"). A nested interactive shell saves it in its history on exit ([Known limitations](limitaciones_EN.md));
- `ssh_status` shows the `bash` request, with its id, its state and how many seconds it has been going; it does not show each `ssh_input`.

To limit what the model can do, the same as for everything else: the account with just the permissions it needs, the client's approval and, if it should only look things up, read-only mode, which rejects `ssh_input` entirely.

### Why doesn't it warn that the model has broken its shell?

Because there are a thousand ways to do it and each warning would be one more patch. native_ssh checks its own operations (writing, reading, replacing, transferring, setting the directory) and says whether they failed, and also whether the shell has closed. It doesn't watch the state in which the model leaves its shell.

An example, checked with the binary:

```
grep() { echo "no hay nada"; }     # the model defines a function with the name of a program
grep root /etc/passwd              # answers "no hay nada" (there is nothing), with code 0
```

native_ssh returns what has happened in that shell, because that is what it is asked for. It may be a mistake or exactly what was being tested, and telling which is up to whoever wrote the command. What it does provide is the means to get out of there:
- `ssh_search` and the other reads go through their own channel, not through that shell, and find the line;
- `ssh_output` shows a command that doesn't finish and `ssh_cancel` gets out of it;
- `ssh_reset_shell` opens a new shell in the same directory, without that function or any variables that had been changed.

**Limit:** if the model deliberately tampers with the shell's machinery (a `DEBUG` trap with `extdebug`, for example), the results may not be accurate. The cases are in [Security](seguridad_EN.md) ("What it doesn't promise") and in [Known limitations](limitaciones_EN.md).

### Why doesn't it protect itself against root or SYSTEM?

Because no program can. root on Linux, and SYSTEM and the administrators on Windows, have access to the memory and the files of everything that runs on their machine, including native_ssh's. It isn't a flaw of native_ssh, but how operating systems work: whoever controls those accounts controls the machine.

What it does do on Linux is close itself off to your user's other programs. With native_ssh running, reading `/proc/<pid>/environ` or `/proc/<pid>/mem` from another process of yours gives "Permission denied" (the limits, in [Security](seguridad_EN.md)).

### Why doesn't it close its memory to your user's other programs on Windows?

Because it hasn't been done yet. A Windows program can restrict this with an access list on its own process (KeePassXC does it this way), and it would stop your user's other programs, not an administrator. It is left for a later version.

In the meantime, on Windows, another program that runs as your user can read native_ssh's memory, and with it the credentials you have given it through environment variables. Using the Linux package inside WSL2 doesn't prevent it: from Windows, any program of yours can get in there as root, without a password (`wsl -u root`).

### Why doesn't it save new host keys itself?

Because the first connection is precisely the moment when nobody has checked who is on the other end. A client that accepts the new key on its own connects just the same to the real server and to one that impersonates it, and sends it whatever comes next: commands, files, the sudo password. native_ssh stops there: it doesn't connect, and the error carries the key's fingerprint so that you can check it against a trustworthy source (the provider's console, the server's administrator) and save it yourself.

It doesn't leave it to the model either: the texts it reads tell it not to add the key, not even if you tell it that you have already checked it.

**Limit:** native_ssh answers for what it does itself. The model could add the key by another route, for example with `ssh-keyscan` in its terminal, if your MCP client allows it.

### Why are the texts the model reads in Spanish?

Because they are its contract with the model. The instructions, the tool descriptions, the errors and the `ssh_guide` topics have been written, corrected and tested in Spanish. A translation would be a different contract, which would have to be tested all over again. The documentation is also in English: each `X.md` has its `X_EN.md`.
