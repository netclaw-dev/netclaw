# Session prompt diagnostics

The daemon measures each request that a session prepares for a model.
Enable OpenTelemetry to export counters from the `Netclaw.Prompts` meter.
For a local check, set the daemon log level to Debug and search for `prompt_estimate`.
The diagnostic payload contains counts and fixed labels. It omits content, fingerprints, tool names and identifiers.

| Counter | Meaning |
|---|---|
| `netclaw.session.prompt.tokens` | Estimated input by `component`. The components are `identity`, `context`, `tools`, `user`, `history` and `tool_results`. |
| `netclaw.session.prompt.injected_tokens` | New `skill_index` and `memory_recall` estimates. The input already includes these tokens. Do not add them twice. |
| `netclaw.session.prompt.prefix_tokens` | Estimated size of the unchanged sequence of complete tools and messages since the previous request in the actor. |
| `netclaw.session.prompt.requests` | Request count by `change`. Values identify the first changed component or `first`, `same`, `append` or `truncated`. |

The identity includes project instructions. Context includes the session block and startup layers.
The latest user message excludes system nudges. History includes older turns, nudges, assistant replies and tool calls.
A compaction can cause a prefix change. Actor recovery starts a new comparison.

Use the ratio of counter increases over the same interval to estimate the mean size per request.
For example, divide each component's token increase by the total request increase.
Compare the change counts with server prefill latency over the same interval.

The estimate uses four characters per token and the base64 size of media.
The comparison puts tool definitions before messages. It uses process-local hashes and stops at the first different item.
It cannot detect a partial match inside an item. Providers can change the order, template or content.
Use the inference server to measure actual tokens, cache hits and eviction.

## Test stable indexes on a server with a prefix cache

The first model call includes the tool, skill and memory indexes.
By default Netclaw omits these indexes on later calls until compaction.
That change occurs before the conversation history.
A prefix cache can then miss the rest of the previous request.

To test repeated indexes, set `Session:Tuning:RepeatStartupIndexes` to `true` and restart the daemon.
The default is `false`. Netclaw asks each built-in index for the current audience on every call.
If access or content changes, the next request reflects that change.
Other startup layers keep their original schedule.

Compare fresh sessions with the same prompts and model.
Check the second request, tool continuations and later turns separately.
Use provider cache hits, prefill time, total input and answer quality.
Each repeated index consumes context space. Providers can charge for these additional tokens.
Disable the option if the extra cost exceeds the benefit.
