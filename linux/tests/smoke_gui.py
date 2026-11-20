"""Real WebKit/GTK smoke test; run under xvfb-run and dbus-run-session."""
import json
import os
from pathlib import Path
import tempfile
import traceback

home = tempfile.TemporaryDirectory()
os.environ["HOSTDECK_HOME"] = home.name
os.environ["HOSTDECK_DEBUG"] = "1"

from gi.repository import GLib
from hostdeck_linux.app import App
from hostdeck_linux.core import device_defaults
from gi.repository import Gtk, WebKit

app = App()
app.store.data["Devices"] = [device_defaults() | dict(Name="MikroTik lab", Host="192.0.2.1", User="admin", Group="Lab"),
                             device_defaults() | dict(Name="Linux lab", Host="192.0.2.2", Kind="Linux", User="root", Group="Lab")]
app.register(None)
app.activate()
# Validate the real GTK controllers, including the one which swallowed touches.
controllers = app.split.observe_controllers()
pan = [controllers.get_item(i) for i in range(controllers.get_n_items())
       if isinstance(controllers.get_item(i), Gtk.GesturePan)]
assert pan and all(g.get_propagation_phase() == Gtk.PropagationPhase.NONE for g in pan)
assert app.split_touch_drag.get_touch_only()
assert app.split_touch_drag.get_propagation_phase() == Gtk.PropagationPhase.BUBBLE
assert any(isinstance(controllers.get_item(i), Gtk.GestureDrag) and
           not controllers.get_item(i).get_touch_only() and
           controllers.get_item(i).get_propagation_phase() != Gtk.PropagationPhase.NONE
           for i in range(controllers.get_n_items()))
loop = GLib.MainLoop()
errors = []
phase = [0]
attempts = [0]


def evaluate(page, script, callback):
    def finished(web, result, *_):
        try:
            value = web.evaluate_javascript_finish(result)
            callback(json.loads(value.to_json(0)))
        except Exception:
            errors.append(traceback.format_exc())
            loop.quit()
    page.web.evaluate_javascript(script, -1, None, None, None, finished, None)


def tick():
    attempts[0] += 1
    if attempts[0] > 60:
        errors.append("GUI smoke timed out at phase " + str(phase[0]))
        loop.quit()
        return False
    if phase[0] == 0:
        phase[0] = 1
        evaluate(app.home, "JSON.stringify({ready:typeof S!=='undefined'&&S.version,body:document.body.innerText,errors:window.__hostdeckErrors})", home_ready)
    elif phase[0] == 2:
        phase[0] = 3
        evaluate(app.sidebar, "document.querySelector('.nav[data-page=settings] svg').dispatchEvent(new MouseEvent('click',{bubbles:true}));JSON.stringify({clicked:true})", lambda _: None)
    elif phase[0] == 3:
        phase[0] = 31
        evaluate(app.home, "JSON.stringify({page:ui.page,settings:!!document.querySelector('[data-set=fontSize]'),windows:document.body.innerText.includes('downloads the MSI'),errors:window.__hostdeckErrors})", settings_ready)
    elif phase[0] == 32:
        phase[0] = 321
        evaluate(app.home, "go('hosts');JSON.stringify({ok:true})", lambda _: phase.__setitem__(0, 33))
    elif phase[0] == 33:
        app.lookup_action("settings").activate(None)
        phase[0] = 34
    elif phase[0] == 34:
        phase[0] = 341
        evaluate(app.home, "JSON.stringify({native:true,page:ui.page,settings:!!document.querySelector('[data-set=fontSize]'),windows:false,errors:window.__hostdeckErrors})", settings_ready)
    elif phase[0] == 4:
        phase[0] = 5
        evaluate(app.home, "go('hosts');ui.folder='Lab';renderHosts();JSON.stringify({ok:true})", lambda _: None)
        app.open_device(device_defaults() | dict(Name="Smoke Bash"), "Local")
    elif phase[0] == 5 and app.tabs:
        phase[0] = 6
        evaluate(app.tabs[0]["page"], "JSON.stringify({ready:typeof term!=='undefined'&&!!term,text:typeof term!=='undefined'&&term?Array.from({length:term.buffer.active.length},(_,i)=>term.buffer.active.getLine(i)?.translateToString(true)).join('\\n'):''})", terminal_ready)
    elif phase[0] == 7:
        phase[0] = 8
        evaluate(app.tabs[0]["page"], "JSON.stringify({text:Array.from({length:term.buffer.active.length},(_,i)=>term.buffer.active.getLine(i)?.translateToString(true)).join('\\n'),errors:window.__hostdeckErrors})", check_output)
    return True


def decoded(value):
    return json.loads(value) if isinstance(value, str) else value


def home_ready(value):
    value = decoded(value)
    if value.get("errors"):
        errors.extend(value["errors"])
        loop.quit()
        return
    if value.get("ready"):
        phase[0] = 2
    else:
        phase[0] = 0


def settings_ready(value):
    value = decoded(value)
    if value.get("page") != "settings":
        phase[0] = 34 if value.get("native") else 3
        return
    if value.get("errors"):
        errors.extend(value["errors"])
        loop.quit()
        return
    if not value["settings"] or value["windows"]:
        errors.append("Settings did not render correctly: " + str(value))
        loop.quit()
    else:
        phase[0] = 4 if value.get("native") else 32


def terminal_ready(value):
    value = decoded(value)
    if value["ready"] and app.tabs[0]["session"].master is not None:
        app.tabs[0]["session"].send(b"printf 'HOSTDECK_PTY_%s\\n' WORKING\r")
        phase[0] = 7
    else:
        phase[0] = 5


def check_output(value):
    value = decoded(value)
    if value.get("errors"):
        errors.extend(value["errors"])
        loop.quit()
        return
    if "HOSTDECK_PTY_WORKING" in value["text"]:
        print("GUI_SMOKE_OK: shared hosts/settings + xterm + bidirectional Linux PTY")
        if folder := os.environ.get("HOSTDECK_SCREENSHOT_DIR"):
            Path(folder).mkdir(parents=True, exist_ok=True)
            def snapshot(web, result, *_):
                try:
                    web.get_snapshot_finish(result).save_to_png(str(Path(folder) / "linux-terminal.png"))
                except Exception:
                    errors.append(traceback.format_exc())
                finally:
                    app.close_tab(app.tabs[0])
                    loop.quit()
            app.tabs[0]["page"].web.get_snapshot(WebKit.SnapshotRegion.VISIBLE, WebKit.SnapshotOptions.NONE,
                                               None, snapshot, None)
        else:
            app.close_tab(app.tabs[0])
            loop.quit()
    else:
        phase[0] = 7


GLib.timeout_add(500, tick)
loop.run()
app.shutdown_app()
app.window.destroy()
home.cleanup()
if errors:
    raise SystemExit("\n".join(errors))
