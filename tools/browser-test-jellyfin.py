"""Drives the real Jellyfin web client in headless Chrome: signs in, loads the DVD Menus script the way
an injector would, opens the test disc's item page, and plays it with menus.

    tools/browser-test-jellyfin.py http://127.0.0.1:8096 <itemId> <user> <password>
"""
import time, sys
from playwright.sync_api import sync_playwright
B, item, user, password = sys.argv[1].rstrip("/"), sys.argv[2], sys.argv[3], sys.argv[4]
with sync_playwright() as p:
    b = p.chromium.launch(executable_path="/usr/bin/google-chrome", headless=True,
                          args=["--autoplay-policy=no-user-gesture-required", "--no-proxy-server"])
    pg = b.new_page(viewport={"width": 1280, "height": 720})
    logs = []
    pg.on("console", lambda m: logs.append(m.text))
    pg.on("pageerror", lambda e: logs.append("PAGEERROR " + str(e)))
    pg.goto(B + "/web/")
    pg.wait_for_selector("#txtManualName, input[type=text]", timeout=30000)
    time.sleep(1)
    pg.screenshot(path="/tmp/dvdmenus-jf-login.png")
    pg.fill("#txtManualName", user)
    pg.fill("#txtManualPassword", password)
    pg.keyboard.press("Enter")
    pg.wait_for_function("window.ApiClient && ApiClient.accessToken && !!ApiClient.accessToken()", timeout=30000)
    print("logged in")
    # In the Docker image the web client loads the script by itself. Elsewhere, do what the
    # JavaScript Injector plugin (or the manual loader line) would do.
    try:
        pg.wait_for_function("!!window.DvdMenus", timeout=5000)
        print("script was loaded by the web client itself")
    except Exception:
        pg.evaluate("""() => { var s=document.createElement('script'); s.src=ApiClient.getUrl('DvdMenus/web/dvdmenus.js'); document.head.appendChild(s); }""")
        pg.wait_for_function("!!window.DvdMenus", timeout=10000)
        print("script injected by the test")
    pg.wait_for_function("location.hash.indexOf('home') >= 0", timeout=20000)
    time.sleep(2)
    pg.evaluate("id => { location.hash = '#/details?id=' + id; }", item)
    try:
        pg.wait_for_selector(".itemDetailPage:not(.hide) .dvdmBtnPlayMenus:not(.hide)", timeout=20000)
    except Exception as e:
        pg.screenshot(path="/tmp/dvdmenus-jf-details-fail.png")
        print("button not found; hash:", pg.evaluate("location.hash"),
              pg.evaluate("[...document.querySelectorAll('.mainDetailButtons')].length"),
              pg.evaluate("[...document.querySelectorAll('.dvdmBtnPlayMenus')].map(b=>b.className)"), logs[-8:])
        sys.exit(1)
    time.sleep(1)
    pg.screenshot(path="/tmp/dvdmenus-jf-details.png")
    print("button present on item page")
    pg.click(".itemDetailPage:not(.hide) .dvdmBtnPlayMenus")
    pg.wait_for_function("document.querySelectorAll('.dvdm-btn').length === 3", timeout=25000)
    time.sleep(5)
    pg.keyboard.press("ArrowDown")
    pg.wait_for_function("document.querySelectorAll('.dvdm-btn')[1].classList.contains('dvdm-on')", timeout=5000)
    print("menu navigable inside Jellyfin web; hash still:", pg.evaluate("location.hash")[:20])
    pg.keyboard.press("Enter")
    pg.wait_for_function("document.querySelectorAll('.dvdm-btn').length === 0 && document.querySelector('.dvdm-video').videoWidth > 800", timeout=20000)
    time.sleep(2)
    print("title playing:", pg.evaluate("(() => { const v=document.querySelector('.dvdm-video'); return [v.videoWidth, v.videoHeight, +v.currentTime.toFixed(1), v.paused]; })()"))
    pg.screenshot(path="/tmp/dvdmenus-jf-title.png")
    pg.keyboard.press("Escape")
    time.sleep(1)
    print("closed:", pg.evaluate("document.querySelector('.dvdm-root') === null"), "still on details:", "details" in pg.evaluate("location.hash"))
    print("errors:", [l for l in logs if "PAGEERROR" in l][:5])
    b.close()
