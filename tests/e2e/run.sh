#!/usr/bin/env bash
# Runs the end-to-end checks on Linux, side by side: e2e.py, and nina.py with each version of N.I.N.A.'s client. Each has
# a virtual screen, a PHD2 on it (simulator profile) and a proxy in front of that of its own.
# Needs phd2, Xvfb, python3 and dotnet installed.
#
#   tests/e2e/run.sh <path to the openphd2-multiscope executable> <folder that nina/build.sh made> [logs dir]
#
# e2e.py closes its PHD2 in the end, which is started again here.
#
# Leaves a folder for each in the logs dir, with its own output, PHD2's logs, the proxy's output, and a picture of the
# screen as it was at the end, so a dialog PHD2 stopped on can be seen.
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
proxy_exe="$(realpath "$1")"
nina="$(realpath "$2")"
mkdir -p "${3:-e2e-logs}"
logs="$(realpath "${3:-e2e-logs}")"

lanes=() bin="$(mktemp -d)"
cleanup() {
  status=$?
  for pid in ${lanes[@]+"${lanes[@]}"}; do kill "$pid" 2>/dev/null || true; done
  rm -rf "$bin"
  exit "$status"
}
trap cleanup EXIT

wait_port() { # port seconds
  for _ in $(seq "$2"); do
    (exec 3<>"/dev/tcp/127.0.0.1/$1") 2>/dev/null && return 0
    sleep 1
  done
  echo "nothing listening on port $1 after $2 s" >&2
  return 1
}

# N.I.N.A. looks for a program named phd2 before it connects to one on the same computer. The one that is installed is a
# script, which sets this path and runs phd2.bin.
installed="$(command -v phd2)"
ln -s "$installed.bin" "$bin/phd2"
phd2_libs="$(dirname "$(dirname "$installed")")/lib/phd2"

lane() ( # name instance script arguments...
  name=$1 instance=$2
  shift 2
  phd2_port=$((4399 + instance)) proxy_port=$((4409 + instance)) display=":$((98 + instance))"
  log="$logs/$name"
  mkdir -p "$log/home" # PHD2 has its settings and its logs there
  cp "$here/phd2-simulator.cfg" "$log/home/.PHDGuidingV2$([ "$instance" = 1 ] || echo "-instance$instance")"

  xvfb_pid= phd2_pid= proxy_pid= checks_pid=
  finish() {
    if command -v import >/dev/null; then import -display "$display" -window root "$log/screen.png" 2>/dev/null || true; fi
    kill $checks_pid $proxy_pid $phd2_pid $xvfb_pid 2>/dev/null || true
  }
  trap finish EXIT
  start_phd2() {
    HOME="$log/home" DISPLAY="$display" LD_LIBRARY_PATH="$phd2_libs" "$bin/phd2" -i "$instance" >>"$log/phd2.out" 2>&1 &
    phd2_pid=$!
  }

  Xvfb "$display" -screen 0 1280x1024x24 >"$log/xvfb.out" 2>&1 &
  xvfb_pid=$!
  sleep 2
  start_phd2
  wait_port "$phd2_port" 60
  "$proxy_exe" --phd2-instance "$instance" --port "$proxy_port" >"$log/proxy.out" 2>&1 &
  proxy_pid=$!
  timeout 600 python3 "$@" "$proxy_port" "$phd2_port" >"$log/checks.out" 2>&1 &
  checks_pid=$!

  # Whichever ends first. When that is PHD2, e2e.py has closed it and waits for it to be back.
  ended=
  wait -n -p ended "$phd2_pid" "$checks_pid" && status=0 || status=$?
  if [ "$ended" = "$phd2_pid" ]; then
    start_phd2
    wait "$checks_pid" && status=0 || status=$?
  fi
  checks_pid=
  exit "$status"
)

names=(e2e nina-3.2 nina-3.3)
lane e2e 1 "$here/e2e.py" --close-phd2 & lanes+=($!)
lane nina-3.2 2 "$here/nina.py" "$nina/3.2/nina-client.dll" & lanes+=($!)
lane nina-3.3 3 "$here/nina.py" "$nina/3.3/nina-client.dll" --calibrate & lanes+=($!)

failed=0
for i in "${!names[@]}"; do
  wait "${lanes[$i]}" && result="passed" || { result="FAILED"; failed=1; }
  printf '\n===== %s: %s\n' "${names[$i]}" "$result"
  cat "$logs/${names[$i]}/checks.out" 2>/dev/null || true
done
exit "$failed"
