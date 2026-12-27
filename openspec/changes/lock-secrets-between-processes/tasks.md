## 1. Lock between processes

- [x] 1.1 Take the lock file of the approval store in `SecretsFileWriter`. Verify that a second lock holder is refused during an update, also through a link to the folder, and that a held lock is waited for.
- [x] 1.2 Fail with an error when the lock is not available. Verify that `secrets.json` does not change.
- [x] 1.3 Run eight `netclaw secrets set` processes at the same time. Verify that each secret is in the file.

## 2. Commands on the transaction

- [x] 2.1 Change the latest file in `provider add`, `provider remove`, `provider rename`, `secrets set`, `pair`, the provider screen, and the exposure step. Verify that no production code calls the whole-file write, and that the CLI suite passes.
- [x] 2.2 Remove `ConfigFileHelper.WriteSecretsFile`. Verify that the solution builds.

## 3. Unreadable secrets and reads

- [x] 3.1 Keep an unreadable secret during an update. Verify with a test of the writer and a test of `provider add`.
- [x] 3.2 Read the MCP tokens and the device token of the daemon without the lock. Verify that no lock file appears, and that an unreadable token is not used.

## 4. Documents

- [x] 4.1 Update the comment on the lock and the purpose of the capability. Verify that no text says that the lock between processes is deferred.
