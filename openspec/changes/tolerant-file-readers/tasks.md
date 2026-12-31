## 1. Grants file reader

- [ ] 1.1 Write failing tests in `ToolApprovalStoreTests` and `ApprovalEntryWireCodecTests` for an unknown root member, entry member, `match`, `shell`, and audience key. Check that the known grants load. Change the existing rows that expect a failure for unknown data. Keep each row for malformed data.
- [ ] 1.2 Split `ReadUniqueMembers` into known members and unknown members. A duplicate name still fails.
- [ ] 1.3 Carry the unknown members on `ApprovalEntry`, and the unknown root members, skipped entries, and unknown audiences on the store data. Keep them out of `ToolApprovalEntryComparer` and out of the authorization snapshot.
- [ ] 1.4 Do not merge an entry that has unknown members in `RemoveEquivalentEntries`.

## 2. Grants file save, CLI, and doctor

- [ ] 2.1 Write failing round-trip tests: add, revoke, and hygiene fix keep all unknown data with equal JSON values.
- [ ] 2.2 Write the unknown data in `ApprovalStoreCodec.Serialize` and `ApprovalEntryWireCodec.WriteVersion3`.
- [ ] 2.3 Make `RemoveAllForTool` remove the skipped entries of that tool and audience.
- [ ] 2.4 Print the number of skipped entries in `netclaw approvals list` and in its JSON output.
- [ ] 2.5 Report unknown members and skipped data in `ToolApprovalHygieneDoctorCheck` as one warning. Show names only. `--fix` keeps the data.

## 3. Authorization proof

- [ ] 3.1 Add shell approval catalog cases: an unknown member does not change coverage, an unknown kind asks in a chat, and an unattended run denies it.
- [ ] 3.2 Add a focused mutation target: the test must fail when an unknown `match` value reads as `TokenPrefix`.

## 4. netclaw.json

- [ ] 4.1 Change the tests that expect an error for an unknown key to expect a warning that names the key. Add a test with an unknown key and an invalid known value. Add tests that a key in colon form and a credential stay errors, and that a known key in another letter case gives no finding.
- [ ] 4.2 Return a warning from `ConfigSchemaDoctorCheck` when unknown keys are the only problem. List invalid known values first in an error.
- [ ] 4.3 Remove the unknown-key step from `SchemaFixResolver`, and the code in `DoctorFixService` that only that step needs. Keep the enum step and the default-value step.
- [ ] 4.4 Load and round-trip test: `doctor --fix` with another fix to apply keeps the unknown key.

## 5. Other typed files

- [ ] 5.1 Add extension data to `WebhookRouteConfig`, with a load, change, and save test.
- [ ] 5.2 Add extension data to `ReminderDefinition` and `BackgroundJobDefinition`, with the same test for each.
- [ ] 5.3 Add extension data to `PairedDevice`. Test the daemon registry and the wizard writer.
- [ ] 5.4 Add extension data to `BootstrapStateRecord` and `McpOAuthTokenSet`, with the same test for each.
- [ ] 5.5 Check each API response, tool result, and log line that contains one of these records. Prove with tests that unknown values do not appear.

## 6. Documents

- [ ] 6.1 Update the Configuration Schema Sync Rule in `CLAUDE.md`: unknown keys stay with a warning, `--fix` keeps them, and a limit on a grant needs a new `match` value.
- [ ] 6.2 Update `docs/architecture/tool-authorization.md` and the TA-13 row of the proof table.
- [ ] 6.3 Update the upgrade and rollback section of `docs/runbooks/tool-approval-gates.md`, `docs/runbooks/adding-a-channel.md`, and `docs/spec/configuration.md`.
- [ ] 6.4 Update the `netclaw-operations` skill and bump `metadata.version`.

## 7. Verification

- [ ] 7.1 Rollback proof: load a file with a future field and a future `match` value in this build. Change a grant. Check that the future data stays.
- [ ] 7.2 Run the test projects, the affected mutation gates, `dotnet slopwatch analyze`, and the header check.
- [ ] 7.3 Run the `approvals` smoke tape and the behavioral eval suite, because the skill content changes.
- [ ] 7.4 Run `openspec validate tolerant-file-readers --strict`.
