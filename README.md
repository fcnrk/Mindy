# Mindy

A terminal client for a satellite ground station. It connects to the ground station over its three TCP channels
(command, ACK, response) and sends two commands to the satellite: `PING` and `GET_METRIC`. One command at a time;
no automatic retry or reconnect.

## Prerequisites (Debian/Linux)

- **Docker** — to run the ground station simulator: <https://docs.docker.com/engine/install/debian/>.
- **.NET 10 SDK** — to build, run and test from source (not needed to run the client in Docker):

  ```bash
  sudo apt-get update && sudo apt-get install -y wget
  wget "https://packages.microsoft.com/config/debian/$(. /etc/os-release; echo $VERSION_ID)/packages-microsoft-prod.deb" -O packages-microsoft-prod.deb
  sudo dpkg -i packages-microsoft-prod.deb && rm packages-microsoft-prod.deb
  sudo apt-get update && sudo apt-get install -y dotnet-sdk-10.0
  ```

## Start the simulator

```bash
docker load -i station-and-sat-mock-1.0.1.tar.gz
docker run --rm --name station-and-sat-mock -p 5001:5001 -p 5002:5002 -p 5003:5003 station-and-sat-mock
```

## Run the client

```bash
dotnet run --project src/Mindy.Cli --                    # interactive session
dotnet run --project src/Mindy.Cli -- ping               # one command, then exit
dotnet run --project src/Mindy.Cli -- metric battery --json
dotnet run --project src/Mindy.Cli -- --help
```

Or with Docker only (`--network host` is Linux-only; on Docker Desktop use `--host host.docker.internal` instead):

```bash
docker build -t mindy .
docker run --rm -it --network host mindy                 # interactive session
docker run --rm --network host mindy metric temperature  # one command
docker run --rm --network host -e MINDY_ACK_PORT=6002 mindy ping   # settings via environment
```

### Interactive session

| Command | Effect |
|---|---|
| `ping` | send `PING`, wait for `PONG` |
| `metric <name>` | read a metric: `temperature`, `battery`, `uptime`, `resets` (or `1`–`4`) |
| `status` | session counters and reply times |
| `connect` | reconnect after a failed start or a lost session |
| `help` | list the commands |
| `quit`, `exit` | leave (end of input and Ctrl+C at the prompt also leave) |

### Options

Options go before or after the command; durations are milliseconds. Values are checked before anything connects.
Every option can also be set with an environment variable named after it, e.g. `MINDY_HOST`, `MINDY_ACK_PORT`,
`MINDY_RESPONSE_TIMEOUT_MS`, `MINDY_JSON=true`; a flag on the command line wins over the variable. `--help` lists the
names.

| Option | Default | Meaning |
|---|---|---|
| `--host` | `127.0.0.1` | ground station host |
| `--command-port` / `--ack-port` / `--response-port` | `5001` / `5002` / `5003` | channel ports |
| `--connect-timeout-ms` | `5000` | time to open all three channels |
| `--write-timeout-ms` | `1000` | time to write one command |
| `--ack-timeout-ms` | `1000` | wait for the station ACK (a miss is only recorded) |
| `--response-timeout-ms` | `5000` | wait for the satellite reply |
| `--shutdown-timeout-ms` | `2000` | wait for the channels to close on exit |
| `--json` | off | one-shot: print the result as one JSON object on stdout |
| `--verbose` | off | also print the log events as JSON lines on stderr |
| `--log-file <path>` / `--no-log-file` | see [Log file](#log-file) | change or disable the log file |
| `--log-frames` | off | also log the bytes of every frame |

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

| Result | Meaning |
|---|---|
| `✔ …` | the satellite answered this command |
| `✖ Satellite error: <name> (code n)` | the satellite answered with an error (`UNKNOWN_METRIC`, `BAD_PACKET`) |
| `✖ Not sent: <reason>` | nothing was transmitted |
| `? Outcome unknown: <cause>` | the command may have reached the satellite, but no reply was accepted |
| `✖ Connection failed: …` | a channel could not be opened; nothing was sent |

An ACK only means the ground station transmitted the command; only the satellite's reply counts as success.

The timing line shows the ACK and reply times measured by the client, and the ground→satellite→ground time taken
from the station's own timestamps. `status` shows the session's command counts by outcome, reply min/avg/max, and
counters for unmatched, malformed or discarded traffic.

### Exit codes (one-shot)

| Code | Meaning |
|---|---|
| `0` | success |
| `1` | internal error |
| `2` | bad arguments or unknown metric — nothing sent |
| `3` | connection failed — nothing sent |
| `4` | the satellite reported an error |
| `5` | outcome unknown |
| `130` | interrupted by Ctrl+C |

### Ctrl+C

Ctrl+C cancels the command in progress: before it is written the result is `Not sent`, after that `Outcome unknown`.
At the prompt it exits.

## Log file

Every run appends JSON lines to `~/.local/share/mindy/logs/mindy-<yyyyMMdd>.log` (UTC date): connects, frames sent and
received, ACKs, replies, timeouts and results, each with its session id, sequence and correlation id. Frame bytes are
only logged with `--log-frames`, and typed input never is. Logging never blocks the client or changes its exit code;
if the file cannot be written you get one warning on stderr. On Linux the file is private to your user (`0600`). It
rotates at 10 MB, and a second run writing at the same time gets its own file.

In Docker, mount a directory and run as your own user:

```bash
mkdir -p logs && docker run --rm -it --network host --user "$(id -u):$(id -g)" -v "$PWD/logs:/logs" mindy --log-file /logs/mindy.log
```

## Tests

```bash
dotnet test
dotnet test --filter "FullyQualifiedName~SessionTimingTests"   # one class
dotnet test --filter "FullyQualifiedName~OneShot_Ping_Exit0"    # one test
```

The tests need neither Docker nor the simulator: they use in-memory streams, a fake clock and a small fake ground
station on loopback ports.

## More

- [docs/decisions.md](docs/decisions.md) — design decisions and their reasons.
- [docs/traceability.md](docs/traceability.md) — each requirement mapped to the test or check that shows it.
- Layout: `src/Mindy.Core` (protocol, transport, session), `src/Mindy.Cli` (the `mindy` executable),
  `tests/Mindy.Tests`.
