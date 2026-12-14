#!/bin/sh
# T-U04 probe, question 7: show the HTML UI served by Mono (HttpProbe.exe) in (a) Firefox ESR kiosk and (b) a WebKitGTK window,
# under Xvfb; time how long each takes to show the page and save screenshots.
#   ui-probe.sh <folder with HttpProbe.exe and webkit-window.py> <output folder>
# Needs: xvfb x11-apps x11-utils netpbm xdotool firefox-esr python3-gi python3-gi-cairo gir1.2-webkit2-4.1 mono-runtime curl
BIN="$1"; OUT="$2"
[ -n "$BIN" ] && [ -n "$OUT" ] || { echo "usage: $0 <bin> <out>"; exit 2; }
mkdir -p "$OUT"
export DISPLAY=:99
Xvfb :99 -screen 0 1280x800x24 -nolisten tcp >/dev/null 2>&1 &
XPID=$!
sleep 1
rm -f /tmp/url
mono "$BIN/HttpProbe.exe" 120 /tmp/url > "$OUT/ui-http.log" 2>&1 &
HPID=$!
i=0; while [ ! -s /tmp/url ] && [ $i -lt 40 ]; do sleep 0.25; i=$((i+1)); done
URL=$(cat /tmp/url)
echo "server up: $(echo "$URL" | sed -E 's/k=[0-9a-f]+/k=<key>/')"
shot() { xwd -root -silent | xwdtopnm 2>/dev/null | pnmtopng > "$1"; }
now() { date +%s.%N; }

# (a) Firefox ESR, kiosk mode, fresh profile (first start on a live system always has a fresh profile)
PROF=$(mktemp -d)
cat > "$PROF/user.js" <<'EOF'
user_pref("browser.shell.checkDefaultBrowser", false);
user_pref("browser.startup.homepage_override.mstone", "ignore");
user_pref("datareporting.policy.dataSubmissionEnabled", false);
user_pref("toolkit.telemetry.reportingpolicy.firstRun", false);
user_pref("browser.aboutwelcome.enabled", false);
user_pref("app.update.enabled", false);
EOF
t0=$(now)
firefox-esr --kiosk --no-remote --profile "$PROF" "$URL" > "$OUT/ui-firefox.log" 2>&1 &
FPID=$!
xdotool search --sync --onlyvisible --class firefox > /dev/null 2>&1
t1=$(now)
# the page is in when the server has answered the API call the page makes after loading
i=0; while ! grep -q 'GET /api/ping' "$OUT/ui-http.log" && [ $i -lt 120 ]; do sleep 0.1; i=$((i+1)); done
t2=$(now)
sleep 1.5
shot "$OUT/ui-firefox-kiosk.png"
echo "firefox-esr kiosk: window after $(echo "$t1 - $t0" | bc) s, page loaded (API called) after $(echo "$t2 - $t0" | bc) s"
xdotool search --onlyvisible --class firefox getwindowgeometry 2>/dev/null | sed 's/^/  /'
kill $FPID 2>/dev/null; wait $FPID 2>/dev/null
# second start, same profile (warm)
: > /tmp/calls
n0=$(grep -c 'GET /api/ping' "$OUT/ui-http.log")
t0=$(now)
firefox-esr --kiosk --no-remote --profile "$PROF" "$URL" >> "$OUT/ui-firefox.log" 2>&1 &
FPID=$!
i=0; while [ "$(grep -c 'GET /api/ping' "$OUT/ui-http.log")" -le "$n0" ] && [ $i -lt 120 ]; do sleep 0.1; i=$((i+1)); done
t2=$(now)
echo "firefox-esr kiosk, warm start: page loaded after $(echo "$t2 - $t0" | bc) s"
kill $FPID 2>/dev/null; wait $FPID 2>/dev/null
rm -rf "$PROF"

# (b) WebKitGTK window from python3-gi
t0=$(now)
python3 "$BIN/webkit-window.py" "$URL" --snapshot "$OUT/ui-webkit-page.png" > "$OUT/ui-webkit.log" 2>&1 &
WPID=$!
xdotool search --sync --onlyvisible --name "Disk Duplicator" > /dev/null 2>&1
t1=$(now)
sleep 0.5
shot "$OUT/ui-webkit-window.png"
wait $WPID
t2=$(now)
echo "webkitgtk window: window after $(echo "$t1 - $t0" | bc) s; script log:"
sed 's/^/  /' "$OUT/ui-webkit.log" | grep -v '^  $' | head -8
# second run (warm caches)
t0=$(now)
python3 "$BIN/webkit-window.py" "$URL" --snapshot /tmp/w2.png > /tmp/w2.log 2>&1
echo "webkitgtk window, warm start: $(grep loaded /tmp/w2.log)"

kill $HPID $XPID 2>/dev/null
sed -E 's/k=[0-9a-f]+/k=<key>/' "$OUT/ui-http.log" > "$OUT/ui-http.log.tmp" && mv "$OUT/ui-http.log.tmp" "$OUT/ui-http.log"
echo "requests served:"; sed 's/^/  /' "$OUT/ui-http.log"
