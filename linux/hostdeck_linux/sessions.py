"""Linux PTYs, SSH, serial and TCP sessions. No shell command interpolation."""
from __future__ import annotations

import base64
import codecs
import fcntl
import hashlib
import io
import os
import pty
import queue
import re
import select
import signal
import socket
import struct
import subprocess
import threading
import time
from pathlib import Path

import paramiko
import serial


def private_key(text, passphrase=None):
    errors = []
    for cls in (paramiko.Ed25519Key, paramiko.ECDSAKey, paramiko.RSAKey):
        try:
            return cls.from_private_key(io.StringIO(text), password=passphrase or None)
        except paramiko.SSHException as ex:
            errors.append(ex)
    raise ValueError("Could not read the private key (OpenSSH/PEM and its passphrase are required)") from errors[-1]


class HostKeyPolicy(paramiko.MissingHostKeyPolicy):
    def __init__(self, store, ask):
        self.store, self.ask = store, ask

    def missing_host_key(self, client, hostname, key):
        digest = base64.b64encode(hashlib.sha256(key.asbytes()).digest()).decode().rstrip("=")
        value = f"{key.get_name()} SHA256:{digest}"
        # Paramiko omits brackets on port 22; Hostdeck uses [host]:port for every port.
        name = hostname if hostname.startswith("[") else f"[{hostname}]:22"
        with self.store.lock:
            old = self.store.data["KnownHosts"].get(name)
        if old == value:
            return
        text = f"{name}\n\n{value}"
        title = "Trust SSH host key?"
        if old:
            title = "SSH HOST KEY CHANGED"
            text += f"\n\nPreviously: {old}\n\nVerify this change with the device owner before accepting."
        if not self.ask(title, text):
            raise paramiko.SSHException("SSH host key was not accepted")
        with self.store.lock:
            self.store.data["KnownHosts"][name] = value
            self.store.save()


def connect_ssh(store, device, login, ask):
    user, password, key_text, passphrase = login(device)
    client = paramiko.SSHClient()
    client.set_missing_host_key_policy(HostKeyPolicy(store, ask))
    key = private_key(key_text, passphrase) if key_text else None
    try:
        client.connect(device["Host"], int(device.get("SshPort", 22)), user,
                       password=password or None, pkey=key, timeout=12, banner_timeout=20,
                       auth_timeout=30, look_for_keys=not (password or key),
                       allow_agent=not (password or key))
        client.get_transport().set_keepalive(30)
        return client
    except BaseException:
        client.close()
        raise


class TelnetCodec:
    """Incremental RFC 854 negotiation, including escaped IAC and terminal type."""
    IAC, DO, DONT, WILL, WONT, SB, SE = 255, 253, 254, 251, 252, 250, 240

    def __init__(self, send):
        self.send, self.state, self.command = send, "data", None
        self.sub = bytearray()
        self.naws = False

    def size(self, cols, rows):
        if self.naws:
            data = struct.pack("!HH", cols, rows).replace(b"\xff", b"\xff\xff")
            self.send(bytes([255, 250, 31]) + data + bytes([255, 240]))

    def feed(self, chunk):
        out = bytearray()
        for b in chunk:
            if self.state == "data":
                if b == 255:
                    self.state = "iac"
                else:
                    out.append(b)
            elif self.state == "iac":
                if b == 255:
                    out.append(255)
                    self.state = "data"
                elif b in (253, 254, 251, 252):
                    self.command, self.state = b, "option"
                elif b == 250:
                    self.sub.clear()
                    self.state = "sub"
                else:
                    self.state = "data"
            elif self.state == "option":
                if self.command == 253:
                    self.send(bytes([255, 251 if b in (0, 3, 24, 31) else 252, b]))
                    if b == 31:
                        self.naws = True
                        self.size(100, 30)
                elif self.command == 251:
                    self.send(bytes([255, 253 if b in (0, 1, 3) else 254, b]))
                self.state = "data"
            elif self.state == "sub":
                if b == 255:
                    self.state = "sub_iac"
                elif len(self.sub) < 4096:
                    self.sub.append(b)
            elif self.state == "sub_iac":
                if b == 240:
                    if self.sub[:2] == bytes([24, 1]):
                        self.send(b"\xff\xfa\x18\x00xterm-256color\xff\xf0")
                    self.state = "data"
                else:
                    if b == 255:
                        self.sub.append(b)
                    self.state = "sub"
        return bytes(out)


class Session:
    def __init__(self, protocol, device, store, login, ask, emit, shell="/bin/bash", stats=None):
        self.protocol, self.device, self.store = protocol, device, store
        self.login, self.ask, self.emit, self.shell, self.stats = login, ask, emit, shell, stats
        self.stop = threading.Event()
        self.io_lock = threading.RLock()
        self.writer = threading.Lock()
        self.input = queue.Queue(maxsize=1024)
        self.resource = self.client = self.child = self.master = None
        self.cols, self.rows = 100, 30
        self.codec = None
        self.thread = None
        self.log = None
        self.decoder = codecs.getincrementaldecoder("utf-8")("replace")
        self.log_pending = ""

    def start(self, cols=100, rows=30):
        if self.thread:
            return
        self.cols, self.rows = cols, rows
        self.thread = threading.Thread(target=self.run, daemon=True)
        self.thread.start()

    def run(self):
        try:
            if self.stop.is_set():
                return
            if self.protocol == "Local":
                self.master, slave = pty.openpty()
                try:
                    env = os.environ | {"TERM": "xterm-256color", "COLORTERM": "truecolor"}
                    # preexec_fn is deliberately avoided in a threaded GTK process. A tiny exec
                    # helper performs setsid/TIOCSCTTY in its own single-threaded interpreter.
                    helper = "import os,fcntl;os.setsid();fcntl.ioctl(0,0x540e,0);os.execv(os.environ['HOSTDECK_SHELL'],[os.environ['HOSTDECK_SHELL'],'-l'])"
                    env["HOSTDECK_SHELL"] = self.shell
                    self.child = subprocess.Popen(["/usr/bin/python3", "-c", helper],
                        stdin=slave, stdout=slave, stderr=slave, env=env, close_fds=True)
                finally:
                    os.close(slave)
            elif self.protocol in ("Ssh", "Sftp"):
                self.client = connect_ssh(self.store, self.device, self.login, self.ask)
                if self.stop.is_set():
                    return
                self.resource = self.client.invoke_shell(term="xterm-256color", width=self.cols, height=self.rows)
                if self.stats:
                    threading.Thread(target=self.monitor, daemon=True).start()
            elif self.protocol in ("Telnet", "Vnc"):
                port = self.device["TelnetPort" if self.protocol == "Telnet" else "VncPort"]
                self.resource = socket.create_connection((self.device["Host"], port), timeout=12)
                self.resource.settimeout(None)
                if self.protocol == "Telnet":
                    self.codec = TelnetCodec(self.resource.sendall)
            elif self.protocol == "Serial":
                fmt = self.device.get("SerialFormat", "8N1")
                if not re.fullmatch(r"[5-8][NEOMS](1|1\.5|2)", fmt):
                    raise ValueError("Invalid serial format")
                self.resource = serial.Serial(self.device["Host"], self.device["BaudRate"],
                    bytesize=int(fmt[0]), parity=fmt[1], stopbits=float(fmt[2:]), timeout=0.2,
                    xonxoff=self.device.get("FlowControl") == "XonXoff",
                    rtscts=self.device.get("FlowControl") == "RtsCts", write_timeout=5)
            else:
                raise ValueError("Unsupported terminal protocol")
            self.resize(self.cols, self.rows)
            if self.protocol == "Vnc":
                self.emit(dict(t="open"))
            else:
                self.emit(dict(t="info", text="Connected", level="ok"))
                self.open_log()
            while not self.stop.is_set():
                for _ in range(64):
                    try:
                        data = self.input.get_nowait()
                    except queue.Empty:
                        break
                    self.write(data)
                resource = self.master if self.master is not None else self.resource
                readable, _, _ = select.select([resource], [], [], 0.03)
                if not readable:
                    continue
                if self.master is not None:
                    data = os.read(self.master, 32768)
                elif self.protocol == "Serial":
                    data = self.resource.read(max(1, self.resource.in_waiting))
                    if not data:
                        continue
                else:
                    data = self.resource.recv(32768)
                if not data:
                    break
                if self.codec:
                    data = self.codec.feed(data)
                if data:
                    self.write_log(data)
                    self.emit(dict(t="rx" if self.protocol == "Vnc" else "out", b=base64.b64encode(data).decode()))
        except Exception as ex:
            if not self.stop.is_set():
                self.emit(dict(t="status" if self.protocol == "Vnc" else "info", text=str(ex), level="error", retry=True))
        finally:
            self.close()
            self.emit(dict(t="closed" if self.protocol == "Vnc" else "info", text="Disconnected", level="error"))

    def send(self, data):
        if self.stop.is_set():
            return
        self.input.put_nowait(data)

    def write(self, data):
        with self.writer:
            if self.master is not None:
                view = memoryview(data)
                while view and not self.stop.is_set():
                    n = os.write(self.master, view)
                    view = view[n:]
            elif self.resource is not None:
                if self.codec:
                    data = data.replace(b"\xff", b"\xff\xff")
                if self.protocol == "Serial":
                    self.resource.write(data)
                else:
                    self.resource.sendall(data)

    def resize(self, cols, rows):
        self.cols, self.rows = max(2, min(1000, cols)), max(2, min(1000, rows))
        if self.master is not None:
            fcntl.ioctl(self.master, 0x5414, struct.pack("HHHH", self.rows, self.cols, 0, 0))
        elif self.protocol == "Ssh" and self.resource:
            self.resource.resize_pty(width=self.cols, height=self.rows)
        elif self.codec:
            self.codec.size(self.cols, self.rows)

    def open_log(self):
        if not self.store.settings.get("LogSessions"):
            return
        folder = Path(self.store.settings.get("LogFolder") or Path.home() / "Documents/Hostdeck/Logs")
        folder.mkdir(parents=True, exist_ok=True, mode=0o700)
        title = re.sub(r"[^\w.-]", "_", self.device.get("Name") or self.device.get("Host") or "shell")[:80]
        path = folder / f"{time.strftime('%Y%m%d-%H%M%S')}-{title}-{time.time_ns()}.txt"
        self.log = os.fdopen(os.open(path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600), "w")

    def write_log(self, data):
        if not self.log:
            return
        text = self.decoder.decode(data)
        self.log_pending += text
        # Keep incomplete escape sequences between reads before stripping ANSI/OSC.
        while "\n" in self.log_pending:
            line, self.log_pending = self.log_pending.split("\n", 1)
            line = re.sub(r"\x1b\][^\x07]*(?:\x07|\x1b\\)|\x1b\[[0-?]*[ -/]*[@-~]|\x1b[@-_]", "", line)
            line = re.sub(r"[\x00-\x08\x0b-\x1f\x7f]", "", line)
            stamp = f"[{time.strftime('%H:%M:%S')}] " if self.store.settings.get("LogTimestamps") else ""
            self.log.write(stamp + line + "\n")
            self.log.flush()

    def monitor(self):
        try:
            _, out, _ = self.client.exec_command("uname -s", timeout=5)
            linux = out.read(1024).strip() == b"Linux"
            command = ("printf 'load '; cut -d' ' -f1-3 /proc/loadavg; "
                       "grep -E '^(MemTotal|MemAvailable):' /proc/meminfo; "
                       "printf 'uptime '; cut -d' ' -f1 /proc/uptime; df -h / | tail -1") if linux else "/system resource print"
            while not self.stop.is_set():
                if self.store.settings.get("HostMonitor"):
                    _, out, _ = self.client.exec_command(command, timeout=5)
                    text = out.read(16384).decode("utf-8", "replace")
                    self.stats(" · ".join(s.strip() for s in text.splitlines() if s.strip()))
                self.stop.wait(5)
        except Exception:
            pass  # A device without exec support still has a functioning interactive shell.

    def close(self):
        with self.io_lock:
            self.stop.set()
            if self.resource:
                try:
                    self.resource.close()
                except OSError:
                    pass
                self.resource = None
            if self.client:
                self.client.close()
                self.client = None
            if self.master is not None:
                try:
                    os.close(self.master)
                except OSError:
                    pass
                self.master = None
            if self.child:
                if self.child.poll() is None:
                    try:
                        os.killpg(self.child.pid, signal.SIGHUP)
                        self.child.wait(timeout=1)
                    except (ProcessLookupError, subprocess.TimeoutExpired):
                        if self.child.poll() is None:
                            self.child.kill()
                            self.child.wait()
                self.child = None
            if self.log:
                self.log.write(re.sub(r"[\x00-\x08\x0b-\x1f\x7f]", "", self.log_pending))
                self.log.close()
                self.log = None
