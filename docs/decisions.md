# Decision log

Decisions taken where the assignment or the interface documents leave room. Each entry: decision — why — consequence.
Requirement ids refer to [traceability.md](traceability.md).

## Protocol and session

**Random starting sequence number, not persisted (OUT-002).**
The station command sequence starts at a cryptographically random 32-bit value per process and increments modulo 2³²,
also across reconnects. — The station remembers the last 10 sequence numbers it transmitted (until the station
restarts) and only ACKs a repeat without sending it to the satellite. A client that always started at 0 would hit that
memory after every restart. With a random start, a run of *n* commands collides with the 10 remembered numbers with
probability about 10·n / 2³² (≈ 2·10⁻⁶ for 1000 commands). Persisting the counter would remove even that, but needs
state on disk, which is out of scope. — If a collision happens, the command gets an ACK and no reply and ends
"outcome unknown"; it is never reported as a success.

**Separate correlation-id counter, random start, skips 0 (OUT-002, SAT-002, SAT-004).**
The satellite correlation id has its own counter, independent of the station sequence. — The satellite uses id 0 for
errors it cannot attribute to a command, so 0 is never allocated (also at wrap-around); the random start makes it
unlikely that a stray reply from an earlier client run matches a new command. — An error with id 0 is counted as
"unattributed" and never completes a command.

**A bad-CRC frame is discarded; other outer frame errors end the session; inner packet errors are skipped (GS-005, SAT-005).**
A station frame with a valid magic, version and length but a bad CRC, on the ACK or response channel, is dropped
without using its payload, counted as a `corrupt frame`, and reading continues. A bad magic, version or length, a
non-empty ACK payload or EOF mid-frame closes all three channels. A malformed satellite packet inside a valid station
frame is counted and skipped. — The header and length were valid, so the whole bad-CRC frame has been consumed and the
reader is still at a frame boundary; the next frame parses cleanly. Against the mock, about 7% of response frames
(observed in a sample of 160 commands) carry a bad CRC while the satellite packet inside is intact; ending the session
on each would make the client unusable. After a header error, by contrast, the next frame boundary is unknown, and
scanning for the next magic could resynchronise on payload bytes. An inner error leaves the outer stream intact. — A
reply carried in a discarded frame is lost: its command ends "outcome unknown" at its deadline. The operator types
`connect` after a header error; corrupt frames and inner errors show up in `status` while the command keeps waiting
within its original deadline.

**Well-formed packets of an undefined type are "unsolicited", not invalid (SAT-005).**
A satellite packet that passes sync, length and checksum but whose type the satellite protocol does not define (not
PONG, METRIC_RESPONSE or ERROR, and not an echoed command type) is counted as `unsolicited packets`, logged with its
type and length, and not interpreted. — The mock's satellite sends such a packet (type `0x90`, a 4-byte little-endian
counter that rises by 10 every 10 s) every 10 s. It is well-formed traffic the protocol documents do not describe, not
corruption; guessing its meaning would invent protocol. — It never completes a command and does not raise
`invalid packets`; response-sequence continuity still counts its frame.

**The command socket is watched (CON-003).**
A third reader reads the command channel only to notice a close or error; any byte received there is a protocol error.
— The station never sends on that channel, so without a reader a dropped command channel would only be noticed at the
next write. — Losing any channel is reported at once, even while idle.

**No automatic reconnect, retry or replay (CON-004).**
— Required by the assignment, and a silent resend would hide an unknown outcome. — After a loss the interactive
operator types `connect`; a one-shot run exits with code 3 or 5.

**Each connection has its own statistics.**
Counters start at zero on every connect; `status` shows the current session, or `not connected` when there is none.
— Mixing sessions would blur what the current link is doing. — A command that finishes after a reconnect is counted
in its own (old) session, never in the new one.

**A late ACK is logged, not counted as unmatched.**
An ACK that arrives after its command's reply still matches that command (the station forwards ACK and reply
independently). The same holds for a reply to the command that just finished (after a timeout or Ctrl+C). — Neither
is foreign traffic. — Both appear in `--verbose` logs; `unmatched acks` / `unmatched replies` count only traffic that
belongs to no command of this client.

**Busy result (library only).**
`StationSession.SendAsync` returns `Busy` ("Busy: another command is in flight") to a second caller while a command
is pending (OUT-001). — The library must enforce one command at a time on its own. — The CLI cannot produce it: the
shell waits for each command and a one-shot run sends one command.

## Timing

**Timeout defaults: connect 5 s, write 1 s, ACK 1 s, response 5 s, shutdown 2 s (TMO-001).**
Derivation of the nominal worst-case reply time: station forwards the command ≤ 100 ms after receiving it, about
125 ms uplink to geostationary orbit, satellite processing chain ≤ 500 ms, about 125 ms downlink, station relays the
reply ≤ 100 ms after receiving it: ≈ 950 ms, so about 1 s. The first default (3 s) was three times that. Measured
against the mock (observed in a sample of 160 commands): median reply 0.58 s, 90th percentile 0.74 s, but about 6% of
replies delayed to 3.4–3.7 s (max 3.73 s). A 3 s timeout turned those into "outcome unknown" followed by a late reply,
so the response default is 5 s: above the observed maximum with margin for host and Docker scheduling. The ACK is due
within 100 ms; 1 s leaves margin and only records a miss (about 20% of ACKs never arrive from the mock). Connect and
write budgets are local TCP operations with generous slack. — Every value is an option (`--*-timeout-ms`) in whole
milliseconds; response must be at least ACK. The defaults live in one place (`StationOptions`); the CLI help derives
from it.

## CLI behaviour

**Metric names: `temperature`, `battery`, `uptime`, `resets`, or ids 1–4.**
— Short, typeable names; the numeric ids match the satellite's metric ids. — Anything else is rejected locally with
nothing sent (exit 2).

**"Outcome unknown" says resending is safe (deviation from requirement CLI-002).**
CLI-002 asks the unknown-outcome text to warn against blind resubmission. Mindy instead prints
"PING/GET_METRIC is read-only; sending it again is safe." — Both commands only read; repeating one cannot change the
satellite. Each resend uses a new sequence number, so the station's duplicate memory does not swallow it. — The
operator still sees the cause and the ACK status; a future state-changing command would need the stricter wording.

**Ctrl+C semantics (reading of SHD-001).**
Idle: close the channels and exit. Before the write starts: `Not sent: cancelled`. During the write: outcome unknown
(cancelled) and the session closes, because part of a frame may be on the wire. After the write: outcome unknown
(cancelled), the session stays open, and a later reply is logged as late. One-shot runs exit 130 in all these cases.
— SHD-001 asks Ctrl+C to stop and clean up; for a command already transmitted, keeping a healthy session open costs
nothing and avoids a reconnect. — To leave after cancelling a command, press Ctrl+C again at the prompt.

**Ctrl+C during an interactive `connect` quits the shell.**
The connect uses the shutdown token, not a per-command token. — A stuck connect is the moment an operator most wants
out; there is no command to cancel yet. — The shell exits 0 with nothing sent.

**An idle "session lost" notice goes to stderr without reprinting the prompt.**
— It is printed from a reader thread while the shell waits on input; redrawing the prompt from there would interleave
with the user's typing. A loss during a command is printed after that command's result. — The `mindy>` prompt may
appear above the notice; pressing Enter shows it again.

**`--json` applies to one-shot commands only.**
The interactive shell ignores it. — JSON is for scripts, which use one-shot runs; mixing JSON results with prompts
would not parse. — `mindy --json` starts a normal interactive session.

**Usage errors and internal errors print only to stderr, also with `--json`.**
"Exactly one JSON document on stdout" covers command outcomes (including an unknown metric name) and connection
failures. Option, parse and validation errors (exit 2) and internal errors (exit 1) write nothing to stdout. — These
happen before or outside a command: a bad command line is not a result, and an internal error is a bug; inventing
JSON shapes for them would suggest a protocol outcome. — Scripts must check the exit code before parsing stdout.

**A repeated option is a usage error (exit 2).**
`--ack-port 1 --ack-port 2` is rejected by the parser. — Taking the last value silently could connect to the wrong
port. — The message names the option.

**Durations are whole-millisecond options (`--ack-timeout-ms` etc.).**
— One unit for every duration, no unit parsing. — Values above 10 minutes, zero or negative are rejected.

## Logging

**A JSON-lines log file is written by default (OBS-001).**
Every run appends to `<local application data>/mindy/logs/mindy-<yyyyMMdd UTC>.log` (`~/.local/share/mindy/logs/` on
Linux, resolved even before that folder exists) at Debug level: every step from connect attempt to teardown, with
stable event ids and the session id on every session event. `--log-file` overrides the path, `--no-log-file` turns it
off (and wins over `--log-file`), `--verbose` also mirrors the events to stderr. — An operator asking "what happened
to that command?" after the fact needs a record without having rerun with a flag; one file per UTC day keeps runs
together and easy to find. If the OS reports no local application data folder, the client warns once on stderr and
runs without a file. — The file grows by a few KB per command; rotation bounds it (below).

**Logging never changes what the client does.**
Loggers only format a line and queue it; one background task owned by the run does all disk I/O and is awaited
(bounded to 2 s) on exit after the session has stopped, so shutdown events are written. The queue holds 10 000 lines;
when full, new lines are dropped and counted, and a `LogLinesDropped` line reports the count. Any failure to open,
write or rotate the file prints one `warning: log file disabled: <reason>` on stderr and turns the file off; output,
results and exit codes are unchanged. A formatting error loses that line only. — A diagnostics feature that can block
a command, crash the client or change an exit code would be worse than none. — Under a disk that stalls for more than
2 s at exit, the unwritten tail is lost (one warning says so).

**Flush per batch, rotate at 10 MB, one backup.**
Each drained batch is flushed to the OS (not fsync'd); before the file would exceed 10 MB it is renamed to `<file>.1`
(replacing an older one) and reopened. — Per-batch flushing means a crash loses at most the batch in flight without
paying an fsync per line; one backup bounds disk use at about 20 MB per day while keeping the most recent history. —
On Windows a rename fails while another process holds the file open without delete sharing; that disables the file
with the usual single warning.

**One writer per log file; a busy default file falls back to a per-process name.**
Each run opens its log file exclusively: `FileShare.None` on Linux (an advisory `flock`), `FileShare.Read` on Windows
(which already refuses a second writer). When the default per-day file is held by another run, the new run retries
once with `mindy-<yyyyMMdd>-<pid>.log` in the same directory; an explicit `--log-file` that is in use is disabled with
the single warning. Rotation closes, renames and reopens the file under the same exclusive mode. — On Linux .NET's
append mode is one seek to the end, not `O_APPEND`, so two runs sharing a file write at stale offsets and overwrite
each other's lines (reproduced in the .NET 10 SDK container); a shell left open while a one-shot runs is the common
case. An explicit path is a deliberate choice, so the client does not silently write somewhere else. — Readers
(`tail -f`, `jq`) are unaffected on Linux; a log split across two files carries the session id on every line. If a
third run grabs the default file in the instant of a rotation, the rotating run cannot reopen it and disables its log
with one warning.

**Private file, no payloads by default (CFG-002).**
On Linux a new log file is created with mode `0600` and a new `logs` directory with `0700`. Raw frame bytes are
logged only with `--log-frames` (Trace level, as hex); the interactive shell logs only a known command word (`ping`,
`metric`, `status`, `connect`, `help`, `quit`, `exit`) or `unknown`, never typed text. In Docker the README runs the
image as the invoking user (`--user "$(id -u):$(id -g)"`) so the mounted log is readable on the host. — Logs outlive
the run and may be copied around; frames carry satellite data and a typed line may carry anything. — An existing file
keeps its mode; the operator owns files they created.
