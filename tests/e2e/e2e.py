"""Two imaging programs, with one connection each, against openphd2-multiscope: greeting, queries, guiding, a shared dither, a shared stop.

Needs a running PHD2 whose profile uses the simulator camera and mount (see phd2-simulator.cfg), and
the proxy in front of it. Exits non-zero when any check fails, so CI can gate on it.

    python e2e.py [proxy-port] [phd2-port] [--close-phd2]      # default 4410 and 4400

--close-phd2 also closes PHD2 at the end, and waits a minute for it to be started again, as run.sh does.
"""
import sys, time
from phd2client import Client, check, program, summary


def main():
    ports = [int(arg) for arg in sys.argv[1:] if not arg.startswith("--")]
    port, phd2_port = ports + [4410, 4400][len(ports):]

    a, b = program("A", port), program("B", port)
    time.sleep(1)
    check("greeting is Version then AppState", a.event_names()[:2] == ["Version", "AppState"])
    greeting = a.events()[:2]
    check("greeting has PHD2's real version", greeting[0].get("PHDVersion") not in (None, "", "Unknown"))
    check("greeting state agrees with get_app_state", greeting[1].get("State") == a.call("get_app_state").get("result"))
    print("profiles:", a.call("get_profiles"), flush=True)
    check("what could disturb the others -> error -32601", a.call("set_lock_position", [100, 100]).get("error", {}).get("code") == -32601)
    check("set_connected succeeds", "error" not in a.call("set_connected", [True]))
    check("equipment connected", a.call("get_connected").get("result") is True)
    print("pixel scale:", a.call("get_pixel_scale"), "exposure:", a.call("get_exposure"), flush=True)

    # The first guide on a fresh profile calibrates the simulator first, hence the long wait.
    settle = {"pixels": 1.5, "time": 3, "timeout": 60}
    check("guide accepted", "error" not in a.call("guide", [settle, False]))
    check("guiding settles (SettleDone on B too)", b.wait_event("SettleDone", timeout=240) and settled(b))
    time.sleep(3)
    check("GuideStep relayed", "GuideStep" in b.event_names())
    steps = b.events("GuideStep")
    check("GuideStep carries pixel distances", bool(steps) and "RADistanceRaw" in steps[-1] and "DECDistanceRaw" in steps[-1])

    mark_a, mark_b = a.mark(), b.mark()
    check("A's dither acknowledged", a.call("dither", {"amount": 3, "raOnly": False, "settle": settle}).get("result") == 0)
    time.sleep(4)
    check("no dither yet after A alone", "SettleBegin" not in a.event_names(mark_a))
    check("B's dither acknowledged", b.call("dither", [3, False, settle]).get("result") == 0)
    check("dither happened: A sees SettleDone", a.wait_event("SettleDone", after=mark_a, timeout=90) and settled(a, mark_a))
    check("dither happened: B sees SettleDone", b.wait_event("SettleDone", after=mark_b, timeout=90) and settled(b, mark_b))
    check("exactly one dither (one SettleBegin)", a.event_names(mark_a).count("SettleBegin") == 1)

    mark_a = a.mark()
    a.call("stop_capture")
    time.sleep(3)
    check("A alone cannot stop guiding",
          "GuidingStopped" not in a.event_names(mark_a) and a.call("get_app_state").get("result") == "Guiding", a.event_names(mark_a))
    # B leaves, so the stop A asked for now has everyone it needs.
    b.leave()
    check("B leaving completes A's stop", a.wait_state("Stopped", timeout=30))
    print("A events:", a.event_names(), flush=True)

    if "--close-phd2" in sys.argv[1:]:
        Client("PHD2 itself", phd2_port).call("shutdown")
        check("closing PHD2 ends the program's connection", a.wait_closed(30))
        c = program("C", port)  # is let in once PHD2 is back
        phd2 = Client("PHD2 itself", phd2_port)
        check("the proxy did not have PHD2 connect its equipment again", phd2.call("get_connected").get("result") is False)
        check("a program sees that", c.call("get_connected").get("result") is False)
        check("and connects it", "error" not in c.call("set_connected", [True]) and phd2.call("get_connected").get("result") is True)

    return summary()


def settled(client, after=0):
    """Whether PHD2 had the star where it wanted it, and did not only run out of time."""
    done = client.events("SettleDone", after)[0]
    print("settle:", done, flush=True)
    return done.get("Status") == 0


if __name__ == "__main__":
    sys.exit(main())
