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

## Model and tool calls per turn

The same meter exports two histograms when the session actor ends a turn with at least one model dispatch.

| Histogram | Value for one turn |
|---|---|
| `netclaw.session.turn.model_requests` | Main model dispatches, including new calls after a tool result or an empty reply. Provider retries inside one dispatch do not count separately. |
| `netclaw.session.turn.tool_calls` | Individual tool calls the model requested, including calls the actor refused. A text-only turn records zero. |

The first dispatch sets `origin`. Verified automation and system processes use `automation`. Other principals use `interactive`. A missing turn context uses `unknown`.
The `outcome` label distinguishes `completed` and `failed`. Each actor counts only its own work since activation.
A restart can discard an unfinished sample. Compaction and title generation use separate calls.

To find the mean requests per completed interactive turn, divide the histogram sum increase by its count increase.
Use the same time range and labels for both. The prompt request counter includes work from turns that can still be active.

## Built-in indexes and prefix reuse

Netclaw includes the tool, skill and memory indexes in the system prefix on each model call.
Each provider checks the current audience again. Changes to access or index content can break prefix reuse.
Other startup layers appear only at startup and after compaction.

Compare the second request with the first. Check provider cache hits, prefill time and total input tokens.
Repeated indexes consume context space. Providers can charge for those tokens even on a cache hit.
