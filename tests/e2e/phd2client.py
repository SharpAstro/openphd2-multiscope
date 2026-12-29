"""What the end-to-end checks have in common: a client that talks to PHD2, or to the proxy as an imaging program does."""
import json, socket, threading, time
from multiprocessing.managers import BaseManager

failures = []


def check(label, ok, detail=None):
    print(("PASS " if ok else "FAIL ") + label + ("" if ok or detail is None else f": {detail}"), flush=True)
    if not ok:
        failures.append(label)
    return ok


def summary():
    print(f"\n{len(failures)} failed" if failures else "\nall checks passed", flush=True)
    return 1 if failures else 0


class Client:
    def __init__(self, name, port):
        self._name = name
        self._sock = self._connect(port)
        self._sock.settimeout(None)  # the connect timeout would otherwise end the reader on a quiet stretch
        self._file = self._sock.makefile("r", encoding="utf-8", newline="\r\n")
        self._events, self._replies, self._lock = [], {}, threading.Lock()
        self._closed = threading.Event()
        self._next_id = 0
        threading.Thread(target=self._read, daemon=True).start()

    @staticmethod
    def _connect(port, attempts=60):
        # The proxy refuses clients until it has PHD2's greeting, so the first tries may be closed at once.
        for _ in range(attempts):
            try:
                sock = socket.create_connection(("127.0.0.1", port), timeout=5)
                sock.settimeout(5)
                first = sock.recv(1, socket.MSG_PEEK)
                if first:
                    return sock
                sock.close()
            except OSError:
                pass
            time.sleep(1)
        raise ConnectionError(f"no greeting on port {port}")

    def _read(self):
        try:
            for line in self._file:
                msg = json.loads(line)
                with self._lock:
                    if "Event" in msg:
                        self._events.append(msg)
                    else:
                        self._replies[msg.get("id")] = msg
        except Exception:  # socket closed
            pass
        self._closed.set()

    def call(self, method, params=None, timeout=60):
        self._next_id += 1
        rid = self._next_id
        req = {"method": method, "id": rid}
        if params is not None:
            req["params"] = params
        self._sock.sendall((json.dumps(req) + "\r\n").encode())
        end = time.monotonic() + timeout
        while time.monotonic() < end:
            with self._lock:
                if rid in self._replies:
                    return self._replies.pop(rid)
            time.sleep(0.05)
        raise TimeoutError(f"{self._name}: no reply to {method}")

    def events(self, name=None, after=0):
        """All events that came, or those of one name, without the first ones (see mark)."""
        with self._lock:
            return [e for e in self._events[after:] if name in (None, e["Event"])]

    def event_names(self, after=0):
        return [e["Event"] for e in self.events(after=after)]

    def mark(self):
        """How many events came so far."""
        with self._lock:
            return len(self._events)

    def wait_event(self, name, after=0, timeout=120):
        end = time.monotonic() + timeout
        while time.monotonic() < end:
            if self.events(name, after):
                return True
            time.sleep(0.1)
        return False

    def wait_state(self, state, timeout=30):
        end = time.monotonic() + timeout
        while time.monotonic() < end:
            if self.call("get_app_state").get("result") == state:
                return True
            time.sleep(0.5)
        return False

    def wait_closed(self, timeout):
        """Whether the other side closed the connection."""
        return self._closed.wait(timeout)

    def leave(self):
        # close() alone leaves the socket open while makefile() holds it.
        self._sock.shutdown(socket.SHUT_RDWR)
        self._sock.close()


class _Programs(BaseManager):
    pass


_Programs.register("Client", Client)


def program(name, port):
    """A client in a process of its own, since that is what the proxy tells programs apart by."""
    process = _Programs()
    process.start()
    return process.Client(name, port)
