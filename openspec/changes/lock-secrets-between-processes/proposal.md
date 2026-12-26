## Why

The lock of `secrets.json` works inside one process only, and several CLI commands write back a copy of the whole file that they read earlier. A CLI command can thus delete a token that the daemon saved a moment before, and two CLI commands can delete the changes of each other. The operator sees no error.

In a test with eight `netclaw secrets set` processes at the same time, 34 of 40 secrets were lost over five rounds.

## What Changes

- An update of `secrets.json` also takes a lock between processes. The lock covers the read, the change, and the write.
- Each CLI command and screen changes the latest file inside that update. No command writes back a copy of the whole file.
- An update keeps a secret that it cannot decrypt. An operator can thus save a new value after the key files are lost.
- The daemon reads its secrets at start without the lock. A read-only configuration folder still works.

Out of scope for this change:

- A lock for `netclaw.json`.
- A reload of the daemon after a change of `secrets.json`.
- One lock for two configuration folders that link to the same `secrets.json`.

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `transactional-secrets`: the lock works between processes, all commands use the transaction, and the transaction keeps an unreadable secret.

## Impact

Source PRD: `docs/prd/PRD-004-cli-onboarding-and-config.md`.

- **Code**: `SecretsFileWriter`, the commands `provider`, `secrets` and `pair`, the provider screen, the exposure step of the wizard, and two readers in the daemon.
- **Security**: encryption at rest and the file mode `600` do not change. The lock file is empty.
- **Operation**: a new file `secrets.json.lock` stays beside `secrets.json`. A process that cannot get the lock within 30 seconds fails with an error and changes nothing. The approval store already has the same type of lock file.
