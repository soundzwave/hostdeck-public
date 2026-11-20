"""SFTP actions for the shared web/sftp.html page."""
import datetime
import os
from pathlib import Path
import posixpath
import stat
import threading
import uuid

from .sessions import connect_ssh


def leaf(name):
    if not name or name in (".", "..") or "/" in name or "\\" in name or "\x00" in name:
        raise ValueError("Expected a file name, not a path")
    return name


class Files:
    def __init__(self, store, device, login, ask, emit, choose):
        self.store, self.device, self.login, self.ask = store, device, login, ask
        self.emit, self.choose = emit, choose
        self.client = self.sftp = None
        self.path = "."
        self.stop = threading.Event()
        self.mutex = threading.RLock()
        self.cancelled = set()
        self.next_id = 0
        self.downloads = {}

    def connect(self):
        if self.sftp:
            return
        self.emit(dict(t="status", text="Connecting…", busy=True))
        self.client = connect_ssh(self.store, self.device, self.login, self.ask)
        if self.stop.is_set():
            self.client.close()
            raise InterruptedError("Tab closed")
        self.sftp = self.client.open_sftp()
        self.sftp.get_channel().settimeout(30)
        self.path = self.sftp.normalize(".")

    def listing(self, path=None):
        self.connect()
        path = path or self.path
        normalized = self.sftp.normalize(path)
        entries = []
        for item in self.sftp.listdir_attr(normalized):
            is_link = stat.S_ISLNK(item.st_mode)
            is_dir = stat.S_ISDIR(item.st_mode)
            if is_link:
                try:
                    is_dir = stat.S_ISDIR(self.sftp.stat(posixpath.join(normalized, item.filename)).st_mode)
                except OSError:
                    pass
            entries.append(dict(name=item.filename, dir=is_dir, link=is_link, size=item.st_size,
                mtime=datetime.datetime.fromtimestamp(item.st_mtime or 0).strftime("%Y-%m-%d %H:%M"),
                perms=stat.filemode(item.st_mode)))
        self.path = normalized
        self.emit(dict(t="status", text=""))
        self.emit(dict(t="dir", path=normalized, entries=entries))

    def handle(self, m):
        if m["t"] == "cancel":
            self.cancelled.add(m.get("id"))
            return
        with self.mutex:
            if self.stop.is_set():
                return
            if m["t"] == "reconnect":
                if self.client:
                    self.client.close()
                self.client = self.sftp = None
            self.connect()
            action = m["t"]
            if action in ("ready", "loaded", "refresh", "reconnect"):
                self.listing()
            elif action in ("cd", "path", "navigate", "list"):
                self.listing(m.get("path") or m.get("d") or ".")
            elif action == "up":
                self.listing(posixpath.dirname(self.path))
            elif action == "open":
                if m.get("dir"):
                    self.listing(posixpath.join(self.path, leaf(m["name"])))
                else:
                    self.transfer(dict(t="download", names=[m["name"]]))
            elif action == "mkdir":
                self.sftp.mkdir(posixpath.join(self.path, leaf(m["name"])))
                self.listing()
            elif action == "rename":
                self.sftp.rename(posixpath.join(self.path, leaf(m["from"])),
                                 posixpath.join(self.path, leaf(m["to"])))
                self.listing()
            elif action == "delete":
                for name in m["names"]:
                    self.remove(posixpath.join(self.path, leaf(name)))
                self.listing()
            elif action in ("upload", "download"):
                self.transfer(m)
            else:
                raise ValueError("Unsupported file action: " + action)

    def remove(self, remote):
        if self.stop.is_set():
            raise InterruptedError("Cancelled")
        if stat.S_ISDIR(self.sftp.lstat(remote).st_mode):
            for name in self.sftp.listdir(remote):
                self.remove(posixpath.join(remote, leaf(name)))
            self.sftp.rmdir(remote)
        else:
            self.sftp.remove(remote)

    def exists(self, remote):
        try:
            self.sftp.lstat(remote)
            return True
        except FileNotFoundError:
            return False

    def transfer(self, m):
        upload = m["t"] == "upload"
        paths = m.get("paths") or (self.choose("Upload files", multiple=True) if upload else [])
        folder = m.get("folder") or (self.choose("Download to folder", folder=True) if not upload else None)
        if (upload and not paths) or (not upload and not folder):
            return
        names = [Path(p).name for p in paths] if upload else m.get("names", [])
        # Existing destinations are never overwritten implicitly.
        conflicts = [n for n in names if (self.exists(posixpath.join(self.path, leaf(n))) if upload
                                          else (Path(folder) / leaf(n)).exists())]
        if conflicts and "overwrite" not in m:
            self.emit(dict(t="conflict", kind=m["t"], names=conflicts, paths=paths,
                           all=names, dirs=m.get("dirs", []), folder=folder))
            return
        for i, name in enumerate(names):
            leaf(name)
            if name in conflicts and not m.get("overwrite"):
                continue
            self.next_id += 1
            ident = self.next_id
            row = dict(id=ident, name=name, up=upload, direction="upload" if upload else "download",
                       kind="upload" if upload else "download", done=0, total=0, state="run",
                       status="running", error=None, progress=0)
            last = [0]

            def progress(done, total):
                if self.stop.is_set() or ident in self.cancelled:
                    raise InterruptedError("Transfer cancelled")
                if done - last[0] >= 131072 or done == total:
                    last[0] = done
                    row.update(done=done, total=total, progress=int(100 * done / max(1, total)))
                    self.emit(dict(t="transfers", list=[row.copy()]))
            try:
                remote = posixpath.join(self.path, name)
                if upload:
                    self.put(Path(paths[i]), remote, progress, bool(m.get("overwrite")))
                else:
                    self.get(remote, Path(folder) / name, progress, bool(m.get("overwrite")))
                    self.downloads[ident] = Path(folder) / name
                row.update(state="ok", status="done", progress=100)
            except Exception as ex:
                row.update(state="canceled" if isinstance(ex, InterruptedError) else "error", error=str(ex))
                raise
            finally:
                self.emit(dict(t="transfers", list=[row.copy()]))
        self.listing()

    def put(self, local, remote, progress, overwrite):
        if local.is_symlink():
            raise ValueError("Upload symbolic links explicitly as files; directory links are not followed")
        if local.is_dir():
            if not self.exists(remote):
                self.sftp.mkdir(remote)
            for child in local.iterdir():
                self.put(child, posixpath.join(remote, leaf(child.name)), progress, overwrite)
        else:
            if self.exists(remote) and not overwrite:
                return
            temporary = remote + ".hostdeck-" + uuid.uuid4().hex
            try:
                self.sftp.put(str(local), temporary, callback=progress)
                # posix-rename is atomic and overwrites only after the upload completes.
                if overwrite and self.exists(remote):
                    self.sftp.posix_rename(temporary, remote)
                else:
                    self.sftp.rename(temporary, remote)
            finally:
                try:
                    self.sftp.remove(temporary)
                except OSError:
                    pass

    def get(self, remote, local, progress, overwrite):
        info = self.sftp.lstat(remote)
        if stat.S_ISLNK(info.st_mode):
            raise ValueError("Download of remote symbolic links is disabled")
        if local.is_symlink():
            raise ValueError("Refusing to write through a local symbolic link")
        if stat.S_ISDIR(info.st_mode):
            local.mkdir(parents=True, exist_ok=True, mode=0o700)
            for child in self.sftp.listdir(remote):
                self.get(posixpath.join(remote, leaf(child)), local / leaf(child), progress, overwrite)
        else:
            if local.exists() and not overwrite:
                return
            temporary = local.with_name(local.name + ".hostdeck-" + uuid.uuid4().hex)
            try:
                fd = os.open(temporary, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
                with os.fdopen(fd, "wb") as out:
                    self.sftp.getfo(remote, out, callback=progress)
                if overwrite:
                    os.replace(temporary, local)
                else:
                    os.link(temporary, local)  # atomic no-replace, even if another app created it meanwhile
            finally:
                temporary.unlink(missing_ok=True)

    def close(self):
        self.stop.set()
        # Closing the transport interrupts in-flight operations; do not wait on the transfer mutex.
        if self.client:
            self.client.close()
