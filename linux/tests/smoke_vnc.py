"""Exercise the bundled noVNC page over the native TCP/base64 bridge."""
import json
import os
import socket
import struct
import tempfile
import threading
import traceback

home = tempfile.TemporaryDirectory()
os.environ["HOSTDECK_HOME"] = home.name
from gi.repository import GLib
from hostdeck_linux.app import App
from hostdeck_linux.core import device_defaults

listener = socket.socket()
listener.bind(("127.0.0.1", 0))
listener.listen()
listener.settimeout(15)
errors = []


def read(conn, count):
    result = b""
    while len(result) < count:
        chunk = conn.recv(count - len(result))
        if not chunk:
            raise EOFError()
        result += chunk
    return result


def server():
    try:
        conn, _ = listener.accept()
        with conn:
            conn.settimeout(15)
            conn.sendall(b"RFB 003.008\n")
            assert read(conn, 12).startswith(b"RFB ")
            conn.sendall(b"\x01\x01")  # one security type: None, test loopback only
            assert read(conn, 1) == b"\x01"
            conn.sendall(bytes(4))
            read(conn, 1)
            name = b"Hostdeck test framebuffer"
            conn.sendall(struct.pack("!HHBBBBHHHBBB3xI", 16, 16, 32, 24, 0, 1,
                                     255, 255, 255, 16, 8, 0, len(name)) + name)
            pixel = b"\x44\x88\xcc\x00"
            while True:
                kind = read(conn, 1)[0]
                if kind == 0:
                    fmt = struct.unpack("!BBBBHHHBBB3x", read(conn, 19)[3:])
                    rgb = (204 << fmt[7]) | (136 << fmt[8]) | (68 << fmt[9])
                    pixel = rgb.to_bytes(fmt[0] // 8, "big" if fmt[2] else "little")
                elif kind == 2:
                    header = read(conn, 3)
                    read(conn, 4 * struct.unpack("!H", header[1:])[0])
                elif kind == 3:
                    read(conn, 9)
                    conn.sendall(struct.pack("!BBHHHHHi", 0, 0, 1, 0, 0, 16, 16, 0) + pixel * 256)
                elif kind == 4:
                    read(conn, 7)
                elif kind == 5:
                    read(conn, 5)
                elif kind == 6:
                    header = read(conn, 7)
                    read(conn, struct.unpack("!I", header[3:])[0])
                else:
                    raise ValueError("Unexpected RFB message " + str(kind))
    except (EOFError, OSError):
        pass
    except Exception:
        errors.append(traceback.format_exc())


threading.Thread(target=server, daemon=True).start()
app = App()
app.register(None)
app.activate()
loop = GLib.MainLoop()
tab = [None]
tries = [0]
busy = [False]
last = [None]


def poll():
    tries[0] += 1
    if tries[0] > 50:
        errors.append("VNC smoke timed out: " + str(last[0]))
        loop.quit()
        return False
    if busy[0]:
        return True
    if tab[0] is None:
        app.open_device(device_defaults() | dict(Name="VNC loopback", Host="127.0.0.1",
                         VncPort=listener.getsockname()[1]), "Vnc")
        tab[0] = app.tabs[-1]
        return True
    busy[0] = True
    def finished(web, result, *_):
        busy[0] = False
        try:
            value = json.loads(web.evaluate_javascript_finish(result).to_string())
            last[0] = value
            if value["errors"]:
                raise AssertionError(value["errors"])
            if value["pixel"] == [204, 136, 68, 255]:
                print("VNC_SMOKE_OK: real RFB handshake and decoded framebuffer through native bridge")
                loop.quit()
        except Exception:
            errors.append(traceback.format_exc())
            loop.quit()
    script = "JSON.stringify({errors:window.__hostdeckErrors||[],pixel:(()=>{const c=document.querySelector('canvas');return c&&c.width?Array.from(c.getContext('2d').getImageData(0,0,1,1).data):null;})()})"
    tab[0]["page"].web.evaluate_javascript(script, -1, None, None, None, finished, None)
    return True


GLib.timeout_add(300, poll)
loop.run()
app.shutdown_app()
app.window.destroy()
listener.close()
home.cleanup()
if errors:
    raise SystemExit("\n".join(errors))
