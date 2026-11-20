"""Portable configuration and the Windows-compatible Hostdeck v1 vault."""
from __future__ import annotations

import base64
import copy
import hashlib
import json
import os
from pathlib import Path
import re
import secrets
import threading
import uuid

from cryptography.hazmat.primitives.ciphers.aead import AESGCM


def uid():
    return uuid.uuid4().hex


def atomic_json(path: Path, value):
    path.parent.mkdir(parents=True, exist_ok=True, mode=0o700)
    tmp = path.with_name(path.name + ".tmp-" + secrets.token_hex(6))
    try:
        with os.fdopen(os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600), "w") as f:
            json.dump(value, f, ensure_ascii=False, indent=2)
            f.flush()
            os.fsync(f.fileno())
        os.replace(tmp, path)
    finally:
        tmp.unlink(missing_ok=True)


def parse_target(text):
    text = text.strip()
    user, host, port = "", text, None
    if "@" in host:
        user, host = host.rsplit("@", 1)
    if host.startswith("["):
        match = re.fullmatch(r"\[([^\]]+)\](?::(\d+))?", host)
        if not match:
            raise ValueError("Invalid IPv6 address")
        host, raw = match.groups()
        port = int(raw) if raw else None
    elif host.count(":") == 1:
        host, raw = host.rsplit(":", 1)
        port = int(raw)
    if not host or (port is not None and not 1 <= port <= 65535):
        raise ValueError("Invalid address or port")
    return user, host, port


def device_defaults():
    return dict(Id=uid(), Name="", Group="", Kind="MikroTik", Protocol="Auto", Host="",
                SshPort=22, WinBoxPort=8291, RdpPort=3389, VncPort=5900, TelnetPort=23,
                WebPort=443, BaudRate=9600, SerialFormat="8N1", FlowControl="None",
                User="", CredentialId=None, HasPassword=False, KeyFile="", Notes="")


def settings_defaults():
    return dict(Language="en", DefaultCredentialId=None, WinBoxPath="", FontFamily="DejaVu Sans Mono, monospace",
                FontSize=16, Scrollback=10000, CopyOnSelect=True, HostMonitor=True,
                DoubleClick="Auto", AutoLockMinutes=15, LockWithWindows=True, StartupTab="hosts",
                RestoreTabs=True, LastTabs=[], LogSessions=False, LogFolder="", LogTimestamps=True,
                Highlight=True, HighlightIp=True, HighlightMac=True, HighlightInterfaces=True,
                HighlightRules=[dict(Color=c, Words=w) for c, w in (
                    ("red", "error, failed, fatal, down, denied, drop, timeout, unreachable, refused"),
                    ("green", "up, ok, success, connected, established, running, active, enabled"),
                    ("yellow", "warning, disabled, inactive, standby, pending, retry, unknown"))],
                MobaAutoImport=False, MobaPath="", CheckUpdates=False, SidebarVisible=True)


def preferred(d, settings):
    protocol = d.get("Protocol", "Auto")
    if protocol not in ("Auto", "Sftp"):
        return protocol
    if d["Host"].startswith("/dev/"):
        return "Serial"
    if settings.get("DoubleClick") in ("Ssh", "WinBox"):
        return settings["DoubleClick"]
    # WinBox's Linux download is x86_64. SSH is the native ARM64 default.
    return "Rdp" if d.get("Kind") == "Windows" else "Ssh"


def camel(key):
    return {"WinBoxPort": "winboxPort", "WinBoxPath": "winboxPath"}.get(key, key[0].lower() + key[1:])


class Store:
    def __init__(self, home=None):
        self.home = Path(home or os.environ.get("HOSTDECK_HOME") or
                         Path(os.environ.get("XDG_CONFIG_HOME", Path.home() / ".config")) / "Hostdeck")
        self.home.mkdir(parents=True, exist_ok=True, mode=0o700)
        self.path = self.home / "config.json"
        self.lock = threading.RLock()
        self.data = dict(Settings=settings_defaults(), Devices=[], Credentials=[], Snippets=[], KnownHosts={})
        if self.path.exists():
            # A malformed config is an error, never an excuse to erase the user's hosts.
            loaded = json.loads(self.path.read_text())
            self.data.update(loaded)
            self.data["Settings"] = settings_defaults() | loaded.get("Settings", {})
            self.data["Devices"] = [device_defaults() | d for d in loaded.get("Devices", [])]

    @property
    def settings(self):
        return self.data["Settings"]

    def save(self):
        with self.lock:
            atomic_json(self.path, self.data)

    def device(self, ident):
        return next((d for d in self.data["Devices"] if d["Id"] == ident), None)

    def credential(self, ident):
        return next((c for c in self.data["Credentials"] if c["Id"] == ident), None)

    def login(self, d):
        c = self.credential(d.get("CredentialId"))
        if not c and not d.get("User") and not d.get("HasPassword") and not d.get("KeyFile"):
            c = self.credential(self.settings.get("DefaultCredentialId"))
        user = d.get("User") or (c or {}).get("User", "")
        key = "credential:" + c["Id"] if c else "device:" + d["Id"]
        return user, key, c

    def device_dtos(self):
        result = []
        for d in self.data["Devices"]:
            dto = {camel(k): v for k, v in d.items() if k not in ("PasswordProtected",)}
            dto.update(title=d.get("Name") or d["Host"], preferred=preferred(d, self.settings),
                       effectiveUser=self.login(d)[0])
            result.append(dto)
        return result

    def highlight(self):
        s = self.settings
        return dict(enabled=s["Highlight"], ip=s["HighlightIp"], mac=s["HighlightMac"],
                    iface=s["HighlightInterfaces"], rules=[dict(color=r["Color"], words=r["Words"])
                                                          for r in s["HighlightRules"]])


class Vault:
    ITERATIONS = 600_000

    def __init__(self, home):
        self.path = Path(home) / "vault.json"
        self.header = None
        self.key = None
        self.secrets = {}
        self.mutex = threading.RLock()

    @property
    def exists(self):
        return self.path.exists()

    @property
    def unlocked(self):
        return self.key is not None

    @staticmethod
    def derive(password, salt, iterations):
        if not 100_000 <= iterations <= 10_000_000:
            raise ValueError("Unsupported vault iteration count")
        return hashlib.pbkdf2_hmac("sha256", password.encode(), salt, iterations, 32)

    @staticmethod
    def seal(key, plain, purpose, ident):
        nonce = secrets.token_bytes(12)
        sealed = AESGCM(bytes(key)).encrypt(nonce, plain, (purpose + ident).encode())
        return {k: base64.b64encode(v).decode() for k, v in
                (("Nonce", nonce), ("Cipher", sealed[:-16]), ("Tag", sealed[-16:]))}

    @staticmethod
    def unseal(key, value, purpose, ident):
        return AESGCM(bytes(key)).decrypt(base64.b64decode(value["Nonce"]),
            base64.b64decode(value["Cipher"]) + base64.b64decode(value["Tag"]), (purpose + ident).encode())

    def create(self, password):
        with self.mutex:
            if self.exists:
                raise ValueError("The vault already exists")
            if len(password) < 8:
                raise ValueError("Use at least 8 characters for the master password")
            salt, ident = secrets.token_bytes(16), uid()
            self.key = bytearray(secrets.token_bytes(32))
            self.header = dict(Version=1, Id=ident, Salt=base64.b64encode(salt).decode(),
                               Iterations=self.ITERATIONS, HelloKey=None)
            kek = self.derive(password, salt, self.ITERATIONS)
            self.header["PasswordKey"] = self.seal(kek, self.key, "Hostdeck vault key v1", ident)
            self.persist()

    def unlock(self, password):
        with self.mutex:
            h = json.loads(self.path.read_text())
            if h["Version"] != 1:
                raise ValueError("Unsupported vault version")
            kek = self.derive(password, base64.b64decode(h["Salt"]), h["Iterations"])
            key = self.unseal(kek, h["PasswordKey"], "Hostdeck vault key v1", h["Id"])
            values = json.loads(self.unseal(key, h["Data"], "Hostdeck vault data v1", h["Id"]))
            self.lock()
            self.key, self.header, self.secrets = bytearray(key), h, values

    def lock(self):
        with self.mutex:
            if self.key is not None:
                self.key[:] = bytes(len(self.key))
            self.key, self.secrets = None, {}
            # Python cannot guarantee erasure of all immutable interpreter copies.

    def get(self, ident):
        with self.mutex:
            if not self.unlocked:
                raise ValueError("The vault is locked")
            return copy.deepcopy(self.secrets.get(ident, {}))

    def set(self, ident, value):
        with self.mutex:
            if not self.unlocked:
                raise ValueError("The vault is locked")
            if value and (value.get("Password") or value.get("PrivateKey")):
                self.secrets[ident] = copy.deepcopy(value)
            else:
                self.secrets.pop(ident, None)
            self.persist()

    def persist(self):
        self.header["Data"] = self.seal(self.key, json.dumps(self.secrets).encode(),
                                        "Hostdeck vault data v1", self.header["Id"])
        atomic_json(self.path, self.header)

    def change(self, password):
        with self.mutex:
            if not self.unlocked:
                raise ValueError("The vault is locked")
            if len(password) < 8:
                raise ValueError("Use at least 8 characters for the master password")
            salt = secrets.token_bytes(16)
            self.header.update(Salt=base64.b64encode(salt).decode(), Iterations=self.ITERATIONS)
            self.header["PasswordKey"] = self.seal(self.derive(password, salt, self.ITERATIONS),
                self.key, "Hostdeck vault key v1", self.header["Id"])
            self.persist()
