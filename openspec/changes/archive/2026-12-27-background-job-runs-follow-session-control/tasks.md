## 1. Control rule

- [x] 1.1 Add the job delivery side to `TurnContext.CanControlChildRunOf`, and verify that `TurnContextChildControlTests` pass
- [x] 1.2 Keep `HasSameRequester` and `HasSameAuthority` unchanged, and verify that `TurnContextRequesterTests` and `ChildOwnerRelationPropertyTests` pass

## 2. Session behavior

- [x] 2.1 Prove with `ParkedJobChildControlSpecs` that a person cancels two waiting job runs, the pause ends, and the session is clean after a restart
- [x] 2.2 Prove each negative scenario of the specification in `ParkedJobChildControlSpecs` and `ChildOwnerActorSpecs`

## 3. Mutation gate

- [x] 3.1 Extend the span and the exact counts of `child-control` and `child-owner-and-report`, and verify that both gates kill every mutant

## 4. Documents

- [x] 4.1 Update the child ownership text, the table, and the examples in `docs/architecture/tool-authorization.md`
- [x] 4.2 Update the requester entry in `docs/spec/GLOSSARY.md` and the gate text in `TOOLING.md`

## 5. Verification

- [x] 5.1 Run the full `Netclaw.Actors.Tests`, `dotnet slopwatch analyze`, and `./scripts/Add-FileHeaders.ps1 -Verify`
- [x] 5.2 Run `openspec validate --specs`
