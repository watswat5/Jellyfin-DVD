"""Drives the web player in headless Chrome against DvdMenus.DevServer and the test disc.

    tools/browser-test.py http://127.0.0.1:8097/DvdMenus /path/to/test-dvd.iso
"""
import sys, time, json
from playwright.sync_api import sync_playwright

url = sys.argv[1].rstrip("/") + "/web/dev.html?path=" + sys.argv[2]
with sync_playwright() as p:
    b = p.chromium.launch(executable_path="/usr/bin/google-chrome", headless=True,
                          args=["--autoplay-policy=no-user-gesture-required", "--no-proxy-server"])
    pg = b.new_page(viewport={"width": 1280, "height": 720})
    logs = []
    pg.on("console", lambda m: logs.append(m.text))
    pg.on("pageerror", lambda e: logs.append("PAGEERROR " + str(e)))
    pg.goto(url)
    pg.click("#open")
    t0 = time.time()
    pg.wait_for_function("document.querySelectorAll('.dvdm-btn').length === 3", timeout=20000)
    print("buttons drawn after %.1fs" % (time.time() - t0))
    info = lambda: pg.evaluate("""() => { const v = document.querySelector('.dvdm-video');
        const on = [...document.querySelectorAll('.dvdm-btn')].map(b => b.classList.contains('dvdm-on'));
        const r = document.querySelector('.dvdm-btn') ? document.querySelector('.dvdm-btn').getBoundingClientRect() : null;
        return {w: v.videoWidth, h: v.videoHeight, t: +v.currentTime.toFixed(2), paused: v.paused, ready: v.readyState, on,
                rect: r && [Math.round(r.left), Math.round(r.top), Math.round(r.width), Math.round(r.height)],
                msg: document.querySelector('.dvdm-msg').textContent}; }""")
    print("menu:", info())
    time.sleep(5)   # let the 4 s menu play into its still
    print("menu still:", info())
    pg.screenshot(path="/tmp/dvdmenus-menu.png")
    pg.keyboard.press("ArrowDown")
    pg.wait_for_function("document.querySelectorAll('.dvdm-btn')[1].classList.contains('dvdm-on')", timeout=5000)
    print("after down:", info()["on"])
    pg.screenshot(path="/tmp/dvdmenus-menu2.png")
    t0 = time.time()
    pg.keyboard.press("Enter")
    pg.wait_for_function("document.querySelectorAll('.dvdm-btn').length === 0 && document.querySelector('.dvdm-video').videoWidth > 800", timeout=20000)
    print("title picture after %.1fs:" % (time.time() - t0), info())
    a = info()["t"]; time.sleep(3); c = info()
    print("advancing:", a, "->", c["t"], c)
    pg.screenshot(path="/tmp/dvdmenus-title.png")
    # Subtitles: the CC button appears in the title and cycles off -> EN -> FR.
    cc = lambda: pg.evaluate("[...document.querySelectorAll('.dvdm-bar button')].filter(b => b.textContent.startsWith('CC')).map(b => [b.textContent, b.style.display])[0]")
    print("cc button:", cc())
    pg.keyboard.press("s")
    pg.wait_for_function("[...document.querySelectorAll('.dvdm-bar button')].some(b => b.textContent === 'CC EN')", timeout=10000)
    time.sleep(4)
    pg.screenshot(path="/tmp/dvdmenus-title-subtitle.png")
    print("cc after S:", cc(), info())
    t0 = time.time()
    pg.keyboard.press("m")
    pg.wait_for_function("document.querySelectorAll('.dvdm-btn').length === 3 && document.querySelector('.dvdm-video').videoWidth < 800", timeout=20000)
    print("back in menu after %.1fs:" % (time.time() - t0), info())
    # tap the first button with the mouse
    r = info()["rect"]
    pg.mouse.click(r[0] + r[2] / 2, r[1] + r[3] / 2)
    pg.wait_for_function("document.querySelectorAll('.dvdm-btn').length === 0 && document.querySelector('.dvdm-video').videoWidth > 800", timeout=20000)
    print("click on button 1 started title:", info())
    pg.keyboard.press("Escape")
    time.sleep(0.5)
    print("closed:", pg.evaluate("document.querySelector('.dvdm-root') === null"))
    print("console:", [l for l in logs if 'PAGEERROR' in l or 'rror' in l][:10])
    b.close()
