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

1. Start PHD2 as usual (with "Enable Server" on, the default).
2. Run `openphd2-multiscope`, on the computer that the imaging programs run on.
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

- **Shared: acts once every program asked** (or `--shared-timeout` passed): `dither`,
  `stop_capture`, `loop`, `set_paused` (pausing), `set_connected` (disconnecting). Each program gets
  its reply at once, as PHD2 would answer it; the events it waits for (`SettleBegin` ... `SettleDone`
  after a dither) arrive when the last program asks. `stop_capture` and `loop` wait for nobody where PHD2
  guides for nobody.
- **Immediate: acts at once**: `guide`, unpausing, connecting, `find_star`, `set_profile`, and every
  query (`get_...`). The answer is PHD2's own. None of these disturbs the others: if PHD2 is already
  guiding, `guide` only settles again, without the new calibration that a program may ask for with it.
  PHD2 itself refuses `find_star` while it guides, and `set_profile` while its equipment is connected.

Any other method, such as `clear_calibration`, `set_exposure` or `set_lock_shift_params`, would change the
guiding under the other programs. It gets an error straight away; set such things in PHD2 itself.

PHD2 takes one start of the guiding at a time. A program that asks for it while another's is under way
joins that one: they calibrate and settle together.

**Dither at about the same time** in each program (same exposure length, or a multiple). A program whose
exposure ended first waits for the others, and after its own settle timeout it gives up and goes on. The
dither then comes in the middle of its next exposure. So set that timeout longer than the longest exposure of
the other programs.

**A program that is done is not waited for.** That is one that disconnected, or that asked to stop guiding: the
others guide and dither on without it, until it uses the guiding again. One that only falls silent is waited
for, for ever if need be. So have every sequence end with stopping the guiding, or `--shared-timeout` bound the
wait: the shared command then happens anyway, whatever it does to the exposures of the others.

When PHD2 has stopped since, and guides again for others, to ask for its state counts as using the guiding, too:
N.I.N.A. asks nothing more when it goes on with a guiding that it finds. So a program that shows PHD2's state all
the time has to disconnect to be done.

### How the proxy tells programs apart

By the process at the other end of a connection, since N.I.N.A. up to 3.2 opens a new connection for every
request. It can see that only on the computer it runs on itself, and not on macOS. Elsewhere it takes each
connection for a program of its own, and still knows a N.I.N.A. up to 3.2 by the connection that it only listens
on. Only two of those on one other computer look the same: the proxy then waits for ever rather than dither into
an exposure, and says so in its log. Run it on that computer.

Programs that reach the proxy through one relay on its computer, such as an ssh tunnel, are one program to it. They
do not wait for each other, and one's dither comes in the middle of the other's exposure. Have them connect to the
proxy directly (`--listen 0.0.0.0`).

### N.I.N.A.

3.2 and the nightlies of 3.3 were tested, by their own PHD2 client code in front of a real PHD2 (see
[below](#end-to-end-checks-against-a-real-phd2)), not as the whole program. In particular:

- N.I.N.A. connects PHD2's equipment by itself when its guider connects.
- "Settle Timeout" is the one to set longer than the other programs' exposures. N.I.N.A. waits 10 s more than that.
- Its "Stop Guiding" waits until PHD2 has stopped, so until all the other programs have asked for it, too. For that
  reason leave "AF Disable Guiding" and "Disable guiding during filter change" off: they stop the guiding for a moment.
  When you cancel a sequence during that wait and start it again, the others dither and stop without it until its own
  first dither.
- When it goes to select a guide star, after a meridian flip, and PHD2 already guides for another program, it shows
  "could not find star", and goes on with the star that PHD2 guides on.
- Tracking a comet by shifting PHD2's lock position does not go through the proxy.

Other programs, such as SGP and APT, were not tried so far.

## What is relayed

Every connected program receives PHD2's `Version` and `AppState` greeting, then `GuideStep` (in
guide-camera pixels), `Settling`, `SettleDone` and PHD2's other state events. Events whose fields
TianWen's driver does not report (`LockPositionSet`'s X/Y, `Alert`'s message) are relayed by name only.

If PHD2 goes away, because it was closed or crashed, or because it hangs and left a request without an
answer for 30 s, the proxy closes every program's connection, as PHD2 itself would, and tries every 5 s to
reach it again. Until then it takes no connections.

A PHD2 that was started again does not have its equipment connected. The proxy leaves that to the programs:
N.I.N.A., for one, looks for it when its guider connects.

## Building

Needs the .NET 10 SDK (10.0.403 or later; see `global.json`).

```
dotnet build
dotnet test --project src/OpenPHD2MultiScope.Tests
dotnet run --project src/OpenPHD2MultiScope.Tests -- -explicit only    # those that ask the system, too
dotnet publish src/OpenPHD2MultiScope -c Release -r win-x64    # one native executable
```

With a clone of `tianwen` next to this one, the build uses TianWen.Lib's source; otherwise the
`SharpAstro.TianWen` package. `-c Release -p:UseLocalTianWen=false` builds against the package as CI does.

### End-to-end checks against a real PHD2

Two scripts use the proxy in front of a real PHD2 with its simulator camera and mount:

- `tests/e2e/e2e.py` connects two plain clients, and checks the greeting, the queries, guiding, that a dither
  waits for both clients and happens once, that a stop waits for both, and with `--close-phd2` that the proxy
  notices when PHD2 is closed and comes back when it is started again.
- `tests/e2e/nina.py` runs a night of two N.I.N.A.s: they connect and start at the same time, one dithers more
  often than the other and is done later, flips its mount, and the other comes back. They are N.I.N.A.'s own PHD2
  client, built by `tests/e2e/nina/build.sh` from N.I.N.A.'s files as they are at a given commit, with stubs for
  what those need of the rest of N.I.N.A.

CI runs both on every push, before publishing, through `tests/e2e/run.sh` (Linux: PHD2 on a virtual screen, with
the profile in `tests/e2e/phd2-simulator.cfg`), `nina.py` once for the release of N.I.N.A. and once for a nightly, and
with the proxy as a native program like the released ones.

To run them by hand, start PHD2 with a simulator profile and "Enable Server" on, run the proxy, and:

```
python tests/e2e/e2e.py
tests/e2e/nina/build.sh nina
python tests/e2e/nina.py nina/3.2/nina-client.dll
```

## License

GNU Affero General Public License, version 3 or later, see [LICENSE](LICENSE). TianWen has the same, and
is linked into the program. [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) names what else is, and
`SOURCE.txt` in each release archive says where the exact source of that build is, TianWen's included.
