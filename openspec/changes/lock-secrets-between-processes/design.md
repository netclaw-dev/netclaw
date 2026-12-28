## Context

See `proposal.md` for the problem. All writes of `secrets.json` go through `SecretsFileWriter`. It holds a lock for the threads of one process, and its update method reads the latest file under that lock. The approval store already has a lock file that works between processes.

The change has no new actor and no new persisted data. The daemon and the CLI are the processes that write the file.

## Goals / Non-Goals

**Goals:**

- A change in one process does not delete a change of another process.
- The change reuses the lock file code of the approval store and the existing update method.

**Non-Goals:**

- A general lock service for configuration files.
- A wait that the caller can cancel. A process holds the lock file for milliseconds.

## Decisions

### The update takes the thread lock, and then the lock file

```text
update(change)                         (schematic)
  take the lock of the threads         owner: SecretsFileWriter, process-local
  take secrets.json.lock               owner: the operating system, all processes
    read the latest file
    decrypt; keep an unreadable secret as it is
    change(document)
    encrypt; replace the file atomically
  release both locks
```

The operating system releases the lock file when a process stops, also after a crash. An alternative was a named mutex. It needs a name for each home, and it behaves differently on each platform.

The lock file is in the configuration folder, beside `secrets.json`, also when `secrets.json` is a link. The folder behind a link can be read-only.

### An update keeps an unreadable secret

The old commands did not decrypt the file, so they worked after the key files were lost. The update decrypts each value. Without this decision, one unreadable value stops the command that repairs it.

- Positive example: the bot token is unreadable, and the operator runs `netclaw provider add` with a new key. The new key is saved, and the bot token keeps its encrypted text.
- Negative example: the daemon reads an unreadable MCP token at start. The read reports an error, and the daemon does not use the encrypted text as a token.

### A read does not take the lock

A write replaces the file atomically, so a reader sees the old file or the new file. The two readers of the daemon used the update method. They now read the file directly, because a read-only configuration folder cannot hold a lock file.

## Risks / Trade-offs

- [An older CLI does not know the lock file] → The risk is the same as before. The CLI and the daemon come from one release.
- [A network file system does not support the lock] → The atomic replace still prevents a damaged file. The approval store has the same limit.
- [The lock file cannot be opened] → The write fails with an error that names the lock file, and `secrets.json` does not change.
