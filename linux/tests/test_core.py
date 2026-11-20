import base64
import hashlib
import json
import os
from pathlib import Path
import tempfile
import unittest

from cryptography.exceptions import InvalidTag
from cryptography.hazmat.primitives.ciphers.aead import AESGCM
from hostdeck_linux.core import Store, Vault, device_defaults, parse_target, preferred
from hostdeck_linux.sessions import HostKeyPolicy, TelnetCodec
from hostdeck_linux.files import leaf
import paramiko


class CoreTests(unittest.TestCase):
    def test_targets(self):
        self.assertEqual(parse_target("admin@[2001:db8::1]:2222"), ("admin", "2001:db8::1", 2222))
        self.assertEqual(parse_target("2001:db8::2"), ("", "2001:db8::2", None))
        for text in ("x:0", "x:65536", "", "[::1"):
            with self.assertRaises(ValueError):
                parse_target(text)

    def test_native_protocol_default(self):
        d = device_defaults() | dict(Host="192.0.2.1")
        self.assertEqual(preferred(d, {}), "Ssh")
        self.assertEqual(preferred(d | dict(Host="/dev/ttyUSB0"), {}), "Serial")
        self.assertEqual(preferred(d | dict(Kind="Windows"), {}), "Rdp")
        self.assertEqual(preferred(d | dict(Protocol="WinBox"), {}), "WinBox")

    def test_store_preserves_unknown_windows_settings(self):
        with tempfile.TemporaryDirectory() as home:
            path = Path(home) / "config.json"
            path.write_text(json.dumps(dict(Settings=dict(WindowBounds=dict(X=4), Language="ru"), Devices=[])))
            store = Store(home)
            store.save()
            self.assertEqual(json.loads(path.read_text())["Settings"]["WindowBounds"], dict(X=4))
            self.assertEqual(path.stat().st_mode & 0o777, 0o600)

    def test_bad_config_is_not_overwritten(self):
        with tempfile.TemporaryDirectory() as home:
            path = Path(home) / "config.json"
            path.write_text("broken")
            with self.assertRaises(json.JSONDecodeError):
                Store(home)
            self.assertEqual(path.read_text(), "broken")

    def test_credential_precedence(self):
        with tempfile.TemporaryDirectory() as home:
            s = Store(home)
            s.data["Credentials"] = [dict(Id="default", User="admin")]
            s.settings["DefaultCredentialId"] = "default"
            d = device_defaults()
            self.assertEqual(s.login(d)[:2], ("admin", "credential:default"))
            d.update(User="root", HasPassword=True)
            self.assertEqual(s.login(d)[:2], ("root", "device:" + d["Id"]))

    def test_vault_roundtrip_rotation_and_tampering(self):
        with tempfile.TemporaryDirectory() as home:
            v = Vault(home)
            v.create("test password 123")
            v.set("device:one", dict(Password="secret", PrivateKey=None, Passphrase=None))
            self.assertNotIn("secret", v.path.read_text())
            v.lock()
            with self.assertRaises(InvalidTag):
                v.unlock("wrong password")
            self.assertFalse(v.unlocked)
            v.unlock("test password 123")
            self.assertEqual(v.get("device:one")["Password"], "secret")
            v.change("different password")
            v.lock()
            with self.assertRaises(InvalidTag):
                v.unlock("test password 123")
            v.unlock("different password")
            self.assertEqual(v.get("device:one")["Password"], "secret")
            h = json.loads(v.path.read_text())
            h["Data"]["Tag"] = base64.b64encode(bytes(16)).decode()
            v.path.write_text(json.dumps(h))
            v.lock()
            with self.assertRaises(InvalidTag):
                v.unlock("different password")

    def test_windows_v1_fixture_and_reverse_decryption(self):
        # Independently construct the exact format/context in Security/Vault.cs.
        with tempfile.TemporaryDirectory() as home:
            ident, salt, key = "0123456789abcdef0123456789abcdef", bytes(range(16)), bytes(range(32))
            password = "пароль UTF-8 123"
            kek = hashlib.pbkdf2_hmac("sha256", password.encode(), salt, 600000, 32)
            def seal(k, data, purpose):
                nonce = bytes(range(12))
                cipher = AESGCM(k).encrypt(nonce, data, purpose.encode() + ident.encode())
                return dict(Nonce=base64.b64encode(nonce).decode(), Cipher=base64.b64encode(cipher[:-16]).decode(),
                            Tag=base64.b64encode(cipher[-16:]).decode())
            h = dict(Version=1, Id=ident, Salt=base64.b64encode(salt).decode(), Iterations=600000,
                HelloKey=dict(Nonce="untouched"), PasswordKey=seal(kek, key, "Hostdeck vault key v1"),
                Data=seal(key, b'{"credential:one":{"Password":"from Windows"}}', "Hostdeck vault data v1"))
            path = Path(home) / "vault.json"
            path.write_text(json.dumps(h))
            v = Vault(home)
            v.unlock(password)
            self.assertEqual(v.get("credential:one")["Password"], "from Windows")
            v.set("device:two", dict(Password="from Linux"))
            result = json.loads(path.read_text())
            self.assertEqual(result["HelloKey"], h["HelloKey"])
            sealed = result["Data"]
            raw = AESGCM(key).decrypt(base64.b64decode(sealed["Nonce"]),
                base64.b64decode(sealed["Cipher"]) + base64.b64decode(sealed["Tag"]), b"Hostdeck vault data v1" + ident.encode())
            self.assertEqual(json.loads(raw)["device:two"]["Password"], "from Linux")

    def test_host_key_changes_require_confirmation(self):
        with tempfile.TemporaryDirectory() as home:
            store, prompts = Store(home), []
            policy = HostKeyPolicy(store, lambda title, text: prompts.append(title) or True)
            one, two = paramiko.RSAKey.generate(1024), paramiko.RSAKey.generate(1024)
            policy.missing_host_key(None, "router", one)
            policy.missing_host_key(None, "router", one)
            policy.missing_host_key(None, "router", two)
            self.assertEqual(prompts, ["Trust SSH host key?", "SSH HOST KEY CHANGED"])
            deny = HostKeyPolicy(store, lambda *_: False)
            with self.assertRaises(paramiko.SSHException):
                deny.missing_host_key(None, "router", one)

    def test_telnet_split_negotiation(self):
        replies = []
        codec = TelnetCodec(replies.append)
        result = b"".join(codec.feed(bytes([b])) for b in b"hi\xff\xfb\x01!\xff\xff\xff\xfd\x18\xff\xfa\x18\x01\xff\xf0")
        self.assertEqual(result, b"hi!\xff")
        self.assertIn(b"\xff\xfd\x01", replies)
        self.assertIn(b"\xff\xfb\x18", replies)
        self.assertIn(b"\xff\xfa\x18\x00xterm-256color\xff\xf0", replies)

    def test_sftp_names_cannot_escape(self):
        for name in ("..", "../secret", "/etc/passwd", "a/b", "a\\b", "\0"):
            with self.assertRaises(ValueError):
                leaf(name)
        self.assertEqual(leaf("config.rsc"), "config.rsc")


if __name__ == "__main__":
    unittest.main()
