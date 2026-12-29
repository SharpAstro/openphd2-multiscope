"""A night of two N.I.N.A.s that share one PHD2 through openphd2-multiscope.

Each is N.I.N.A.'s own PHD2 client in a process of its own (see nina/). Needs a running PHD2 whose profile uses the simulator
camera and mount (see phd2-simulator.cfg), and the proxy in front of it. Exits non-zero when any check fails.

    python nina.py <nina-client.dll> [proxy-port] [phd2-port] [--calibrate]      # default 4410 and 4400

--calibrate: the night begins with N.I.N.A.'s "Force calibration".
"""
import queue, subprocess, sys, threading, time
from phd2client import Client, check, summary

# What nina/Stubs.cs sets: N.I.N.A. waits this long for the end of a dither, and 10 s more.
SETTLE_TIMEOUT = 12


class Nina:
    def __init__(self, name, dll, port):
        self.name, self._shown, self._answers = name, [], queue.Queue()
        self._process = subprocess.Popen(["dotnet", dll, str(port)], stdin=subprocess.PIPE, stdout=subprocess.PIPE, encoding="utf-8")
        threading.Thread(target=self._read, daemon=True).start()

    def _read(self):
        for line in self._process.stdout:
            line = line.strip()
            print(f"    {self.name}: {line}", flush=True)
            if line.startswith("SHOWN "):
                self._shown.append(line)
            elif line.startswith("DONE "):
                shown, self._shown = self._shown, []
                self._answers.put((line.split(" = ", 1)[1].rsplit(" after ", 1)[0], shown))
        self._answers.put(("(N.I.N.A. ended)", []))

    def tell(self, command):
        self._process.stdin.write(command + "\n")
        self._process.stdin.flush()

    def answer(self, seconds):
        """The result of the oldest command that has none yet, and what N.I.N.A. showed to its user during it."""
        try:
            return self._answers.get(timeout=seconds)
        except queue.Empty:
            return f"(no answer within {seconds} s)", []

    def ask(self, command, seconds):
        self.tell(command)
        return self.answer(seconds)

    def end(self):
        self._process.kill()


def main():
    dll = sys.argv[1]
    ports = [int(arg) for arg in sys.argv[2:] if not arg.startswith("--")]
    port, phd2_port = ports + [4410, 4400][len(ports):]
    good = ("True", [])

    # Sees what PHD2 really does, past the proxy.
    phd2 = Client("PHD2 itself", phd2_port)
    phd2.call("stop_capture")
    check("PHD2 begins with its equipment disconnected", phd2.wait_state("Stopped") and "error" not in phd2.call("set_connected", [False]))

    Client("a look at the proxy", port).leave()  # which takes no program until it has PHD2, and N.I.N.A. does not try again
    a, b = Nina("A", dll, port), Nina("B", dll, port)

    def both(command, seconds):
        a.tell(command)
        b.tell(command)
        return a.answer(seconds), b.answer(seconds)

    def one_dither(mark):
        dithers, ends = phd2.events("GuidingDithered", mark), phd2.events("SettleDone", mark)
        return len(dithers) == 1 and [end.get("Status") for end in ends] == [0], (len(dithers), ends)

    try:
        answers = both("connect", 60)
        if not check("both connect at the same time", answers == (good, good), answers):
            return summary()  # nothing else can work then
        check("which connects PHD2's equipment", phd2.call("get_connected").get("result") is True)
        profile = phd2.call("get_profile")["result"]
        answers = both("profile", 10)
        check("both know PHD2's profile", all(answer[0] == f"{profile['id']} {profile['name']}" for answer in answers), answers)

        mark = phd2.mark()
        answers = both("calibrate" if "--calibrate" in sys.argv else "guide", 240)
        names = phd2.event_names(mark)
        if not check("both start guiding at the same time", answers == (good, good), (answers, names)):
            return summary()
        check("which calibrates PHD2 once", (names.count("StartCalibration"), names.count("StartGuiding")) == (1, 1), names)

        # A has the shorter exposures. Its patience ends, it takes another exposure, and asks again.
        mark = phd2.mark()
        answer = a.ask("dither", SETTLE_TIMEOUT + 30)
        check("A's dither waits for B, for as long as A waits", answer[0] == "True" and any("LblGuiderNoSettleDone" in line for line in answer[1]), answer)
        a.tell("dither")
        time.sleep(3)
        check("A asking twice is not both asking", phd2.events("GuidingDithered", mark) == [])
        b.tell("dither")
        answers = a.answer(60), b.answer(60)
        check("both have dithered when B asks", answers == (good, good), answers)
        check("which PHD2 did once, and settled", *one_dither(mark))

        # B is done first.
        mark = phd2.mark()
        b.tell("stop")
        time.sleep(3)
        check("B alone cannot stop the guiding", phd2.events("GuidingStopped", mark) == [])
        answer = a.ask("dither", 60)
        check("A dithers without B, which is done", answer == good and one_dither(mark)[0], (answer, one_dither(mark)[1]))
        answers = a.ask("stop", 60), b.answer(60)
        check("PHD2 stops when A stops, too", answers == (good, good) and phd2.wait_state("Stopped", 5), answers)

        # A flips its mount, and goes on.
        answers = a.ask("select", 60), a.ask("guide", 60)
        check("A selects a star after the flip and guides", answers == (good, good), answers)
        mark = phd2.mark()
        answer = a.ask("dither", 60)
        check("A still dithers without B", answer == good and one_dither(mark)[0], (answer, one_dither(mark)[1]))

        # B's user has something for it to do after all. PHD2 selects no star while it guides, which N.I.N.A. shows.
        mark = phd2.mark()
        b.ask("select", 60)
        answer = b.ask("guide", 60)
        check("B comes back to the guiding", answer == good, answer)
        check("which goes on for A all the while", phd2.events("GuidingStopped", mark) == [])
        a.tell("dither")
        time.sleep(3)
        check("A's dither waits for B again", phd2.events("GuidingDithered", mark) == [])
        b.tell("dither")
        answers = a.answer(60), b.answer(60)
        check("both have dithered", answers == (good, good) and one_dither(mark)[0], (answers, one_dither(mark)[1]))

        steps = int(a.ask("steps", 10)[0]), int(b.ask("steps", 10)[0])
        check("both saw the guide steps", min(steps) > 10, steps)

        answers = both("stop", 60)
        check("both stop at the same time", "True" in (answers[0][0], answers[1][0]) and phd2.wait_state("Stopped", 5), answers)
    finally:
        a.end()
        b.end()
    return summary()


if __name__ == "__main__":
    sys.exit(main())
