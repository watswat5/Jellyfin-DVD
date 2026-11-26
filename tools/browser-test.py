"""Drives the web player in headless Chrome against DvdMenus.DevServer and the test disc.

    tools/browser-test.py http://127.0.0.1:8097/DvdMenus /path/to/test-dvd.iso

Needs Python playwright and Google Chrome (for H.264). Screenshots go to /tmp/dvdmenus-*.png.
"""
import sys
import time

from playwright.sync_api import sync_playwright

url = sys.argv[1].rstrip("/") + "/web/dev.html?path=" + sys.argv[2]

with sync_playwright() as p:
    browser = p.chromium.launch(executable_path="/usr/bin/google-chrome", headless=True,
                                args=["--autoplay-policy=no-user-gesture-required", "--no-proxy-server"])
    page = browser.new_page(viewport={"width": 1280, "height": 720})
    errors = []
    page.on("pageerror", lambda e: errors.append(str(e)))

    def state(field):
        return page.evaluate("f => window.dvdPlayer.state && window.dvdPlayer.state[f]", field)

    def wait(what, expression, timeout=20000):
        started = time.time()
        page.wait_for_function(expression, timeout=timeout)
        print(f"ok   {what}  ({time.time() - started:.1f}s)")

    def seconds(selector):
        parts = [int(x) for x in page.inner_text(selector).split(":")]
        return sum(v * 60 ** i for i, v in enumerate(reversed(parts)))

    BUTTONS = "document.querySelectorAll('.dvdm-btn')"
    IN_TITLE = f"{BUTTONS}.length === 0 && document.querySelector('.dvdm-video').videoWidth > 800"
    LIST_ITEMS = "document.querySelectorAll('.dvdm-list:not(.dvdm-hidden) .dvdm-item')"

    page.goto(url)
    page.click("#open")

    # ---- disc menu: arrows and Enter belong to the disc
    wait("menu shows three buttons", f"{BUTTONS}.length === 3")
    assert page.evaluate("document.querySelector('.dvdm-bottom').classList.contains('dvdm-hidden')"), \
        "film controls must stay hidden in a menu"
    time.sleep(5)  # let the 4 s menu play into its still
    page.keyboard.press("ArrowDown")
    wait("Down moves the highlight to button 2", f"{BUTTONS}[1].classList.contains('dvdm-on')", 5000)
    page.screenshot(path="/tmp/dvdmenus-menu.png")
    page.keyboard.press("Enter")  # button 2: play from chapter 2
    wait("Enter starts the title", IN_TITLE)

    # ---- film controls
    wait("the seek bar shows the title's length", "document.querySelectorAll('.dvdm-time')[1].textContent === '0:30'")
    assert page.evaluate("document.querySelectorAll('.dvdm-mark').length") == 2, "two chapter marks expected"
    time.sleep(3)
    page.mouse.move(640, 300)  # wake the controls
    elapsed = seconds(".dvdm-time")
    assert 9 <= elapsed <= 17, f"clock should be a few seconds into chapter 2 (starts 0:10), shows {elapsed}s"
    print(f"ok   clock reads {elapsed}s shortly after starting chapter 2")

    page.keyboard.press("s")
    wait("S opens the subtitle list: Off, English, French", f"{LIST_ITEMS}.length === 3", 5000)
    assert page.evaluate(f"[...{LIST_ITEMS}].map(i => i.firstChild.textContent)") == ["Off", "English", "French"]
    page.screenshot(path="/tmp/dvdmenus-subtitle-list.png")
    page.keyboard.press("ArrowDown")
    page.keyboard.press("Enter")
    wait("picking English turns subtitles on", "window.dvdPlayer.state.subtitle === 1", 10000)
    wait("the CC button says which track is on",
         "[...document.querySelectorAll('.dvdm-buttons button')].some(b => b.textContent === 'CC EN')", 10000)

    page.keyboard.press("a")
    wait("A opens the audio list with two tracks", f"{LIST_ITEMS}.length === 2", 5000)
    assert "AC3" in page.evaluate(f"{LIST_ITEMS}[0].lastChild.textContent")
    page.click(".dvdm-item >> text=French")
    wait("clicking French switches the audio", "window.dvdPlayer.state.audio === 2", 10000)

    time.sleep(3)
    page.keyboard.press("c")
    wait("C opens the scene list with three chapters", f"{LIST_ITEMS}.length === 3", 5000)
    page.click(".dvdm-item >> text=Chapter 3")
    wait("choosing chapter 3 jumps there", "window.dvdPlayer.state.chapter === 3", 10000)
    time.sleep(3)
    page.mouse.move(640, 310)
    elapsed = seconds(".dvdm-time")
    assert 18 <= elapsed <= 27, f"clock should be in chapter 3 (starts 0:20), shows {elapsed}s"
    print(f"ok   clock reads {elapsed}s in chapter 3")
    page.screenshot(path="/tmp/dvdmenus-title-controls.png")

    page.keyboard.press("ArrowLeft")  # Jellyfin's step back: 10 s
    wait("Left steps back into chapter 2", "window.dvdPlayer.state.chapter === 2", 10000)

    page.keyboard.press("k")
    wait("K pauses", "window.dvdPlayer.state.paused === true && document.querySelector('.dvdm-video').paused", 5000)
    page.keyboard.press(" ")
    wait("Space resumes", "window.dvdPlayer.state.paused === false && !document.querySelector('.dvdm-video').paused", 5000)

    page.keyboard.press("m")
    assert page.evaluate("document.querySelector('.dvdm-video').muted") is True
    page.keyboard.press("m")
    page.keyboard.press("ArrowDown")
    assert abs(page.evaluate("document.querySelector('.dvdm-video').volume") - 0.9) < 0.01
    print("ok   M mutes, Down lowers the volume")

    # ---- back to the disc
    page.keyboard.press("d")
    wait("D calls the disc menu", f"{BUTTONS}.length === 3 && document.querySelector('.dvdm-video').videoWidth < 800")
    box = page.evaluate(f"(() => {{ const r = {BUTTONS}[0].getBoundingClientRect(); return [r.left + r.width / 2, r.top + r.height / 2]; }})()")
    page.mouse.click(*box)
    wait("clicking button 1 starts the title", IN_TITLE)
    page.keyboard.press("Escape")
    time.sleep(0.5)
    assert page.evaluate("document.querySelector('.dvdm-root') === null"), "Esc should close the player"
    assert not errors, errors
    print("ok   closed\nALL PASSED")
    browser.close()
