# Mindy

A terminal client for a satellite ground station. It talks to the ground station simulator ("the mock") supplied with
the assignment over its three TCP channels and sends two commands to the satellite: `PING` and `GET_METRIC`.

This is a proof of concept. Use it only against the supplied mock or another endpoint you are authorised to command.
It uses plain TCP (no TLS), handles one command at a time, and never retries or reconnects on its own.

## Prerequisites (Debian/Linux)

- **Docker** — required to run the mock. Install Docker Engine: <https://docs.docker.com/engine/install/debian/>.
- **.NET 10 SDK** — to build, run and test the client from source. Skip it if you only want to run the client in Docker
  (the tests need the SDK). On Debian, using Microsoft's package repository:

  ```bash
  sudo apt-get update && sudo apt-get install -y wget
  wget "https://packages.microsoft.com/config/debian/$(. /etc/os-release; echo $VERSION_ID)/packages-microsoft-prod.deb" -O packages-microsoft-prod.deb
  sudo dpkg -i packages-microsoft-prod.deb && rm packages-microsoft-prod.deb
  sudo apt-get update && sudo apt-get install -y dotnet-sdk-10.0
  ```

  Supported Debian versions and other install methods: <https://learn.microsoft.com/dotnet/core/install/linux-debian>.

## Start the mock

Load the image once, then start it. The ground station listens on `localhost`: command `5001`, ACK `5002`,
response `5003`.

```bash
docker load -i station-and-sat-mock-1.0.1.tar.gz
docker run --rm --name station-and-sat-mock -p 5001:5001 -p 5002:5002 -p 5003:5003 station-and-sat-mock
```

If a port is taken on your machine, map it to another one and tell the client, for example
`-p 6002:5002` for the mock and `--ack-port 6002` for the client.

## Run the client

From source (first run restores packages and builds):

```bash
dotnet run --project src/Mindy.Cli --                    # interactive session
dotnet run --project src/Mindy.Cli -- ping               # one command, then exit
dotnet run --project src/Mindy.Cli -- metric battery --json
dotnet run --project src/Mindy.Cli -- --help
```

With Docker only:

```bash
docker build -t mindy .
docker run --rm -it --network host mindy                 # interactive session
docker run --rm --network host mindy metric temperature  # one command
```

`--network host` works on Linux only. With Docker Desktop (macOS/Windows) drop it and pass
`--host host.docker.internal` to the client instead.

### Interactive session

`mindy` with no command connects to the station and shows a `mindy>` prompt:

| Command | Effect |
|---|---|
| `ping` | send `PING`, wait for `PONG` |
| `metric <name>` | read one metric: `temperature`, `battery`, `uptime`, `resets` (or the ids `1`–`4`) |
| `status` | counters, reply times and discarded station/satellite noise for the current session |
| `connect` | connect again after a failed start or a lost session (says "already connected" otherwise) |
| `help` | list the commands |
| `quit`, `exit` | leave; end of input and Ctrl+C at the prompt also leave |

Commands are case-insensitive. A new command can only be typed once the previous one has finished.
If the connection drops while idle, a notice is printed on stderr straight away (`session lost: … — type 'connect'`).

### One-shot commands

`mindy ping` and `mindy metric <name>` connect, send one command, print the result, and exit with a code from the
table below. `--json` prints the result as exactly one JSON object on stdout (one-shot only); option and parse errors
(exit 2) and internal errors (exit 1) print only to stderr; an unknown metric name is a command outcome and still
prints its JSON result.

### Options

All options work before or after the command. Durations are whole milliseconds.

| Option | Default | Meaning |
|---|---|---|
| `--host` | `127.0.0.1` | ground station host |
| `--command-port` | `5001` | command channel port |
| `--ack-port` | `5002` | ACK channel port |
| `--response-port` | `5003` | response channel port |
| `--connect-timeout-ms` | `5000` | budget for opening all three channels |
| `--write-timeout-ms` | `1000` | budget for writing one command frame |
| `--ack-timeout-ms` | `1000` | wait for the station ACK after the write; a miss is only recorded |
| `--response-timeout-ms` | `5000` | wait for the satellite reply after the write; must be ≥ the ACK timeout (see [What the mock does](#what-the-mock-does)) |
| `--shutdown-timeout-ms` | `2000` | wait for the channels to close on exit |
| `--json` | off | one-shot: print the result as one JSON object |
| `--verbose` | off | also write the log events as JSON lines on stderr |
| `--log-file` | see [Log file](#log-file) | write the log to this file instead of the default path |
| `--no-log-file` | off | write no log file (wins over `--log-file`) |
| `--log-frames` | off | also log every frame sent and received as hex (Trace level) |

Every value is checked before any socket is opened: ports 1–65535, a non-blank host, durations above 0 and at most
10 minutes. A bad value or a repeated option is a usage error (exit 2).

## Output

```
mindy> metric battery
✔ Battery voltage: 3712 mV
  ack 41 ms · reply 1.19 s · ground→satellite→ground 1.02 s (station clock)
mindy> metric 9
✖ Not sent: unknown metric '9' (use temperature, battery, uptime, resets)
mindy> ping
? Outcome unknown: no reply within 5 s (ACK received)
  PING is read-only; sending it again is safe.
```

(Values above are illustrative.) The symbol is coloured on a terminal; colour is off when stdout is redirected or
`NO_COLOR` is set.

### Outcomes

| Line | Meaning |
|---|---|
| `✔ PONG` / `✔ <metric>: <value> <unit>` | **Success.** The satellite answered this command (matched by correlation id, reply type and metric). |
| `✖ Satellite error: <name> (code n)` | The satellite answered with an error for this command: `UNKNOWN_METRIC` (1), `BAD_PACKET` (2), or an unrecognised code shown as a number. |
| `✖ Not sent: <reason>` | Nothing was written: invalid input, not connected, or Ctrl+C before the write started. |
| `? Outcome unknown: <cause> (ACK received / no ACK)` | The command may have reached the satellite, but no matching reply was accepted: no reply in time, the write failed, the session was lost, or Ctrl+C after the write began. |
| `✖ Connection failed: <channel> channel <host>:<port> — <reason>` | A channel could not be opened; nothing was sent. |

An ACK means only that the ground station radiated the command. It never counts as success; only the satellite's
reply does. That is why a command can end "outcome unknown" even with "ACK received". Both commands are read-only,
so sending one again after an unknown outcome is safe; each send uses a fresh sequence number and correlation id.

The session survives noisy links: a missing ACK is only recorded, a corrupt (bad-CRC) frame or a malformed or
unsolicited satellite packet is counted and skipped, and a reply that arrives after its command finished (late, or a
second copy) is logged and ignored. The session ends (all three channels close) only on: a channel closed by the
station; a socket failure, including a write that fails, times out or is interrupted; a frame with a bad magic,
version or length; an ACK frame with a non-empty payload; a stream that ends mid-frame; bytes sent by the station on
the command channel; or an internal error in a reader (see [docs/decisions.md](docs/decisions.md)).

### What the mock does

Observed in a sample of 160 commands against the supplied mock (not guarantees):

- replies arrive after 0.58 s (median) and 0.74 s (90th percentile); about 6% are delayed to 3.4–3.7 s (max 3.73 s),
  which is why the response timeout defaults to 5 s;
- about 20% of ACKs never arrive and about 9% of commands get no reply at all (these end "outcome unknown");
- about 4% of replies arrive twice (the second copy is logged as late);
- about 7% of response frames have a bad CRC (none seen on the ACK channel); they are discarded and counted as
  corrupt frames;
- every 10 s the satellite sends a packet of type `0x90` that the satellite protocol does not define; it is counted as
  unsolicited and not interpreted.

### Operational information

The second line of each answered command shows:

- **ack** — time from the end of the write to the station's ACK, measured by the client ("ack not seen" if none
  arrived before the result).
- **reply** — time from the end of the write to the satellite reply, measured by the client.
- **ground→satellite→ground** — from the station's antenna-send time (in the ACK) to the station's receive time
  (in the response frame), both stamped by the station's clock. Shown when both stamps exist.

`status` shows the current session:

```
session 3f2a91c0 · up 00:04:12 · commands 7 (ok 6, satellite error 0, unknown 1)
reply min/avg/max 0.98/1.12/1.31 s · ack timeouts 0 · unmatched replies 2 · missed response frames 1
unmatched acks 0 · unattributed errors 0 · invalid packets 0 · unsolicited packets 25 · corrupt frames 1
```

- **commands** — commands sent in this session (the write at least started), by outcome. Reply min/avg/max covers answered commands.
- **ack timeouts** — commands with no ACK within `--ack-timeout-ms`.
- **unmatched replies / unmatched acks** — station traffic that belongs to no command of this client (late replies
  to the command just finished are logged, not counted).
- **missed response frames** — gaps in the response channel's sequence numbers. A response frame discarded as
  corrupt also leaves a gap, so it is counted here as well as under corrupt frames.
- **unattributed errors** — satellite errors that name no command (correlation id 0).
- **invalid packets** — malformed satellite packets inside valid station frames (skipped; the session continues).
- **unsolicited packets** — well-formed satellite packets of a type the satellite protocol does not define (counted,
  not interpreted; the session continues).
- **corrupt frames** — station frames with a valid header but a bad CRC, on the ACK or response channel. The frame is
  discarded and the session continues; a reply carried in it is lost, so its command may end "outcome unknown".
  Any other frame error (bad magic, version or length) closes the session, since the next frame boundary cannot be
  trusted.

Counters start at zero on every connect. When not connected, `status` prints `not connected — type 'connect'`.

`--verbose` writes the same events as the [log file](#log-file) as JSON lines on stderr: every step from connect
attempt to teardown (connect attempts, channels connected/lost, state changes, frames sent and received with their
sequence and length, deadlines armed, ACK, ACK timeout, reply decoded, completion, reply timeout, commands rejected
before the write, unmatched/late/invalid/unsolicited traffic, discarded corrupt frames), with session id, channel,
sequence, correlation id and elapsed time where they apply. Raw frame bytes are logged only with `--log-frames`.

### Log file

Every run (interactive or one-shot) appends its log to a file, by default
`<local application data>/mindy/logs/mindy-<yyyyMMdd>.log` with the UTC date: `~/.local/share/mindy/logs/` on Linux
(`$XDG_DATA_HOME/mindy/logs/` when that is set). `--log-file <path>` writes elsewhere; `--no-log-file` turns it off.
The file gets Debug and above; `--log-frames` adds Trace lines with the hex bytes of every frame (these carry satellite
data, so they are off by default). In the interactive shell only the command word of each input line is logged, and
anything that is not a known command is logged as `unknown`, so typed text never reaches the file.

One JSON object per line (UTF-8, no BOM), e.g.:

```json
{"ts":"2026-12-06T09:00:57.4249906+00:00","level":"Debug","category":"Mindy.Core.Session.StationSession","eventId":31,"event":"FrameReceived","message":"Session 64ba55f3: Ack frame received, sequence 4107802243, 0 payload bytes, station time 1796547657422","props":{"SessionId":"64ba55f3","Channel":"Ack","Sequence":4107802243,"PayloadLength":0,"StationTimestampMs":1796547657422}}
```

`eventId` is stable (tools may key on it); `props` holds the structured values; an `exception` field is added when
there is one. Filter one session with e.g. `jq 'select(.props.SessionId == "64ba55f3")' mindy-20261206.log`.

- **Never slows or breaks the client.** Lines go through a bounded in-memory queue (10 000 lines) to one background
  writer. If the disk cannot keep up, new lines are dropped and a `{"event":"LogLinesDropped","count":N}` line records
  how many. If the file cannot be opened or written (bad path, permissions, disk full), one
  `warning: log file disabled: <reason>` line goes to stderr and the run continues with the same output and exit code.
- **Durable enough.** Each batch is flushed to the OS as it is written, and the file is flushed and closed on exit
  (within 2 s), so a crash loses at most the batch being written.
- **Bounded.** Before the file would exceed 10 MB it is renamed to `<file>.1` (replacing an older one) and a new file
  is started, so one day's log takes at most about 20 MB.
- **One writer per file.** A run holds its log file exclusively (on Linux an advisory lock that `tail -f` and other
  readers ignore), so two runs never mix or overwrite each other's lines. When another run already holds the default
  file (an interactive shell while you run a one-shot, say), the new run writes `mindy-<yyyyMMdd>-<pid>.log` next to
  it instead. An explicit `--log-file` that is in use gets the usual single warning.
- **Private.** On Linux a new file is created with mode `0600` and a new `logs` directory with `0700`.

In Docker the default path is inside the container and disappears with it; mount a directory instead, and run as
your own user, since the image runs as root and would otherwise leave a root-owned `0600` file you cannot read:

```bash
mkdir -p logs && docker run --rm -it --network host --user "$(id -u):$(id -g)" -v "$PWD/logs:/logs" mindy --log-file /logs/mindy.log
```

### Exit codes (one-shot)

| Code | Meaning |
|---|---|
| `0` | success |
| `1` | internal error (message on stderr only) |
| `2` | usage: bad arguments or option values, or an unknown metric — nothing sent |
| `3` | connection failed, or the session was lost before the write — nothing sent |
| `4` | the satellite reported an error |
| `5` | outcome unknown: no reply in time, write failed, or session lost after the write |
| `130` | interrupted by Ctrl+C (before the write: not sent; after: outcome unknown) |

The interactive shell exits `0` when you leave it (`2` for bad options).

### JSON (`--json`)

One object per run, camelCase fields, absent fields omitted, enum values in snake_case:

```json
{"outcome":"success","command":"metric","metric":"battery","sequence":7,"correlationId":9,"ackSeen":true,"ackTimedOut":false,"ackLatencyMs":41,"replyMs":1190,"stationRoundTripMs":1020,"value":3712,"unit":"mV"}
```

- `outcome`: `success`, `satellite_error`, `not_sent`, `outcome_unknown`, `connection_failed`
- `cause` (outcome unknown): `timeout`, `write_failed`, `session_lost`, `cancelled`
- `reason` (not sent): `not_connected`, `cancelled`, `invalid_command`
- `satelliteError`: `{"code":1,"name":"UNKNOWN_METRIC"}`
- `channel`: the channel that failed (connection failure)
- `detail`: a readable explanation when there is one, e.g. the unknown-metric message (`not_sent`/`invalid_command`),
  the unknown-outcome cause, or the connection-failure reason

Diagnostics and `--verbose` events go to stderr, so stdout parses on its own.

### Ctrl+C

| When | Result |
|---|---|
| At the prompt (idle) | the client closes the channels and exits |
| While connecting | the connect is abandoned and the client exits (one-shot: `Not sent: cancelled`, exit 130) |
| Before the write starts | `Not sent: cancelled`; nothing was transmitted |
| During the write | `Outcome unknown (cancelled)`; the session closes, since part of a frame may be on the wire |
| After the write, waiting for the reply | `Outcome unknown (cancelled)`; the session stays open and a later reply is logged as late |

## Tests

```bash
dotnet test
dotnet test --filter "FullyQualifiedName~SessionTimingTests"   # one class
dotnet test --filter "FullyQualifiedName~OneShot_Ping_Exit0"    # one test
```

The suite needs neither Docker nor the mock. It covers the station frame and satellite packet codecs (with the
interface documents' worked examples and vectors derived from the satellite source), the frame reader (split,
coalesced and malformed input), the session (matching, timeouts on a fake clock, write failures, cancellation,
corrupt-frame discard, unsolicited packets, session loss), the log file writer (concurrency, rotation, dropped lines,
unwritable paths, file mode) and the CLI end to end against a small fake ground station on loopback ports. The CLI
tests write their logs to temporary directories, never to your log directory.

## Verify against the mock

With the mock running (see [Start the mock](#start-the-mock)):

1. `dotnet run --project src/Mindy.Cli --` — the shell prints `connected (session …)`.
2. `ping` → `✔ PONG` plus a timing line.
3. `metric temperature`, `metric battery`, `metric uptime`, `metric resets` → four decoded readings with units.
4. `status` → `commands 5 (…)`, all in one session; with the mock some may end `unknown` (see [What the mock does](#what-the-mock-does)).
5. `quit` → exit code `0`.
6. Stop the mock and start it with the ACK port remapped:
   `docker run --rm --name station-and-sat-mock -p 5001:5001 -p 6002:5002 -p 5003:5003 station-and-sat-mock`,
   then `dotnet run --project src/Mindy.Cli -- ping --ack-port 6002` → `✔ PONG`, exit code `0`.

Observed results (2026-12-06, mock 1.0.1): one interactive session ran `ping`, all four metrics, three more pings and
`status` without reconnecting. 6 of 8 commands succeeded with replies in 0.46–0.68 s. One `ping` ended "outcome
unknown" with the ACK received, while a response frame with a bad CRC was discarded in the same window. Another ended
"outcome unknown" with no ACK. `status` showed 2 unsolicited packets and 1 corrupt frame. One-shot `ping`, `metric
battery` and `metric temperature --json` against a second mock with remapped ports all exited `0`.

## Design notes and limits

- [docs/decisions.md](docs/decisions.md) — decisions taken where the assignment or interface documents leave room,
  including the sequence-number startup policy, timeout defaults and what "outcome unknown" means.
- [docs/traceability.md](docs/traceability.md) — each requirement mapped to the test, mock step or file that shows it.

Limits: `PING` and `GET_METRIC` only; one command at a time; no TLS; no automatic reconnect, retry or replay.

### Layout

- `src/Mindy.Core` — library: station frame and satellite packet codecs, TCP transport, session and command outcomes.
- `src/Mindy.Cli` — the `mindy` executable: argument parsing, interactive shell, rendering, exit codes, log file.
- `tests/Mindy.Tests` — xUnit tests.
