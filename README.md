# OpenPHD2 Multi-scope proxy

A multiplexing proxy for PHD2's JSON-RPC event API. It lets several imaging programs (N.I.N.A.,
SGP, APT, one per camera on a multi-scope mount) share **one** PHD2, and dithers only once **all**
of them asked, so no program's dither ruins another's exposure.

It drives PHD2 through [TianWen](https://github.com/SharpAstro/tianwen)'s PHD2 driver, but you do not
need TianWen to use it: it is one native program, and there is nothing to install. The
[releases](https://github.com/SharpAstro/openphd2-multiscope/releases) have it for Windows, Linux and macOS
(on Linux and macOS with a small library that has to stay beside it). The one for macOS can appear there some
time after the others.

## Usage

1. Start PHD2 as usual (with "Enable Server" on, the default) and connect its equipment.
2. Run `openphd2-multiscope`.
3. In each imaging program, point the PHD2 guider at port **4410** instead of 4400.

```
openphd2-multiscope [--phd2-host localhost] [--phd2-instance 1] [--listen 127.0.0.1] [--port 4410] [--shared-timeout 0]
```

| Option | Default | Meaning |
|---|---|---|
| `--phd2-host` | `localhost` | Where PHD2 runs |
| `--phd2-instance` | `1` | PHD2 instance (instance N listens on 4400 + N - 1) |
| `--listen` | `127.0.0.1` | Address to listen on; `0.0.0.0` for programs on other computers |
| `--port` | `4410` | Port the imaging programs connect to |
| `--shared-timeout` | `0` | Seconds a shared command waits for the other programs before acting anyway; 0 waits for all of them |

## What is shared, and how

The guider is shared, so a command one program sends can disturb the others. The proxy sorts the
commands into two kinds:

- **Shared: acts once every connected program asked** (or `--shared-timeout` passed): `dither`,
  `stop_capture`, `loop`, `set_paused` (pausing), `set_connected` (disconnecting). Each program gets
  its reply at once, as PHD2 would answer it; the events it waits for (`SettleBegin` ... `SettleDone`
  after a dither) arrive when the last program asks. A program that disconnects stops being waited for.
- **Immediate: acts at once**: `guide` (if PHD2 is already guiding, it only settles again),
  unpausing, connecting, and the queries `get_app_state`, `get_connected`, `get_pixel_scale`,
  `get_exposure`, `get_camera_frame_size`, `get_profiles`, `get_profile`.

Any other method gets a JSON-RPC "method not found" error straight away rather than no answer.

**Tip:** dither every N frames in each program so that they reach their dither at about the same
time (same exposure length, or a multiple), or a program whose exposure ended first waits for the
others, and may hit its own settle timeout. `--shared-timeout` bounds that wait.

## What is relayed

Every connected program receives PHD2's `Version` and `AppState` greeting, then `GuideStep` (in
guide-camera pixels), `Settling`, `SettleDone` and PHD2's other state events. Events whose fields
TianWen's driver does not report (`LockPositionSet`'s X/Y, `Alert`'s message) are relayed by name only.

If PHD2 goes away, because it was closed or crashed, or because it hangs and left a request without an
answer for 30 s, the proxy closes every program's connection, as PHD2 itself would, and tries every 5 s to
reach it again. Until then it takes no connections.

After PHD2 was started again, connect its equipment in PHD2. The proxy does not do that by itself, and a
program may not either: `get_connected` is answered with `true` as soon as the proxy has PHD2, so a program
that asks that first, as N.I.N.A. does, sees no need to connect anything.

## Building

Needs the .NET 10 SDK (10.0.403 or later; see `global.json`).

```
dotnet build
dotnet test --project src/OpenPHD2MultiScope.Tests
dotnet publish src/OpenPHD2MultiScope -c Release -r win-x64    # one native executable
```

With a clone of `tianwen` next to this one, the build uses TianWen.Lib's source; otherwise the
`SharpAstro.TianWen` package. `-c Release -p:UseLocalTianWen=false` builds against the package as CI does.

### End-to-end checks against a real PHD2

`tests/e2e/e2e.py` connects two clients to the proxy in front of a real PHD2 using its simulator
camera and mount, and checks the greeting, the queries, guiding, that a dither waits for both
clients and happens once, that a stop waits for both, and with `--close-phd2` that the proxy notices when
PHD2 is closed and comes back when it is started again. CI runs it on every push, before
publishing, through `tests/e2e/run.sh` (Linux: PHD2 on a virtual screen, with the profile in
`tests/e2e/phd2-simulator.cfg`), with the proxy as a native program like the released ones.

To run it by hand, start PHD2 with a simulator profile and "Enable Server" on, run the proxy, and:

```
python tests/e2e/e2e.py 4410
```

## License

GNU Affero General Public License, version 3 or later, see [LICENSE](LICENSE). TianWen has the same, and
is linked into the program. [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) names what else is, and
`SOURCE.txt` in each release archive says where the exact source of that build is, TianWen's included.
