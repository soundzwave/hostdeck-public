"""GTK4/WebKit6 frontend. Privileged pages never navigate to remote content."""
from __future__ import annotations

import base64
import copy
import fcntl
import json
import mimetypes
import os
from pathlib import Path
import shutil
import subprocess
import sys
import threading
import time
from urllib.parse import unquote, urlsplit

# The TB375FC mainline Mali driver cannot allocate WebKit's default DMA-BUF
# backing buffers. Keep the workaround local to this device, before GTK loads.
try:
    if b"TB375FC" in Path("/sys/firmware/devicetree/base/model").read_bytes():
        os.environ.setdefault("WEBKIT_DISABLE_DMABUF_RENDERER", "1")
        os.environ.setdefault("GSK_RENDERER", "gl")
except OSError:
    pass

import gi
gi.require_version("Gtk", "4.0")
gi.require_version("Gdk", "4.0")
gi.require_version("WebKit", "6.0")
gi.require_version("Soup", "3.0")
from gi.repository import Gdk, Gio, GLib, Gtk, Soup, WebKit
from cryptography.exceptions import InvalidTag
from serial.tools import list_ports

from . import VERSION
from .core import Store, Vault, camel, device_defaults, parse_target, preferred, uid
from .files import Files, leaf
from .sessions import Session, private_key

ROOT = Path(__file__).resolve().parents[2]
MAIN_THREAD = threading.get_ident()


def on_main(fn):
    if threading.get_ident() == MAIN_THREAD:
        return fn()
    done, result = threading.Event(), []
    def invoke():
        try:
            result.append((True, fn()))
        except BaseException as ex:
            result.append((False, ex))
        finally:
            done.set()
        return False
    GLib.idle_add(invoke)
    done.wait()
    ok, value = result[0]
    if not ok:
        raise value
    return value


class Page:
    def __init__(self, app, name, handler):
        self.app, self.name, self.handler = app, name, handler
        self.closed = False
        self.ready = False
        self.pending = []
        manager = WebKit.UserContentManager()
        manager.connect("script-message-received::hostdeck", self.received)
        manager.register_script_message_handler("hostdeck", None)
        bridge = (ROOT / "linux/bridge.js").read_text()
        manager.add_script(WebKit.UserScript.new(bridge, WebKit.UserContentInjectedFrames.TOP_FRAME,
                                                WebKit.UserScriptInjectionTime.START, None, None))
        self.web = WebKit.WebView(user_content_manager=manager)
        self.web.set_hexpand(True)
        self.web.set_vexpand(True)
        self.web.connect("decide-policy", self.policy)
        self.web.connect("context-menu", lambda *_: True)
        settings = self.web.get_settings()
        settings.set_enable_write_console_messages_to_stdout(bool(os.environ.get("HOSTDECK_DEBUG")))
        self.web.load_uri("hostdeck://app/" + name)

    def policy(self, web, decision, kind):
        if kind in (WebKit.PolicyDecisionType.NAVIGATION_ACTION, WebKit.PolicyDecisionType.NEW_WINDOW_ACTION):
            uri = decision.get_navigation_action().get_request().get_uri()
            if not uri.startswith("hostdeck://app/"):
                decision.ignore()
                if urlsplit(uri).scheme in ("http", "https"):
                    self.app.open_url(uri)
                return True
        return False

    def received(self, manager, value):
        if self.closed or not (self.web.get_uri() or "").startswith("hostdeck://app/"):
            return
        try:
            message = json.loads(value.to_string())
            if not isinstance(message, dict):
                raise ValueError("Invalid bridge message")
            if message.get("t") == "jsError":
                print(f"Hostdeck page {self.name}: {message.get('text', '')}", file=sys.stderr, flush=True)
                return
            self.app.last_input = time.monotonic()
            if not self.ready:
                self.ready = True
                pending, self.pending = self.pending, []
                for item in pending:
                    self.post(item)
            # Serialise each page's operations, including asynchronous file actions.
            self.handler(message)
        except Exception as ex:
            self.app.error(self, ex)

    def post(self, message):
        if self.closed:
            return
        if not self.ready:
            self.pending.append(copy.deepcopy(message))
            return
        data = json.dumps(message, ensure_ascii=True)
        def send():
            if not self.closed:
                def finished(web, result, *_):
                    try:
                        web.evaluate_javascript_finish(result)
                    except GLib.Error as ex:
                        print(f"Hostdeck page {self.name}: {ex}", file=sys.stderr, flush=True)
                self.web.evaluate_javascript("window.__hostdeckReceive(" + data + ")", -1,
                                             None, None, None, finished, None)
            return False
        GLib.idle_add(send)

    def close(self):
        self.closed = True
        self.web.stop_loading()


class App(Gtk.Application):
    def __init__(self):
        super().__init__(application_id="io.github.soundzwave.Hostdeck", flags=Gio.ApplicationFlags.NON_UNIQUE)
        self.store = Store()
        # Separate instances must not overwrite each other's config/vault.
        self.instance = open(self.store.home / ".linux.lock", "a")
        try:
            fcntl.flock(self.instance, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            raise RuntimeError("Hostdeck is already running with this data folder")
        self.vault = Vault(self.store.home)
        self.last_input = time.monotonic()
        self.tabs, self.active_page = [], "hosts"
        self.dialog_mutex = threading.Lock()
        self.actions_mutex = threading.RLock()
        self.connect("activate", self.activate)
        self.connect("shutdown", self.shutdown_app)

    def activate(self, *_):
        Gtk.Settings.get_default().set_property("gtk-application-prefer-dark-theme", True)
        self.window = Gtk.ApplicationWindow(application=self, title="Hostdeck")
        self.window.set_default_size(1280, 800)
        self.window.set_icon_name("hostdeck")
        self.window.connect("close-request", self.closing)
        context = WebKit.WebContext.get_default()
        context.register_uri_scheme("hostdeck", self.asset)
        security = context.get_security_manager()
        security.register_uri_scheme_as_local("hostdeck")
        security.register_uri_scheme_as_secure("hostdeck")
        security.register_uri_scheme_as_cors_enabled("hostdeck")
        self.notebook = Gtk.Notebook(scrollable=True, hexpand=True, vexpand=True)
        self.notebook.connect("switch-page", self.switch_page)
        action = Gio.SimpleAction.new("settings", None)
        action.connect("activate", lambda *_: self.show_settings())
        self.add_action(action)
        self.set_accels_for_action("app.settings", ["<Primary>comma"])
        self.home = Page(self, "home.html", lambda m: self.home_message(self.home, m))
        self.notebook.append_page(self.home.web, Gtk.Label(label=self.tr("Hosts")))
        self.sidebar = Page(self, "sidebar.html", lambda m: self.home_message(self.sidebar, m))
        self.sidebar_container = Gtk.Box(orientation=Gtk.Orientation.VERTICAL)
        self.sidebar_container.append(self.sidebar.web)
        footer = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=6)
        for prop in ("margin-start", "margin-end", "margin-bottom"):
            footer.set_property(prop, 8)
        navigation = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=4)
        self.nav_buttons = {}
        for page, title, icon in (
            ("hosts", "Hosts", "view-grid-symbolic"),
            ("keychain", "Keys & passwords", "dialog-password-symbolic"),
            ("snippets", "Snippets", "system-run-symbolic"),
            ("known", "Known hosts", "security-high-symbolic"),
            ("settings", "Settings", "preferences-system-symbolic"),
        ):
            button = Gtk.ToggleButton(hexpand=True)
            button.set_child(Gtk.Image.new_from_icon_name(icon))
            button.set_tooltip_text(self.tr(title))
            button.update_property([Gtk.AccessibleProperty.LABEL], [self.tr(title)])
            button.set_size_request(-1, 38)
            button.connect("clicked", lambda _, name=page: self.home_message(self.sidebar, dict(t="page", name=name)))
            navigation.append(button)
            self.nav_buttons[page] = button
        footer.append(navigation)
        shell_button = Gtk.Button(label=">_  Bash")
        shell_button.set_size_request(-1, 36)
        shell_button.connect("clicked", lambda *_: self.home_message(self.sidebar, dict(t="shell", id="bash")))
        footer.append(shell_button)
        self.vault_button = Gtk.Button()
        self.vault_button.set_size_request(-1, 48)
        self.vault_button.connect("clicked", lambda *_: self.home_message(self.sidebar, dict(
            t="vault", action="setup" if not self.vault.exists else "lock" if self.vault.unlocked else "unlock")))
        footer.append(self.vault_button)
        self.sidebar_container.append(footer)
        split = Gtk.Paned(orientation=Gtk.Orientation.HORIZONTAL)
        split.set_start_child(self.sidebar_container)
        split.set_end_child(self.notebook)
        split.set_position(260)
        split.set_resize_start_child(False)
        split.set_shrink_start_child(True)
        self.split = split
        self.window.set_child(split)
        self.window.present()
        GLib.timeout_add_seconds(5, self.auto_lock)
        self.watch_lock()
        self.restored = False

    def asset(self, request):
        parsed = urlsplit(request.get_uri())
        name = unquote(parsed.path).lstrip("/")
        try:
            if parsed.netloc != "app" or "/" in name or "\\" in name or name in (".", ".."):
                raise ValueError("Invalid asset")
            if name == "lang.js":
                raw = self.language_script().encode()
            elif name == "linux.css":
                raw = (ROOT / "linux/linux.css").read_bytes()
            else:
                path = ROOT / "web" / name
                raw = path.read_bytes()
                if name.endswith(".html"):
                    raw = raw.replace(b"</head>", b'<link rel="stylesheet" href="linux.css"></head>')
                if name == "home.js":
                    raw += (ROOT / "linux/home-adapter.js").read_bytes()
            mime = {".js": "text/javascript", ".css": "text/css", ".html": "text/html"}.get(
                Path(name).suffix, mimetypes.guess_type(name)[0] or "application/octet-stream")
            stream = Gio.MemoryInputStream.new_from_bytes(GLib.Bytes.new(raw))
            response = WebKit.URISchemeResponse.new(stream, len(raw))
            response.set_content_type(mime)
            headers = Soup.MessageHeaders.new(Soup.MessageHeadersType.RESPONSE)
            headers.append("Access-Control-Allow-Origin", "hostdeck://app")
            response.set_http_headers(headers)
            request.finish_with_response(response)
        except Exception as ex:
            request.finish_error(GLib.Error(str(ex), Gio.io_error_quark(), Gio.IOErrorEnum.NOT_FOUND))

    def language_script(self):
        code = self.store.settings.get("Language", "en")
        table = json.loads((ROOT / "lang/ru.json").read_text()) if code == "ru" else {}
        # Linux equivalents of platform-specific wording in the shared pages.
        table.update({
            "Auto: MikroTik → WinBox, Windows → RDP, others → SSH": "Auto: Windows → RDP, остальные → SSH" if code == "ru" else "Auto: Windows → RDP, others → SSH",
            "PowerShell (7 if installed)": "Bash",
            "COM": "Serial",
        })
        return "const LANG=" + json.dumps(code) + ";const LANG_TABLE=" + json.dumps(table) + ";\n" + r'''
function t(en,...args){const s=Object.prototype.hasOwnProperty.call(LANG_TABLE,en)?LANG_TABLE[en]:en;return s.replace(/\{(\d+)\}/g,(m,i)=>args[+i]??m);}
function p(n,forms){const a=t(forms).split('|');const x=n%10,y=n%100;const i=LANG==='ru'&&a.length>=3?(x===1&&y!==11?0:x>=2&&x<=4&&(y<10||y>=20)?1:2):n===1?0:a.length-1;return a[Math.min(i,a.length-1)].replace(/\{0\}/g,n);}
function applyLang(root=document){for(const e of root.querySelectorAll('[data-t]'))e.textContent=t(e.dataset.t);for(const e of root.querySelectorAll('[data-t-title]'))e.title=t(e.dataset.tTitle);for(const e of root.querySelectorAll('[data-t-placeholder]'))e.placeholder=t(e.dataset.tPlaceholder);}
document.documentElement.lang=LANG;document.addEventListener('DOMContentLoaded',()=>applyLang());
'''

    def tr(self, text):
        if self.store.settings.get("Language") == "ru":
            if not hasattr(self, "translations"):
                self.translations = json.loads((ROOT / "lang/ru.json").read_text())
            return self.translations.get(text, text)
        return text

    def show_settings(self):
        self.notebook.set_current_page(0)
        self.home.post(dict(t="page", name="settings"))

    def update_native_sidebar(self):
        if not hasattr(self, "nav_buttons"):
            return
        home = self.notebook.get_current_page() == 0
        for name, button in self.nav_buttons.items():
            button.set_active(home and self.active_page == name)
        title = "Vault is not set up" if not self.vault.exists else "Vault is unlocked" if self.vault.unlocked else "Vault is locked"
        self.vault_button.set_label(self.tr(title))

    def state(self):
        s, data = self.store.settings, self.store.data
        settings = {camel(k): copy.deepcopy(v) for k, v in s.items()}
        settings.update(highlight=self.store.highlight(), winboxFound=shutil.which(s.get("WinBoxPath") or "winbox"),
                        logFolderDefault=str(Path.home() / "Documents/Hostdeck/Logs"), mobaFound=None)
        credentials = [{camel(k): v for k, v in c.items()} | dict(
            isDefault=c["Id"] == s.get("DefaultCredentialId"),
            uses=sum(d.get("CredentialId") == c["Id"] for d in data["Devices"])) for c in data["Credentials"]]
        return dict(t="state", version=VERSION, platform="linux", configPath=str(self.store.home),
            projectUrl="https://github.com/soundzwave/hostdeck", devices=self.store.device_dtos(),
            credentials=credentials, snippets=[{camel(k): v for k, v in x.items()} for x in data["Snippets"]],
            knownHosts=[dict(key=k, value=v) for k, v in sorted(data["KnownHosts"].items())],
            settings=settings, languages=[dict(code="en", name="English"), dict(code="ru", name="Русский")],
            vault=dict(exists=self.vault.exists, unlocked=self.vault.unlocked, hello=False, helloAvailable=False, legacy=0),
            shells=[dict(id="bash", title="Bash", short="bash")],
            update=dict(current=VERSION, enabled=False, available=False, hasMsi=False),
            page=self.active_page, home=self.notebook.get_current_page() == 0,
            counts=dict(credentials=len(credentials)),
            open={t["device"]["Id"]: dict(count=1, state="connected") for t in self.tabs if t.get("device")})

    def broadcast(self):
        def run():
            state = self.state()
            self.home.post(state)
            self.sidebar.post(state)
            self.update_native_sidebar()
            for tab in self.tabs:
                if tab.get("initialized") and tab.get("session") and tab["protocol"] != "Vnc":
                    tab["page"].post(self.terminal_config("config"))
            return False
        GLib.idle_add(run)

    def error(self, page, ex, req=0):
        text = "Wrong master password or damaged vault" if isinstance(ex, InvalidTag) else str(ex)
        print(f"Hostdeck: {type(ex).__name__}: {text}", file=sys.stderr)
        page.post(dict(t="result", req=req, ok=False, error=text)) if req else page.post(dict(t="toast", text=text, kind="error"))
        if page.name == "terminal.html":
            page.post(dict(t="info", text=text, level="error"))
        elif page.name == "sftp.html":
            page.post(dict(t="status", text=text, retry=True))

    def background(self, page, fn, req=0):
        def run():
            try:
                fn()
            except Exception as ex:
                self.error(page, ex, req)
        threading.Thread(target=run, daemon=True).start()

    def dialog(self, title, text="", secret=False, confirm=False, value=""):
        def show():
            loop, result = GLib.MainLoop(), [None]
            dialog = Gtk.Dialog(title=self.tr(title), transient_for=self.window, modal=True)
            dialog.add_button(self.tr("Cancel"), Gtk.ResponseType.CANCEL)
            dialog.add_button(self.tr("Accept") if confirm else "OK", Gtk.ResponseType.OK)
            box = dialog.get_content_area()
            box.set_spacing(12)
            for prop in ("margin-top", "margin-bottom", "margin-start", "margin-end"):
                box.set_property(prop, 18)
            if text:
                label = Gtk.Label(label=text, wrap=True, selectable=True, max_width_chars=70)
                box.append(label)
            entry = None
            if not confirm:
                entry = Gtk.Entry(text=value, visibility=not secret, activates_default=True)
                entry.set_input_purpose(Gtk.InputPurpose.PASSWORD if secret else Gtk.InputPurpose.FREE_FORM)
                box.append(entry)
            dialog.set_default_response(Gtk.ResponseType.OK)
            def response(d, answer):
                result[0] = (True if confirm else entry.get_text()) if answer == Gtk.ResponseType.OK else None
                d.destroy()
                loop.quit()
            dialog.connect("response", response)
            dialog.present()
            if entry:
                entry.grab_focus()
            loop.run()
            return result[0]
        return on_main(show)

    def ask(self, title, text):
        with self.dialog_mutex:
            return bool(self.dialog(title, text, confirm=True))

    def choose(self, title, folder=False, multiple=False, save=False):
        def show():
            loop, result = GLib.MainLoop(), [None]
            action = Gtk.FileChooserAction.SELECT_FOLDER if folder else Gtk.FileChooserAction.SAVE if save else Gtk.FileChooserAction.OPEN
            dialog = Gtk.FileChooserNative(title=self.tr(title), transient_for=self.window, action=action,
                accept_label=self.tr("Select"), cancel_label=self.tr("Cancel"))
            dialog.set_select_multiple(multiple)
            def response(d, answer):
                if answer == Gtk.ResponseType.ACCEPT:
                    if multiple:
                        files = d.get_files()
                        result[0] = [files.get_item(i).get_path() for i in range(files.get_n_items())]
                    else:
                        result[0] = d.get_file().get_path()
                d.destroy()
                loop.quit()
            dialog.connect("response", response)
            dialog.show()
            loop.run()
            return result[0]
        with self.dialog_mutex:
            return on_main(show)

    def ensure_vault(self, create=False):
        with self.dialog_mutex:
            if self.vault.unlocked:
                return
            if not self.vault.exists and not create:
                raise ValueError("No saved password; create a vault in Settings first")
            password = self.dialog("Master password", secret=True)
            if password is None:
                raise InterruptedError("Cancelled")
            if self.vault.exists:
                self.vault.unlock(password)
            else:
                again = self.dialog("Confirm master password", secret=True)
                if again != password:
                    raise ValueError("Passwords do not match")
                self.vault.create(password)
            self.last_input = time.monotonic()
            self.broadcast()

    def login(self, device):
        user, ident, cred = self.store.login(device)
        secret = {}
        if device.get("HasPassword") or (cred and (cred.get("HasPassword") or cred.get("KeyType"))):
            self.ensure_vault()
            secret = self.vault.get(ident)
        key_text = secret.get("PrivateKey")
        if device.get("KeyFile"):
            key_text = Path(device["KeyFile"]).expanduser().read_text()
        with self.dialog_mutex:
            if not user:
                user = self.dialog("Login", device["Host"], value=os.environ.get("USER", ""))
            if user is None:
                raise InterruptedError("Cancelled")
            password = secret.get("Password")
            passphrase = secret.get("Passphrase")
            if key_text and not passphrase:
                try:
                    private_key(key_text)
                except Exception:
                    passphrase = self.dialog("Key passphrase", secret=True)
                    if passphrase is None:
                        raise InterruptedError("Cancelled")
            if not password and not key_text:
                password = self.dialog("Password", f"{user}@{device['Host']}\nLeave empty to use SSH agent / ~/.ssh keys.", secret=True)
                if password is None:
                    raise InterruptedError("Cancelled")
        return user, password, key_text, passphrase

    def home_message(self, page, m):
        action = m.get("t")
        if action == "activity":
            return
        if action == "ready":
            self.broadcast()
            if page is self.home and not self.restored:
                self.restored = True
                GLib.idle_add(self.restore)
            return
        if action == "page":
            if os.environ.get("HOSTDECK_DEBUG"):
                print(f"Hostdeck navigation: {page.name} -> {m.get('name')}", file=sys.stderr, flush=True)
            if page is self.sidebar:
                self.notebook.set_current_page(0)
                self.home.post(dict(t="page", name=m.get("name", "hosts")))
            self.active_page = m.get("name", "hosts")
            self.sidebar.post(dict(t="page", name=self.active_page, home=True))
            self.update_native_sidebar()
            return
        if action in ("newHost", "edit"):
            self.notebook.set_current_page(0)
            self.home.post(m | dict(t="editHost" if action == "edit" else "newHost"))
            return
        if action in ("connect", "quick", "openGroup", "shell"):
            if action == "shell":
                self.open_device(device_defaults() | dict(Name="Bash"), "Local", shell="/bin/bash")
            elif action == "quick":
                if urlsplit(m["text"]).scheme in ("http", "https"):
                    self.open_browser(m["text"], m["text"])
                else:
                    user, host, port = parse_target(m["text"])
                    protocol = m.get("protocol") or "Ssh"
                    d = device_defaults() | dict(User=user, Host=host, Name=host)
                    if port:
                        d[{"Telnet": "TelnetPort", "Vnc": "VncPort", "Rdp": "RdpPort", "Web": "WebPort", "WinBox": "WinBoxPort"}.get(protocol, "SshPort")] = port
                    self.open_device(d, protocol)
            elif action == "connect":
                if d := self.store.device(m.get("id")):
                    self.open_device(copy.deepcopy(d), m.get("protocol"))
            else:
                group = m.get("group", "")
                for d in self.store.data["Devices"]:
                    if d.get("Group") == group or d.get("Group", "").startswith(group + "/"):
                        self.open_device(copy.deepcopy(d), m.get("protocol"))
            return
        if action == "copy":
            self.clipboard(m.get("text", ""))
            return
        if action == "openUrl":
            self.open_url(m.get("url", ""))
            return
        def run():
            with self.actions_mutex:
                value = self.action(m)
                self.store.save()
                self.broadcast()
                if m.get("req"):
                    page.post(dict(t="result", req=m["req"], ok=True, value=value))
        self.background(page, run, m.get("req", 0))

    def action(self, m):
        action, data, s = m["t"], self.store.data, self.store.settings
        if action == "saveHost":
            raw = m["host"]
            old = self.store.device(raw.get("id"))
            d = copy.deepcopy(old) if old else device_defaults()
            for key in device_defaults():
                if key not in ("Id", "HasPassword") and camel(key) in raw:
                    d[key] = raw[camel(key)]
            if d["Protocol"] != "Serial":
                user, d["Host"], port = parse_target(d["Host"])
                if user and not d["User"]:
                    d["User"] = user
                if port:
                    d[{"Telnet": "TelnetPort", "Vnc": "VncPort", "Rdp": "RdpPort", "Web": "WebPort", "WinBox": "WinBoxPort"}.get(preferred(d, s), "SshPort")] = port
            for key in ("SshPort", "WinBoxPort", "RdpPort", "VncPort", "TelnetPort", "WebPort"):
                if not 1 <= int(d[key]) <= 65535:
                    raise ValueError("Port must be between 1 and 65535")
            linked = self.store.credential(d.get("CredentialId"))
            if m.get("password") and not linked:
                self.ensure_vault(create=True)
                self.vault.set("device:" + d["Id"], dict(Password=m["password"]))
                d["HasPassword"] = True
            elif (m.get("clearPassword") or linked) and d.get("HasPassword"):
                self.ensure_vault()
                self.vault.set("device:" + d["Id"], None)
                d["HasPassword"] = False
            if old:
                data["Devices"][data["Devices"].index(old)] = d
            else:
                data["Devices"].append(d)
            if m.get("connect"):
                GLib.idle_add(lambda: self.open_device(d))
            return d["Id"]
        if action in ("deleteHost", "deleteCredential"):
            collection = "Devices" if action == "deleteHost" else "Credentials"
            old = next((x for x in data[collection] if x["Id"] == m["id"]), None)
            if old:
                if old.get("HasPassword") or old.get("KeyType"):
                    self.ensure_vault()
                    self.vault.set(("device:" if collection == "Devices" else "credential:") + old["Id"], None)
                data[collection].remove(old)
                if collection == "Credentials":
                    for d in data["Devices"]:
                        if d.get("CredentialId") == old["Id"]:
                            d["CredentialId"] = None
                    if s.get("DefaultCredentialId") == old["Id"]:
                        s["DefaultCredentialId"] = None
        elif action == "saveCredential":
            raw = m["cred"]
            old = self.store.credential(raw.get("id"))
            c = copy.deepcopy(old) if old else dict(Id=uid(), Name="", User="", HasPassword=False, KeyType="")
            c.update(Name=raw.get("name", ""), User=raw.get("user", ""))
            if any(m.get(k) for k in ("password", "privateKey", "clearPassword", "clearKey", "passphrase")):
                self.ensure_vault(create=True)
                secret = self.vault.get("credential:" + c["Id"])
                for field in ("Password", "PrivateKey", "Passphrase"):
                    if m.get(camel(field)):
                        secret[field] = m[camel(field)]
                if m.get("clearPassword"):
                    secret.pop("Password", None)
                if m.get("clearKey"):
                    secret.pop("PrivateKey", None)
                    secret.pop("Passphrase", None)
                key = private_key(secret["PrivateKey"], secret.get("Passphrase")) if secret.get("PrivateKey") else None
                c.update(HasPassword=bool(secret.get("Password")), KeyType=key.get_name() if key else "")
                self.vault.set("credential:" + c["Id"], secret)
            if old:
                data["Credentials"][data["Credentials"].index(old)] = c
            else:
                data["Credentials"].append(c)
            if raw.get("isDefault"):
                s["DefaultCredentialId"] = c["Id"]
            elif s.get("DefaultCredentialId") == c["Id"]:
                s["DefaultCredentialId"] = None
            return c["Id"]
        elif action == "renameGroup":
            old, new = m["from"], m["to"].strip().strip("/")
            for d in data["Devices"]:
                if d["Group"] == old or d["Group"].startswith(old + "/"):
                    d["Group"] = new + d["Group"][len(old):]
        elif action == "saveSnippet":
            raw = m["snippet"]
            if not raw.get("text", "").strip():
                raise ValueError("The snippet is empty")
            data["Snippets"] = [x for x in data["Snippets"] if x["Id"] != raw.get("id")]
            ident = raw.get("id") or uid()
            data["Snippets"].append(dict(Id=ident, Name=raw.get("name") or raw["text"].splitlines()[0],
                                         Text=raw["text"], Run=raw.get("run", True)))
            return ident
        elif action == "deleteSnippet":
            data["Snippets"] = [x for x in data["Snippets"] if x["Id"] != m["id"]]
        elif action == "deleteKnownHost":
            data["KnownHosts"].pop(m["key"], None)
        elif action == "saveSettings":
            key = next((k for k in s if camel(k) == m["key"]), None)
            if key:
                value = m.get("value")
                if key in ("FontSize", "Scrollback", "AutoLockMinutes"):
                    low, high = {"FontSize": (7, 40), "Scrollback": (1000, 200000), "AutoLockMinutes": (0, 1440)}[key]
                    value = max(low, min(high, int(value)))
                s[key] = value
            elif m["key"].startswith("hlWords:"):
                for r in s["HighlightRules"]:
                    if r["Color"] == m["key"].split(":", 1)[1]:
                        r["Words"] = str(m.get("value", ""))
            elif m["key"] == "highlightReset":
                from .core import settings_defaults
                s["HighlightRules"] = settings_defaults()["HighlightRules"]
                s.update(HighlightIp=True, HighlightMac=True, HighlightInterfaces=True)
        elif action == "serialPorts":
            return [dict(name=p.device, description=p.description) for p in list_ports.comports()]
        elif action == "vault":
            what = m["action"]
            if what == "lock":
                self.vault.lock()
            elif what in ("setup", "unlock"):
                self.ensure_vault(create=what == "setup")
            elif what == "change":
                self.ensure_vault()
                with self.dialog_mutex:
                    password = self.dialog("New master password", secret=True)
                    if password is None:
                        return
                    if password != self.dialog("Confirm master password", secret=True):
                        raise ValueError("Passwords do not match")
                self.vault.change(password)
        elif action in ("reveal", "copySecret"):
            self.ensure_vault()
            ident = ("device:" if m.get("scope") == "host" else "credential:") + m["id"]
            field = "Passphrase" if m.get("field") == "passphrase" else "Password"
            value = self.vault.get(ident).get(field)
            if value is None:
                raise ValueError("No password saved")
            if action == "copySecret":
                on_main(lambda: self.clipboard(value, secret=True))
            return value
        elif action == "loadKey":
            path = self.choose("Private SSH key")
            if not path:
                raise InterruptedError("Cancelled")
            if Path(path).stat().st_size > 65536:
                raise ValueError("The file is too large for a key")
            return dict(name=Path(path).name, content=Path(path).read_text())
        elif action in ("browseWinBox", "browseLogFolder"):
            return self.choose("WinBox" if action == "browseWinBox" else "Folder for session logs", folder=action == "browseLogFolder")
        elif action == "findWinBox":
            found = shutil.which(s.get("WinBoxPath") or "winbox")
            if not found:
                raise ValueError("WinBox not found. Linux ARM64 requires a compatible executable or emulator.")
            return found
        elif action == "openLogFolder":
            path = Path(s.get("LogFolder") or Path.home() / "Documents/Hostdeck/Logs")
            path.mkdir(parents=True, exist_ok=True)
            on_main(lambda: Gio.AppInfo.launch_default_for_uri(path.as_uri(), None))
        elif action == "import":
            # Hostdeck config/vault is a lossless route from Windows, including credentials.
            self.import_data()
        elif action == "cmd":
            on_main(lambda: self.command(m.get("c", "")))
        else:
            raise ValueError("Unsupported action: " + action)

    def import_data(self):
        path = self.choose("Import Hostdeck config.json")
        if not path:
            return
        incoming = json.loads(Path(path).read_text())
        if not isinstance(incoming.get("Devices"), list):
            raise ValueError("Select Hostdeck config.json exported from Windows")
        vault = Path(path).with_name("vault.json")
        if incoming.get("Credentials") or any(d.get("HasPassword") for d in incoming["Devices"]):
            if self.vault.exists:
                raise ValueError("Import credentials into a fresh HOSTDECK_HOME to avoid replacing an existing vault")
            if not vault.exists():
                raise ValueError("Place vault.json alongside config.json before importing saved credentials")
        if any(d.get("PasswordProtected") for d in incoming["Devices"]):
            raise ValueError("Migrate legacy DPAPI passwords to the vault in Windows before exporting")
        if not self.ask("Import hosts?", f"{len(incoming['Devices'])} hosts. Existing hosts with the same ID will be kept."):
            return
        existing = {d["Id"] for d in self.store.data["Devices"]}
        self.store.data["Devices"].extend(device_defaults() | d for d in incoming["Devices"] if d["Id"] not in existing)
        ids = {c["Id"] for c in self.store.data["Credentials"]}
        self.store.data["Credentials"].extend(c for c in incoming.get("Credentials", []) if c["Id"] not in ids)
        if vault.exists() and not self.vault.exists:
            atomic = json.loads(vault.read_text())
            from .core import atomic_json
            atomic_json(self.vault.path, atomic)
        self.store.data["KnownHosts"].update(incoming.get("KnownHosts", {}))
        if not self.store.settings.get("DefaultCredentialId"):
            self.store.settings["DefaultCredentialId"] = incoming.get("Settings", {}).get("DefaultCredentialId")

    def terminal_config(self, kind):
        s = self.store.settings
        return dict(t=kind, fontFamily=s["FontFamily"], fontSize=s["FontSize"], scrollback=s["Scrollback"],
            copyOnSelect=s["CopyOnSelect"], highlight=self.store.highlight(), multiExec=False,
            snippets=[dict(id=x["Id"], name=x["Name"], preview=x["Text"].splitlines()[0]) for x in self.store.data["Snippets"]])

    def add_tab(self, widget, title, tab):
        box = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=8)
        label = Gtk.Label(label=title, max_width_chars=28, ellipsize=3)
        box.append(label)
        close = Gtk.Button.new_from_icon_name("window-close-symbolic")
        close.set_has_frame(False)
        close.connect("clicked", lambda *_: self.close_tab(tab))
        box.append(close)
        tab["widget"] = widget
        self.tabs.append(tab)
        index = self.notebook.append_page(widget, box)
        self.notebook.set_tab_reorderable(widget, True)
        self.notebook.set_current_page(index)
        self.broadcast()

    def open_device(self, device, protocol=None, shell="/bin/bash"):
        protocol = protocol or preferred(device, self.store.settings)
        if protocol == "Auto":
            protocol = preferred(device, self.store.settings)
        title = device.get("Name") or device["Host"] or "Bash"
        if protocol == "Web":
            port, address = device.get("WebPort", 443), device["Host"]
            address = f"[{address}]" if ":" in address else address
            scheme = "http" if port in (80, 8080, 8000, 8008) else "https"
            self.open_browser(f"{scheme}://{address}:{port}/", title)
            return False
        if protocol in ("WinBox", "Rdp"):
            self.background(self.home, lambda: self.external(device, protocol))
            return False
        tab = dict(protocol=protocol, device=device, shell=shell)
        name = "sftp.html" if protocol == "Sftp" else "vnc.html" if protocol == "Vnc" else "terminal.html"
        page = Page(self, name, lambda m: self.tab_message(tab, m))
        tab["page"] = page
        if protocol == "Sftp":
            tab["files"] = Files(self.store, device, self.login, self.ask, page.post, self.choose)
        else:
            def stats(text):
                GLib.idle_add(lambda: tab["stats"].set_label(text))
            tab["session"] = Session(protocol, device, self.store, self.login, self.ask, page.post, shell, stats if protocol == "Ssh" else None)
        body = Gtk.Box(orientation=Gtk.Orientation.VERTICAL)
        body.append(page.web)
        if protocol == "Ssh":
            tab["stats"] = Gtk.Label(label="", ellipsize=3, xalign=0, selectable=True)
            body.append(tab["stats"])
        self.add_tab(body, ("Files · " if protocol == "Sftp" else "") + title, tab)
        return False

    def tab_message(self, tab, m):
        page, action = tab["page"], m.get("t")
        if action == "activity":
            return
        session = tab.get("session")
        if action == "copy" or action == "clipboard":
            self.clipboard(m.get("d", ""))
        elif action == "paste":
            self.clipboard_read(lambda text: page.post(dict(t="paste", d=text or "")))
        elif action == "cmd":
            if m.get("c") == "ssh":
                self.open_device(tab["device"], "Ssh")
            else:
                self.command(m.get("c", ""))
        elif action == "open" and "url" in m:
            self.open_url(m["url"])
        elif tab.get("files"):
            files = tab["files"]
            if action == "pickUpload":
                m = dict(t="upload")
            if action == "copyPath":
                import posixpath
                self.clipboard(posixpath.join(files.path, leaf(m["name"])))
            elif action == "clearDone":
                page.post(dict(t="transfers", list=[]))
            elif action == "reveal":
                path = files.downloads.get(m.get("id"))
                if path:
                    self.open_url(path.parent.as_uri(), files=True)
            elif action == "cancel":
                files.handle(m)
            else:
                self.background(page, lambda: files.handle(m))
        elif action == "loaded":
            page.post(dict(t="start", scale=True) if tab["protocol"] == "Vnc" else self.terminal_config("init"))
            tab["initialized"] = True
            if tab["protocol"] == "Vnc":
                session.start()
        elif action == "ready":
            session.start(m.get("cols", 100), m.get("rows", 30))
        elif action in ("in", "bin", "tx"):
            data = base64.b64decode(m["b"]) if action == "tx" else m.get("d", "").encode("latin1" if action == "bin" else "utf-8")
            session.send(data)
        elif action == "resize":
            self.background(page, lambda: session.resize(m["cols"], m["rows"]))
        elif action == "snippet":
            snippet = next((s for s in self.store.data["Snippets"] if s["Id"] == m["id"]), None)
            if snippet:
                def send():
                    lines = snippet["Text"].splitlines()
                    for i, line in enumerate(lines):
                        session.send((line + ("\r" if i < len(lines) - 1 or snippet["Run"] else "")).encode())
                        if session.stop.wait(.08):
                            break
                self.background(page, send)
        elif action == "credentials":
            def credentials():
                user, password, _, _ = self.login(tab["device"])
                page.post(dict(t="credentials", username=user, password=password))
            self.background(page, credentials)
        elif action == "hangup":
            self.background(page, session.close)
        elif action == "reconnect":
            self.close_tab(tab)
            self.open_device(tab["device"], tab["protocol"])

    def close_tab(self, tab):
        if tab not in self.tabs:
            return
        self.tabs.remove(tab)
        if tab.get("page"):
            tab["page"].close()
        if resource := tab.get("session") or tab.get("files"):
            threading.Thread(target=resource.close, daemon=True).start()
        self.notebook.remove_page(self.notebook.page_num(tab["widget"]))
        self.broadcast()

    def switch_page(self, notebook, child, index):
        if not hasattr(self, "sidebar"):
            return
        self.sidebar.post(dict(t="page", name=self.active_page, home=index == 0))
        self.update_native_sidebar()
        for tab in self.tabs:
            if tab.get("widget") is child and tab.get("page"):
                tab["page"].post(dict(t="focus"))

    def command(self, command):
        index, count = self.notebook.get_current_page(), self.notebook.get_n_pages()
        if command in ("nextTab", "prevTab"):
            self.notebook.set_current_page((index + (1 if command == "nextTab" else -1)) % count)
        elif command in ("home", "hosts"):
            self.notebook.set_current_page(0)
        elif command in ("newTab", "newShell"):
            self.open_device(device_defaults() | dict(Name="Bash"), "Local")
        elif command == "closeTab" and index > 0:
            child = self.notebook.get_nth_page(index)
            for tab in self.tabs[:]:
                if tab["widget"] is child:
                    self.close_tab(tab)
        elif command in ("snippets", "manageSnippets"):
            self.notebook.set_current_page(0)
            self.home.post(dict(t="page", name="snippets"))
        elif command == "toggleSidebar":
            self.sidebar_container.set_visible(not self.sidebar_container.get_visible())
        elif command.startswith("update"):
            self.open_url("https://github.com/soundzwave/hostdeck/releases")

    def clipboard(self, text, secret=False):
        clipboard = self.window.get_clipboard()
        clipboard.set(text)
        if secret:
            def clear():
                self.clipboard_read(lambda current: clipboard.set("") if current == text else None)
                return False
            GLib.timeout_add_seconds(30, clear)

    def clipboard_read(self, callback):
        clipboard = self.window.get_clipboard()
        def read(obj, result, *_):
            try:
                callback(obj.read_text_finish(result))
            except GLib.Error:
                callback("")
        clipboard.read_text_async(None, read)

    def open_url(self, url, files=False):
        if urlsplit(url).scheme in (("http", "https", "file") if files else ("http", "https")):
            Gio.AppInfo.launch_default_for_uri(url, None)

    def external(self, d, protocol):
        if protocol == "WinBox":
            executable = shutil.which(self.store.settings.get("WinBoxPath") or "winbox")
            if not executable:
                raise ValueError("WinBox has no native Linux ARM64 download. Use SSH or WebFig, or configure a compatible WinBox executable.")
            # Prompt in WinBox itself; never put its password in process arguments.
            subprocess.Popen([executable, d["Host"] + (f":{d['WinBoxPort']}" if d["WinBoxPort"] != 8291 else "")], close_fds=True)
        else:
            executable = next((p for name in ("wlfreerdp", "wlfreerdp3", "sdl-freerdp", "sdl-freerdp3", "xfreerdp3", "xfreerdp") if (p := shutil.which(name))), None)
            if not executable:
                raise ValueError("Install a FreeRDP client for RDP (freerdp-wayland / freerdp-sdl, or freerdp3-x11)")
            address = f"[{d['Host']}]" if ":" in d["Host"] else d["Host"]
            args = [executable, f"/v:{address}:{d['RdpPort']}", "/dynamic-resolution", "+clipboard"]
            user = self.store.login(d)[0]
            if user:
                args.append("/u:" + user)
            subprocess.Popen(args, close_fds=True)

    def open_browser(self, url, title):
        # Remote devices have their own unprivileged webview: no bridge or local-file access.
        web = WebKit.WebView(network_session=WebKit.NetworkSession.new_ephemeral())
        web.set_hexpand(True)
        web.set_vexpand(True)
        tab = dict(protocol="Web", url=url, device=None)
        body = Gtk.Box(orientation=Gtk.Orientation.VERTICAL)
        bar = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=6)
        address = Gtk.Entry(text=url, hexpand=True)
        def navigate(*_):
            target = address.get_text().strip()
            if urlsplit(target).scheme in ("http", "https"):
                web.load_uri(target)
        address.connect("activate", navigate)
        for icon, fn in (("go-previous-symbolic", web.go_back), ("go-next-symbolic", web.go_forward), ("view-refresh-symbolic", web.reload)):
            button = Gtk.Button.new_from_icon_name(icon)
            button.connect("clicked", lambda _, f=fn: f())
            bar.append(button)
        bar.append(address)
        body.append(bar)
        body.append(web)
        web.connect("notify::uri", lambda *_: address.set_text(web.get_uri() or ""))
        def policy(view, decision, kind):
            if kind in (WebKit.PolicyDecisionType.NAVIGATION_ACTION, WebKit.PolicyDecisionType.NEW_WINDOW_ACTION):
                target = decision.get_navigation_action().get_request().get_uri()
                if urlsplit(target).scheme not in ("http", "https", "about"):
                    decision.ignore()
                    return True
            return False
        web.connect("decide-policy", policy)
        def tls(view, uri, certificate, errors):
            import hashlib
            from cryptography import x509
            from cryptography.hazmat.primitives.serialization import Encoding
            host = urlsplit(uri).hostname
            cert = x509.load_pem_x509_certificate(certificate.props.certificate_pem.encode())
            fingerprint = hashlib.sha256(cert.public_bytes(Encoding.DER)).hexdigest()
            key = "https:" + host
            if self.store.data["KnownHosts"].get(key) == fingerprint or self.ask("Trust device certificate?", f"{host}\nSHA256: {fingerprint}\n\nTLS validation failed. Trust this certificate only after verifying its fingerprint."):
                self.store.data["KnownHosts"][key] = fingerprint
                self.store.save()
                web.get_network_session().allow_tls_certificate_for_host(certificate, host)
                web.load_uri(uri)
            return True
        web.connect("load-failed-with-tls-errors", tls)
        self.add_tab(body, title, tab)
        web.load_uri(url)

    def restore(self):
        s = self.store.settings
        saved = s.get("LastTabs", []) if s.get("RestoreTabs") else []
        for tab in saved:
            d = self.store.device(tab.get("DeviceId"))
            if tab.get("Shell"):
                self.open_device(device_defaults() | dict(Name="Bash"), "Local")
            elif d:
                self.open_device(copy.deepcopy(d), tab.get("Protocol"))
        if not saved and s.get("StartupTab") in ("auto", "bash"):
            self.open_device(device_defaults() | dict(Name="Bash"), "Local")
        return False

    def auto_lock(self):
        minutes = self.store.settings.get("AutoLockMinutes", 15)
        if minutes and self.vault.unlocked and time.monotonic() - self.last_input > minutes * 60:
            self.vault.lock()
            self.broadcast()
        return True

    def watch_lock(self):
        try:
            bus = Gio.bus_get_sync(Gio.BusType.SYSTEM, None)
            def changed(conn, sender, path, interface, signal, parameters):
                iface, changes, invalid = parameters.unpack()
                if iface == "org.freedesktop.login1.Session" and changes.get("LockedHint") and self.store.settings.get("LockWithWindows"):
                    self.vault.lock()
                    self.broadcast()
            self.lock_watch = bus.signal_subscribe("org.freedesktop.login1", "org.freedesktop.DBus.Properties",
                "PropertiesChanged", None, None, Gio.DBusSignalFlags.NONE, changed)
            self.system_bus = bus
        except GLib.Error:
            pass

    def closing(self, *_):
        self.store.settings["LastTabs"] = [dict(DeviceId=t["device"]["Id"], Protocol=t["protocol"],
            Shell="bash" if t["protocol"] == "Local" else None) for t in self.tabs if t.get("device")]
        self.store.save()
        return False

    def shutdown_app(self, *_):
        self.vault.lock()
        for tab in self.tabs:
            if resource := tab.get("session") or tab.get("files"):
                resource.close()


def main():
    os.umask(0o077)
    try:
        app = App()
        return app.run(sys.argv)
    except Exception as ex:
        print(f"Hostdeck: {ex}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
