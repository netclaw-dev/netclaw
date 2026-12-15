## ADDED Requirements

### Requirement: A silent tool loop checks in with the person

The system SHALL measure silence for each parent session turn. Silence is the time in a turn since the person last saw output from that turn. At the start of a turn, the silence clock starts at zero.

Person-visible output SHALL reset the silence clock. Person-visible output is one of these items:

- model text that the session posts with tool calls or as the reply
- an approval prompt that the session posts
- a file that the session sends to the channel

Time while an approval of the turn is pending SHALL NOT count as silence. The clock SHALL start again from zero when the approval is resolved.

After a status-line threshold of silence (default 5 minutes), the system SHALL post a Netclaw status line to the turn's channel. It SHALL post another status line after each further status-line threshold of silence. The status line SHALL contain the elapsed time of the turn, the count of tool calls in the turn, and the latest step. The latest step SHALL be the `_rationale` metadata of the latest tool call, after secret redaction and truncation, or the tool name when the call has no rationale. The status line SHALL NOT contain tool arguments or tool results. The status line SHALL NOT enter the model history. It SHALL NOT count as model text for reminder or reply rules. A status line SHALL restart the status-line cadence. It SHALL NOT reset the silence clock.

When person input joins a running turn, the system SHALL post a status line at once, unless the turn posted person-visible output or a status line in the last minute.

After a withdrawal threshold of silence (default 20 minutes), the system SHALL withdraw tools for the next model request:

- The request SHALL keep the tool definitions and SHALL set the tool mode to none.
- The request SHALL include a model-facing nudge. The nudge SHALL tell the model to stop the tool work, to tell the person what it found, and to name the work that did not finish.
- If the response contains tool calls, the system SHALL NOT dispatch any of them. It SHALL NOT make another model request for the turn.
- If the response contains text, the turn SHALL complete with that text as the reply.
- If the response contains no text, the system SHALL post a Netclaw fallback line, and the turn SHALL complete. The fallback line SHALL tell the person that the work stopped after the silence limit, and that a reply continues the work.
- The system SHALL NOT emit an error output, record a failed turn, or report an error category for this end.

Tool withdrawal SHALL NOT grant authority, skip authorization, or run a tool. A provider that ignores the tool mode SHALL NOT cause a tool call to run in a withdrawn-tools response.

The silence budget SHALL NOT depend on the count of tool rounds. A turn that posts person-visible output at least once in each withdrawal threshold SHALL NOT have its tools withdrawn, whatever its count of rounds.

Child runs SHALL NOT measure silence. The silence clock is actor-local to the live session owner. Process recovery SHALL start a new clock.

#### Scenario: A silent loop gets a status line

- **GIVEN** a person sends a message in a Slack thread
- **AND** the model makes tool calls without text for 5 minutes
- **AND** no approval is pending
- **WHEN** the next tool batch completes
- **THEN** the thread shows a Netclaw status line with the elapsed time, the tool call count, and the latest rationale
- **AND** the model history does not contain the status line

#### Scenario: Model text resets the silence clock

- **GIVEN** the model makes tool calls for 4 minutes
- **AND** the model then posts "Checking the billing code now." with a tool call
- **WHEN** 4 more minutes pass with tool calls and no text
- **THEN** the system posts no status line

#### Scenario: A pending approval does not count as silence

- **GIVEN** the model makes tool calls without text for 3 minutes
- **AND** the session posts an approval prompt
- **WHEN** the person answers the prompt 30 minutes later
- **THEN** the session posts no status line for the approval wait
- **AND** the session does not withdraw tools because of the approval wait

#### Scenario: A follow-up message gets a status line at once

- **GIVEN** a turn makes tool calls without text for 2 minutes
- **WHEN** the person sends "hmm?" in the same thread
- **THEN** the thread shows a Netclaw status line before the next model request

#### Scenario: Status lines do not delay tool withdrawal

- **GIVEN** a turn gets status lines at 5, 10, and 15 minutes of silence
- **AND** the model writes no text
- **WHEN** silence reaches 20 minutes
- **THEN** the next model request sets the tool mode to none
- **AND** it includes the stop-and-report nudge

#### Scenario: A withdrawn-tools response with text ends the turn with that text

- **GIVEN** the session withdrew tools for a model request
- **WHEN** the model replies with a summary and no tool calls
- **THEN** the session posts the summary as the reply
- **AND** the turn completes without an error

#### Scenario: A tool call in a withdrawn-tools response does not run

- **GIVEN** the session withdrew tools for a model request
- **AND** the provider ignores the tool mode
- **WHEN** the model replies with a `shell_execute` call and no text
- **THEN** the session dispatches no call
- **AND** the session makes no other model request
- **AND** the thread shows the Netclaw fallback line
- **AND** the turn completes without an error

#### Scenario: A long useful task with progress text keeps its tools

- **GIVEN** a task needs 60 tool rounds over 40 minutes
- **AND** the model posts a short progress note every 10 minutes
- **WHEN** the task continues
- **THEN** the session does not withdraw tools
- **AND** it posts no status line

#### Scenario: A fast tool loop past the former iteration limit keeps its tools

- **GIVEN** a model makes 12 distinct tool rounds in 1 minute and then answers
- **WHEN** the turn runs
- **THEN** the session does not withdraw tools
- **AND** it posts no status line
