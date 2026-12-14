#!/usr/bin/env python3
# T-U04 probe, question 7 option (b): the smallest app window around WebKitGTK (python3-gi + gir1.2-webkit2-4.1).
#   webkit-window.py <url> [--snapshot out.png] [--seconds N]
# Shows <url> in an undecorated-looking app window (no address bar, no tabs, no menus); only http://127.0.0.1 is allowed to load.
# With --snapshot it saves a PNG of the page after loading and quits (used under Xvfb to time startup and check rendering).
import sys, time, argparse
import gi
gi.require_version("Gtk", "3.0")
gi.require_version("WebKit2", "4.1")
from gi.repository import Gtk, WebKit2, GLib

t0 = time.monotonic()
ap = argparse.ArgumentParser()
ap.add_argument("url")
ap.add_argument("--snapshot")
ap.add_argument("--seconds", type=float, default=0)
a = ap.parse_args()

win = Gtk.Window(title="Disk Duplicator")
win.set_default_size(1100, 700)
win.connect("destroy", Gtk.main_quit)

ctx = WebKit2.WebContext.get_default()
ctx.set_cache_model(WebKit2.CacheModel.DOCUMENT_VIEWER)
view = WebKit2.WebView.new_with_context(ctx)
s = view.get_settings()
s.set_enable_developer_extras(False)
s.set_enable_write_console_messages_to_stdout(True)
win.add(view)

def decide(v, decision, kind):
    # Kiosk rule: navigation only inside the local UI server.
    if kind == WebKit2.PolicyDecisionType.NAVIGATION_ACTION:
        uri = decision.get_navigation_action().get_request().get_uri()
        if not uri.startswith("http://127.0.0.1:"):
            decision.ignore()
            return True
    return False
view.connect("decide-policy", decide)
view.connect("context-menu", lambda *x: True)      # no right-click menu

def snap_done(v, res, path):
    surf = v.get_snapshot_finish(res)
    surf.write_to_png(path)
    print("snapshot %s after %.2f s" % (path, time.monotonic() - t0), flush=True)
    Gtk.main_quit()

def loaded(v, ev):
    if ev == WebKit2.LoadEvent.FINISHED:
        print("loaded after %.2f s" % (time.monotonic() - t0), flush=True)
        if a.snapshot:
            # wait a little for the fetch() of the page to fill in its status line
            GLib.timeout_add(700, lambda: v.get_snapshot(WebKit2.SnapshotRegion.VISIBLE, WebKit2.SnapshotOptions.NONE, None, snap_done, a.snapshot) and False)
view.connect("load-changed", loaded)

view.load_uri(a.url)
win.show_all()
print("window shown after %.2f s" % (time.monotonic() - t0), flush=True)
if a.seconds:
    GLib.timeout_add(int(a.seconds * 1000), Gtk.main_quit)
Gtk.main()
