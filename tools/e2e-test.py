#!/usr/bin/env python3
"""End-to-end check of the protocol, against the dev server or a real Jellyfin.

Uses the disc from tools/make-test-dvd.sh and plays the part of a client: waits for the menu,
moves the highlight, presses a button, skips a chapter, calls the menu back, and checks the
HLS playlist and one segment along the way.

Dev server (sessions are opened by path):
    tools/e2e-test.py http://127.0.0.1:8097/DvdMenus /path/to/test-dvd.iso

Jellyfin with the plugin (sessions are opened by library item, as a signed-in user):
    JELLYFIN_TOKEN=... tools/e2e-test.py http://127.0.0.1:8096/DvdMenus item:<itemId>
"""
import json
import os
import shutil
import subprocess
import sys
import tempfile
import time
import urllib.request

base, disc = sys.argv[1].rstrip("/"), sys.argv[2]
opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
token = os.environ.get("JELLYFIN_TOKEN")
auth = {"Authorization": f'MediaBrowser Token="{token}"'} if token else {}


def call(method, path, body=None, headers=None):
    data = json.dumps(body).encode() if body is not None else None
    req = urllib.request.Request(f"{base}/{path}", data=data, method=method,
                                 headers={"Content-Type": "application/json", **(headers or {})})
    with opener.open(req, timeout=40) as res:
        raw = res.read()
        ctype = res.headers.get("Content-Type", "")
    return json.loads(raw) if "json" in ctype and raw else raw


def wait_for(session, what, predicate, timeout=25):
    """Long-polls the state until predicate(state) holds."""
    deadline = time.time() + timeout
    state = call("GET", session["statePath"])
    while not predicate(state):
        if time.time() > deadline:
            sys.exit(f"FAIL waiting for {what}; last state: {json.dumps(state)}")
        state = call("GET", f"{session['statePath']}?since={state['seq']}&waitMs=3000")
    print(f"ok   {what}  (seq {state['seq']}, cc {state['cc']}, flushCc {state['flushCc']})")
    return state


def send(session, **message):
    call("POST", session["inputPath"], message)


def newest_segments(session, count):
    playlist = call("GET", session["streamPath"]).decode()
    newest = playlist.split("#EXT-X-DISCONTINUITY\n")[-1]
    names = [line for line in newest.splitlines() if line.startswith("seg/")][-count:]
    assert names, playlist
    return [call("GET", session["streamPath"].rsplit("/", 1)[0] + "/" + name) for name in names]


def tone(session, settle=4):
    """Pitch of the audio in the newest stretch: the test disc's English track is 440 Hz, French 880."""
    time.sleep(settle)
    with tempfile.TemporaryDirectory() as tmp:
        path = os.path.join(tmp, "s.ts")
        with open(path, "wb") as f:
            f.write(newest_segments(session, 1)[0])
        raw = subprocess.check_output(["ffmpeg", "-v", "error", "-i", path, "-vn", "-ac", "1", "-ar", "48000",
                                       "-f", "s16le", "-"])
    samples = [int.from_bytes(raw[i:i + 2], "little", signed=True) for i in range(0, len(raw) - 1, 2)]
    crossings = sum(1 for a, b in zip(samples, samples[1:]) if (a < 0) != (b < 0))
    hz = crossings / 2 / (len(samples) / 48000)
    return 440 if abs(hz - 440) < abs(hz - 880) else 880


def subtitle_bars(session, settle=5):
    """Looks for the test disc's subtitle bars in the newest stretch of the stream.

    Returns (english, french): whether each bar shows in any decoded frame. The bars are white
    blocks at known places, on for 1.5 s of every 2 s, so a few seconds of video is enough.
    """
    time.sleep(settle)
    seen = [False, False]
    with tempfile.TemporaryDirectory() as tmp:
        for data in newest_segments(session, 4):
            path = os.path.join(tmp, "s.ts")
            with open(path, "wb") as f:
                f.write(data)
            # Bars sit at x=100..300 and x=420..620 of the 720-wide disc frame, y=380..420;
            # the stream is 852 wide. Average a patch well inside each bar, per frame.
            for i, x in enumerate((140, 520)):
                raw = subprocess.check_output(
                    ["ffmpeg", "-v", "error", "-i", path, "-vf", f"crop=180:24:{x}:388,scale=1:1:flags=area",
                     "-f", "rawvideo", "-pix_fmt", "rgb24", "-"])
                pixels = [raw[j:j + 3] for j in range(0, len(raw), 3)]
                seen[i] = seen[i] or any(min(px) > 215 for px in pixels)
    return tuple(seen)


info = call("GET", "Protocol")
assert info["protocol"] == 1 and info["available"], info

if disc.startswith("item:"):
    item_id = disc[5:]
    try:
        call("POST", "Sessions", {"itemId": item_id})
        sys.exit("FAIL creating a session without signing in should be refused")
    except urllib.error.HTTPError as e:
        assert e.code == 401, e.code
    support = call("GET", "Items/" + item_id, headers=auth)
    assert support["playable"], support
    print("ok   item is reported as playable; anonymous session creation is refused")
    session = call("POST", "Sessions", {"itemId": item_id}, headers=auth)
else:
    session = call("POST", "Sessions", {"path": disc})
print("session", session["sessionId"][:8])

menu = wait_for(session, "menu still with three buttons",
                lambda s: s["domain"] == "menu" and s["still"] and len(s["buttons"]) == 3)
assert menu["highlighted"] == 1, menu
first = menu["buttons"][0]
assert abs(first["x"] - 110 / 720) < 0.01 and abs(first["y"] - 90 / 480) < 0.01, first
assert abs(first["w"] - 500 / 720) < 0.01 and abs(first["h"] - 70 / 480) < 0.01, first

playlist = call("GET", session["streamPath"]).decode()
assert playlist.count("#EXTINF") >= 3, playlist
menu_segments = playlist.count("#EXTINF")

send(session, action="down")
wait_for(session, "highlight moved to button 2", lambda s: s["highlighted"] == 2)

send(session, action="pointer", x=0.5, y=125 / 480, activate=False)
wait_for(session, "pointer selected button 1", lambda s: s["highlighted"] == 1)

send(session, action="button", button=2, activate=True)
title = wait_for(session, "button 2 started the title at chapter 2",
                 lambda s: s["domain"] == "title" and s["chapter"] == 2 and not s["buttons"])
assert title["flushCc"] > menu["cc"], "activation should ask clients to flush"
assert title["cc"] >= title["flushCc"], title

time.sleep(3)
playlist = call("GET", session["streamPath"]).decode()
assert "#EXT-X-DISCONTINUITY\n" in playlist, playlist
assert playlist.count("#EXTINF") > menu_segments, playlist

segment = [line for line in playlist.splitlines() if line.startswith("seg/")][-1]
data = call("GET", session["streamPath"].rsplit("/", 1)[0] + "/" + segment)
assert len(data) > 10_000, len(data)
if shutil.which("ffprobe"):
    with tempfile.NamedTemporaryFile(suffix=".ts") as f:
        f.write(data)
        f.flush()
        probe = json.loads(subprocess.check_output(
            ["ffprobe", "-v", "error", "-show_streams", "-of", "json", f.name]))
    kinds = {s["codec_type"]: s for s in probe["streams"]}
    assert kinds["video"]["codec_name"] == "h264" and kinds["audio"]["codec_name"] == "aac", probe
    v = kinds["video"]
    assert v["height"] == 480 and 850 <= v["width"] <= 854, (v["width"], v["height"])  # 16:9, square pixels
    print(f"ok   segment {segment}: h264 {v['width']}x{v['height']} + aac")

send(session, action="next")
skipped = wait_for(session, "next chapter, with a flush",
                   lambda s: s["chapter"] == 3 and s["flushCc"] > title["flushCc"])

send(session, action="pause")
wait_for(session, "paused", lambda s: s["paused"])
send(session, action="play")
wait_for(session, "resumed", lambda s: not s["paused"])

time.sleep(3)  # let this stretch produce a segment, so the next jump gets a new cc
send(session, action="menu", menu="root")  # the test disc has no root menu: exercises the fallback
back = wait_for(session, "menu call returned to the menu, with a flush",
                lambda s: s["domain"] == "menu" and len(s["buttons"]) == 3
                and s["flushCc"] > skipped["flushCc"])

send(session, action="button", button=1, activate=True)
plain = wait_for(session, "button 1 started the title at chapter 1",
                 lambda s: s["domain"] == "title" and s["chapter"] == 1)

# Subtitles. The disc starts with them off and offers English and French.
if shutil.which("ffmpeg"):
    plain = wait_for(session, "the title lists two subtitle tracks, none shown",
                     lambda s: [t.get("lang") for t in s.get("subtitles", [])] == ["en", "fr"]
                     and s["subtitle"] == 0 and s["domain"] == "title")
    assert subtitle_bars(session) == (False, False), "subtitles are off: no bar expected"
    print("ok   no subtitle in the picture while off")

    send(session, action="subtitle", stream=1)
    on = wait_for(session, "viewer picked English, with a flush",
                  lambda s: s["subtitle"] == 1 and s["flushCc"] > plain["flushCc"])
    assert subtitle_bars(session) == (True, False), "English bar expected, French not"
    print("ok   English subtitle is in the picture")

    send(session, action="subtitle", stream=2)
    wait_for(session, "viewer picked French", lambda s: s["subtitle"] == 2)
    assert subtitle_bars(session) == (False, True), "French bar expected, English not"
    print("ok   French subtitle is in the picture")

    send(session, action="subtitle", stream=0)
    wait_for(session, "viewer turned subtitles off", lambda s: s["subtitle"] == 0)
    assert subtitle_bars(session) == (False, False), "no bar expected after turning off"
    print("ok   subtitle gone again")

    # The disc's own way: menu button 3 runs "subtitle = French on" and starts the title.
    send(session, action="menu", menu="root")
    wait_for(session, "back in the menu", lambda s: s["domain"] == "menu" and len(s["buttons"]) == 3)
    send(session, action="button", button=3, activate=True)
    wait_for(session, "menu button 3 turned French on through the disc itself",
             lambda s: s["domain"] == "title" and s["subtitle"] == 2)
    assert subtitle_bars(session) == (False, True), "French bar expected after the disc's own command"
    print("ok   French subtitle is in the picture, chosen by the disc")

    # Audio. Button 3 also switched the disc to its French track.
    french = wait_for(session, "the title lists two audio tracks; the disc chose French",
                      lambda s: [t.get("lang") for t in s.get("audioTracks", [])] == ["en", "fr"] and s["audio"] == 2)
    assert french["audioTracks"][0]["format"] == "ac3", french["audioTracks"]
    assert tone(session) == 880, "French track (880 Hz) expected"
    print("ok   French audio is playing, chosen by the disc")

    send(session, action="audio", stream=1)
    wait_for(session, "viewer picked English audio, with a flush",
             lambda s: s["audio"] == 1 and s["flushCc"] > french["flushCc"])
    assert tone(session) == 440, "English track (440 Hz) expected"
    print("ok   English audio is playing")

    send(session, action="audio", stream=2)
    wait_for(session, "viewer picked French audio", lambda s: s["audio"] == 2)
    assert tone(session) == 880, "French track (880 Hz) expected"
    print("ok   French audio is playing again")

    send(session, action="menu", menu="root")
    wait_for(session, "back in the menu", lambda s: s["domain"] == "menu" and len(s["buttons"]) == 3)
    send(session, action="button", button=1, activate=True)
    wait_for(session, "button 1 again: the disc's own choice (English) replaces the viewer's pick",
             lambda s: s["domain"] == "title" and s["chapter"] == 1 and s["audio"] == 1)

    # Chapters and time.
    described = wait_for(session, "the title describes itself",
                         lambda s: s.get("durationMs") and len(s.get("chapters", [])) == 3)
    starts = [c["startMs"] for c in described["chapters"]]
    assert abs(described["durationMs"] - 30000) < 700, described["durationMs"]
    assert starts[0] == 0 and abs(starts[1] - 10000) < 700 and abs(starts[2] - 20000) < 700, starts
    print(f"ok   duration {described['durationMs']} ms, chapters start at {starts}")

    time.sleep(3)  # let this stretch produce a segment, so the jump gets a new cc
    send(session, action="chapter", number=3)
    third = wait_for(session, "chapter 3 chosen from the list, with a flush and the new stretch's start time",
                     lambda s: s["chapter"] == 3 and s["flushCc"] > described["flushCc"]
                     and s.get("ccTimeMs") is not None and s["cc"] >= s["flushCc"])
    assert abs(third["ccTimeMs"] - starts[2]) < 700, (third["ccTimeMs"], starts[2])
    print(f"ok   the stretch after the jump starts at {third['ccTimeMs']} ms of the title")
    send(session, action="chapter", number=1)
    wait_for(session, "chapter 1 chosen from the list", lambda s: s["chapter"] == 1)

    send(session, action="seek", timeMs=15000)
    sought = wait_for(session, "seek to 0:15 landed in chapter 2", lambda s: s["chapter"] == 2)
    for _ in range(10):
        sought = call("GET", session["statePath"])
        if 13000 <= sought["timeMs"] <= 19500:
            break
        time.sleep(0.5)
    assert 13000 <= sought["timeMs"] <= 19500, sought["timeMs"]
    print(f"ok   after seeking to 15000 ms the disc reports {sought['timeMs']} ms")

    send(session, action="chapter", number=1)
    wait_for(session, "back to chapter 1", lambda s: s["chapter"] == 1)
send(session, action="seek", fraction=0.7)  # chapter 3 starts about two thirds in
wait_for(session, "seek landed in chapter 3", lambda s: s["domain"] == "title" and s["chapter"] == 3)
wait_for(session, "title ended and the disc returned to its menu by itself",
         lambda s: s["domain"] == "menu" and s["still"] and len(s["buttons"]) == 3, timeout=30)

call("DELETE", "Sessions/" + session["sessionId"])
try:
    call("GET", session["statePath"])
    sys.exit("FAIL session still exists after DELETE")
except urllib.error.HTTPError as e:
    assert e.code == 404
print("ok   session closed\nALL PASSED")
