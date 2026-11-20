import base64
import os
from pathlib import Path
import posixpath
import pty
import socket
import stat
import tempfile
import threading
import time
import unittest

import paramiko
from hostdeck_linux.core import Store, device_defaults
from hostdeck_linux.files import Files
from hostdeck_linux.sessions import Session


def wait_for(predicate, timeout=6):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if predicate():
            return
        time.sleep(.03)
    raise AssertionError("Timed out waiting for session")


class SSHServer(paramiko.ServerInterface):
    def check_auth_password(self, username, password):
        return paramiko.AUTH_SUCCESSFUL if (username, password) == ("test", "password") else paramiko.AUTH_FAILED

    def get_allowed_auths(self, username):
        return "password"

    def check_channel_request(self, kind, chanid):
        return paramiko.OPEN_SUCCEEDED if kind == "session" else paramiko.OPEN_FAILED_ADMINISTRATIVELY_PROHIBITED

    def check_channel_pty_request(self, *args):
        return True

    def check_channel_shell_request(self, channel):
        def echo():
            try:
                channel.sendall(b"SSH_ECHO_READY\r\n")
                while data := channel.recv(8192):
                    channel.sendall(data)
            except (EOFError, OSError):
                pass
        threading.Thread(target=echo, daemon=True).start()
        return True


class SFTPServer(paramiko.SFTPServerInterface):
    def __init__(self, server, *args, root, **kwargs):
        super().__init__(server, *args, **kwargs)
        self.root = Path(root)

    def path(self, path):
        value = (self.root / posixpath.normpath("/" + path).lstrip("/")).resolve()
        value.relative_to(self.root)
        return value

    def canonicalize(self, path):
        return posixpath.normpath("/" + path)

    def list_folder(self, path):
        result = []
        for p in self.path(path).iterdir():
            attr = paramiko.SFTPAttributes.from_stat(p.lstat())
            attr.filename = p.name
            result.append(attr)
        return result

    def stat(self, path):
        try:
            return paramiko.SFTPAttributes.from_stat(self.path(path).stat())
        except OSError as ex:
            return paramiko.SFTPServer.convert_errno(ex.errno)

    lstat = stat

    def open(self, path, flags, attr):
        try:
            fd = os.open(self.path(path), flags, 0o600)
            mode = "r+b" if flags & os.O_RDWR else "wb" if flags & os.O_WRONLY else "rb"
            f = os.fdopen(fd, mode)
            handle = paramiko.SFTPHandle(flags)
            handle.readfile = handle.writefile = f
            return handle
        except OSError as ex:
            return paramiko.SFTPServer.convert_errno(ex.errno)

    def remove(self, path):
        self.path(path).unlink()
        return paramiko.SFTP_OK

    def rename(self, old, new):
        if self.path(new).exists():
            return paramiko.SFTP_FAILURE
        self.path(old).rename(self.path(new))
        return paramiko.SFTP_OK

    def posix_rename(self, old, new):
        os.replace(self.path(old), self.path(new))
        return paramiko.SFTP_OK

    def mkdir(self, path, attr):
        self.path(path).mkdir()
        return paramiko.SFTP_OK

    def rmdir(self, path):
        self.path(path).rmdir()
        return paramiko.SFTP_OK


class SessionTests(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.store = Store(Path(self.tmp.name) / "home")
        self.messages = []
        self.session = None

    def tearDown(self):
        if self.session:
            self.session.close()
            self.session.thread.join(3)
        self.tmp.cleanup()

    def output(self):
        return b"".join(base64.b64decode(m["b"]) for m in self.messages if m["t"] in ("out", "rx"))

    def test_local_pty_resize_input_and_reaping(self):
        d = device_defaults()
        self.session = Session("Local", d, self.store, None, None, self.messages.append)
        self.session.start(91, 27)
        wait_for(lambda: self.session.master is not None and self.session.child is not None)
        pid = self.session.child.pid
        self.session.send(b"printf 'PTY_%s\\n' PASSED; stty size\r")
        wait_for(lambda: b"PTY_PASSED" in self.output() and b"27 91" in self.output())
        self.session.resize(110, 40)
        self.session.send(b"stty size\r")
        wait_for(lambda: b"40 110" in self.output())
        self.session.close()
        wait_for(lambda: not Path(f"/proc/{pid}").exists())

    def test_serial_through_real_pty(self):
        master, slave = pty.openpty()
        try:
            d = device_defaults() | dict(Host=os.ttyname(slave), BaudRate=115200)
            self.session = Session("Serial", d, self.store, None, None, self.messages.append)
            self.session.start()
            wait_for(lambda: self.session.resource is not None)
            os.write(master, b"SERIAL_TEST")
            wait_for(lambda: b"SERIAL_TEST" in self.output())
            self.session.send(b"SERIAL_REPLY")
            import select
            self.assertTrue(select.select([master], [], [], 3)[0])
            self.assertEqual(os.read(master, 1024), b"SERIAL_REPLY")
        finally:
            if self.session:
                self.session.close()
            os.close(slave)
            os.close(master)

    def start_ssh(self):
        listener = socket.socket()
        listener.bind(("127.0.0.1", 0))
        listener.listen()
        listener.settimeout(6)
        self.addCleanup(listener.close)
        root = Path(self.tmp.name) / "remote"
        root.mkdir()
        key = paramiko.RSAKey.generate(2048)
        transports = []
        self.addCleanup(lambda: [t.close() for t in transports])
        def serve():
            try:
                conn, _ = listener.accept()
                transport = paramiko.Transport(conn)
                transports.append(transport)
                transport.add_server_key(key)
                transport.set_subsystem_handler("sftp", paramiko.SFTPServer, SFTPServer, root=root)
                transport.start_server(server=SSHServer())
                while transport.is_active():
                    channel = transport.accept(1)
                    if channel:
                        # Keep accepted channels alive for the shell/subsystem worker.
                        transports.append(channel)
            except (OSError, EOFError):
                pass
        threading.Thread(target=serve, daemon=True).start()
        d = device_defaults() | dict(Host="127.0.0.1", SshPort=listener.getsockname()[1], User="test")
        return d, root

    def test_real_ssh_handshake_and_shell(self):
        d, _ = self.start_ssh()
        self.session = Session("Ssh", d, self.store, lambda _: ("test", "password", None, None),
                               lambda *_: True, self.messages.append)
        self.session.start()
        wait_for(lambda: b"SSH_ECHO_READY" in self.output())
        self.session.send(b"SSH_ROUNDTRIP")
        wait_for(lambda: b"SSH_ROUNDTRIP" in self.output())
        self.assertIn(f"[127.0.0.1]:{d['SshPort']}", self.store.data["KnownHosts"])

    def test_real_sftp_upload_download_conflict_and_recursive_delete(self):
        d, root = self.start_ssh()
        files = Files(self.store, d, lambda _: ("test", "password", None, None),
                      lambda *_: True, self.messages.append, lambda *_a, **_k: None)
        self.addCleanup(files.close)
        local = Path(self.tmp.name) / "config.rsc"
        local.write_bytes(b"/system identity print\n" * 10000)
        files.handle(dict(t="loaded"))
        files.handle(dict(t="upload", paths=[str(local)]))
        self.assertEqual((root / "config.rsc").read_bytes(), local.read_bytes())
        files.handle(dict(t="upload", paths=[str(local)]))
        self.assertEqual(self.messages[-1]["t"], "conflict")
        folder = Path(self.tmp.name) / "downloads"
        folder.mkdir()
        files.handle(dict(t="download", names=["config.rsc"], folder=str(folder)))
        self.assertEqual((folder / "config.rsc").read_bytes(), local.read_bytes())
        self.assertEqual((folder / "config.rsc").stat().st_mode & 0o777, 0o600)
        files.handle(dict(t="mkdir", name="folder"))
        (root / "folder/file").write_text("test")
        files.handle(dict(t="delete", names=["folder"]))
        self.assertFalse((root / "folder").exists())
        self.assertFalse(list(root.glob("*.hostdeck-*")))


if __name__ == "__main__":
    unittest.main()
