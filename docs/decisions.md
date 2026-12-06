# Decisions

Choices made where the assignment or the interface documents leave room. Requirement ids refer to
[traceability.md](traceability.md).

## Protocol and session

- **Random starting sequence number (OUT-002).** The station ignores a command whose sequence number it has seen
  among its last 10, so the counter starts at a random 32-bit value per run instead of 0. A collision is very unlikely
  (≈ 2·10⁻⁶ for 1000 commands) and would end "outcome unknown", never as a false success.
- **Correlation ids have their own counter and skip 0 (OUT-002, SAT-004).** The satellite uses 0 for errors it cannot
  attribute, so such an error is counted as "unattributed" and never completes a command.
- **Only a matching reply counts as success.** An ACK only means the station transmitted the command. Replies are
  matched by correlation id, reply type and metric.
- **Any frame error ends the session, a bad CRC included (GS-005).** The reader trusts the length field to find the
  next frame; if the CRC fails, that length may be corrupt too, so nothing after it can be trusted. The command waiting
  for a reply ends "outcome unknown" and the operator reconnects with `connect`. Malformed satellite packets inside a
  valid frame are only counted and skipped, since the frame around them is intact.
- **Undefined satellite packet types are counted as "unsolicited" (SAT-005)**, not as errors, and not interpreted.
- **The command channel is watched** so a dropped connection is noticed while idle, not at the next write (CON-003).
- **No automatic reconnect, retry or replay (CON-004).** A silent resend would hide an unknown outcome; the operator
  reconnects with `connect`.
- **Statistics are per connection** and reset on every connect.
- **Late ACKs and late replies** to the last command are logged, not counted as unmatched traffic.

## Timing

- **Defaults (TMO-001): connect 5 s, write 1 s, ACK 1 s, reply 5 s, shutdown 2 s.** The documented worst case for a
  reply is about 1 s, but replies were seen up to 3.7 s, so the reply timeout is 5 s. A missed ACK is only recorded.
  All are options in milliseconds.

## CLI

- **Metric names** `temperature`, `battery`, `uptime`, `resets`, or ids 1–4. Anything else is rejected before sending.
- **"Outcome unknown" says resending is safe (deviates from CLI-002).** Both commands are read-only, so repeating one
  cannot change the satellite; each resend gets a new sequence number.
- **Ctrl+C (SHD-001).** Before the write: not sent. During the write: outcome unknown and the session closes (part of a
  frame may be on the wire). After the write: outcome unknown and the session stays open. At the prompt or during
  `connect`: exit.
- **`--json` is for one-shot commands.** Usage and internal errors go to stderr only, so scripts check the exit code
  before parsing stdout.
- **A repeated option is a usage error** rather than silently taking the last value.
- **Environment variables (CFG-001).** Each option falls back to `MINDY_<FLAG>` (`--ack-port` → `MINDY_ACK_PORT`),
  mainly for Docker; precedence is flag, then variable, then default. An empty variable is ignored. A value that does
  not parse is a usage error naming the variable, checked before anything else (so it also blocks `--help`).
- **A "session lost" notice while idle** is printed on stderr without redrawing the prompt.

## Logging

- **A JSON-lines log file is on by default (OBS-001)**, one per UTC day, so what happened to a command can be checked
  afterwards. `--log-file` and `--no-log-file` change it.
- **Logging never affects the client.** One background writer does all disk I/O behind a bounded queue; if the file
  fails, one warning is printed and the client carries on with the same output and exit code.
- **One writer per file.** Concurrent runs would overwrite each other's lines on Linux, so each run locks its file and
  a second run falls back to `mindy-<date>-<pid>.log`.
- **Bounded and private (CFG-002).** The file rotates at 10 MB with one backup and is created `0600` on Linux. Frame
  bytes are logged only with `--log-frames`, and the shell logs only known command words, never typed text.
