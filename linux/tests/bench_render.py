"""Manual real-device benchmark. Does not modify the user's Hostdeck profile."""
import json
import os
import tempfile
import time

profile = tempfile.TemporaryDirectory(prefix="hostdeck-bench-")
os.environ["HOSTDECK_HOME"] = profile.name
from hostdeck_linux.app import App
from gi.repository import GLib

app = App()
app.register(None)
app.activate()
loop = GLib.MainLoop()
deadline = time.monotonic() + 45
started = [False]
result = [None]


def evaluate(script, callback):
    def finished(web, value, *_):
        try:
            callback(json.loads(web.evaluate_javascript_finish(value).to_json(0)))
        except Exception as error:
            print(str(error), flush=True)
            loop.quit()
    app.home.web.evaluate_javascript(script, -1, None, None, None, finished, None)


def ready(value):
    if not value or started[0]:
        return
    started[0] = True
    evaluate(r'''
window.__benchResult=null;
(async()=>{
  const next=()=>new Promise(requestAnimationFrame);
  for(let i=0;i<5;i++)await next();
  const switches=[];
  for(let i=0;i<12;i++){
    const start=performance.now();go(i%2?'hosts':'settings');
    await next();await next();switches.push(performance.now()-start);
  }
  go('settings');await next();await next();
  const frames=[];let last=performance.now();
  for(let i=0;i<90;i++){
    document.querySelector('#page-settings').scrollTop=(i%45)*20;
    await next();const now=performance.now();frames.push(now-last);last=now;
  }
  const summary=a=>{a.sort((x,y)=>x-y);return {median:a[Math.floor(a.length*.5)],p95:a[Math.floor(a.length*.95)],max:a[a.length-1]};};
  window.__benchResult={switchMs:summary(switches),scrollFrameMs:summary(frames),dpr:devicePixelRatio,size:[innerWidth,innerHeight]};
})();true;
''', lambda _: None)


def checked(value):
    if value:
        result[0] = value
        print(json.dumps(value), flush=True)
        loop.quit()


def poll():
    if time.monotonic() > deadline:
        print("Render benchmark timed out", flush=True)
        loop.quit()
        return False
    evaluate("window.__benchResult||null" if started[0] else "typeof S!=='undefined'&&!!S.version",
             checked if started[0] else ready)
    return True


GLib.timeout_add(400, poll)
loop.run()
app.shutdown_app()
app.window.destroy()
profile.cleanup()
if result[0] is None:
    raise SystemExit(1)
