"""Screenshots der Weboberfläche (Handy und PC) für die Vorschau. Aufruf: shot.py <url> <ausgabeordner> <modus>
modus: desktop | mobile"""
import re
import sys
import time
from pathlib import Path

import pyotp
from playwright.sync_api import sync_playwright

BASE, OUT, MODE = sys.argv[1].rstrip("/"), Path(sys.argv[2]), sys.argv[3]
OUT.mkdir(parents=True, exist_ok=True)
PAGES = ["/", "/events", "/sites", "/sites/1", "/notifications", "/holidays", "/admin", "/admin/receivers",
         "/admin/users", "/admin/appearance", "/admin/health", "/account"]
NEWPW = "Vorschau-Passwort-2026!"


def settle(page):
    page.wait_for_load_state("load")
    time.sleep(2)


def login(page):
    for pw in ("admin", NEWPW):
        page.goto(BASE + "/login")
        settle(page)
        page.fill("input[autocomplete=username]", "admin")
        page.fill("input[autocomplete=current-password]", pw)
        page.click("button[type=submit]")
        settle(page)
        if not page.url.rstrip("/").endswith("/login"):
            break
    for _ in range(4):
        if "/login" not in page.url:
            return
        page.screenshot(path=str(OUT / f"login-step-{_}.png"), full_page=True)
        if page.locator("input[autocomplete=new-password]").count():
            pw = page.locator("input[autocomplete=new-password]")
            for i in range(pw.count()):
                pw.nth(i).fill(NEWPW)
        elif page.locator(".totpsecret").count():
            secret = re.sub(r"\s", "", page.locator(".totpsecret").inner_text())
            page.fill("input[autocomplete=one-time-code]", pyotp.TOTP(secret).now())
        page.click("button[type=submit]")
        settle(page)


with sync_playwright() as p:
    browser = p.chromium.launch()
    if MODE == "mobile":
        ctx = browser.new_context(viewport={"width": 390, "height": 844}, is_mobile=True, has_touch=True,
                                  device_scale_factor=2, ignore_https_errors=True)
    else:
        ctx = browser.new_context(viewport={"width": 1440, "height": 900}, ignore_https_errors=True)
    page = ctx.new_page()
    page.goto(BASE + "/login")
    settle(page)
    page.screenshot(path=str(OUT / "00-login.png"), full_page=True)
    login(page)
    for i, path in enumerate(PAGES, start=1):
        page.goto(BASE + path)
        settle(page)
        name = path.strip("/").replace("/", "-") or "uebersicht"
        page.screenshot(path=str(OUT / f"{i:02d}-{name}.png"), full_page=True)
    if MODE == "mobile":
        page.goto(BASE + "/")
        settle(page)
        page.click(".navtoggle")
        time.sleep(0.5)
        page.screenshot(path=str(OUT / "99-menue-offen.png"))
        page.click(".navpanel a[href='events']") if page.locator(".navpanel a[href='events']").count() else None
        time.sleep(1.5)
        page.screenshot(path=str(OUT / "99-nach-klick.png"))
    browser.close()
