#!/usr/bin/env python3
"""Uses the settings page of the plugin as a person does, in Jellyfin's real web page.

    page.py <folder with jellyfin.dll> <folder with PersonalTv.dll> <folder with Jellyfin's built web page>

Needs what check.py needs, and playwright with a browser. Jellyfin's page brings its own way to make elements, so a
stand-in for it does not find every mistake.
"""

import re
import shutil
import sys
from pathlib import Path

from check import LISTS, LOGINS, PORTS, SERVER, House, Person, check, failures, update_guide
from playwright.sync_api import Page, expect, sync_playwright


def main(jellyfin: Path, plugin: Path, page: Path):
    house = House(jellyfin, plugin, page)
    try:
        house.start_provider("A")
        house.start_server()
        nobody = Person(None)
        nobody.ask("GET", "/Startup/User")
        nobody.ask("POST", "/Startup/User", {"Name": "Admin", "Password": "pw"})
        nobody.ask("POST", "/Startup/Complete")
        admin = Person("Admin")
        admin.ask("POST", "/Users/New", {"Name": "Mia", "Password": "pw"})
        with sync_playwright() as player:
            browser = player.chromium.launch()
            view = browser.new_page(viewport={"width": 1200, "height": 1400})
            wrong: list[str] = []
            view.on("pageerror", lambda error: wrong.append(str(error)))
            try:
                use(view, admin, Person("Mia"))
            finally:
                view.screenshot(path=house.folder / "page.png")
            check("nothing went wrong on the page", not wrong, wrong)
            browser.close()
    finally:
        for name in list(house.running):
            house.stop(name)
        print(house.folder)
    if failures:
        sys.exit(f"{len(failures)} failed")
    shutil.rmtree(house.folder)
    print("Everything is right")


def use(view: Page, admin: Person, mia: Person):
    view.goto(f"{SERVER}/web/")
    view.fill("#txtManualName", "Admin")
    view.fill("#txtManualPassword", "pw")
    view.click(".manualLoginForm button[type=submit]")
    view.get_by_text("Nothing here").wait_for()
    view.goto(f"{SERVER}/web/#/configurationpage?name=Personal%20TV")
    page = view.locator("#personalTvPage")

    view.wait_for_timeout(2000)  # Until the script of the page runs
    page.locator("[data-do=add]").click()
    expect(page.locator("[data-part=title]")).to_have_text("New Login")
    page.locator("[data-part=viewers] label", has_text="Mia").click()
    page.locator("[data-part=viewers] label", has_text="Admin").click()
    page.locator("[data-field=Name]").fill("Home")
    page.locator("[data-field=Address]").fill(f"http://127.0.0.1:{PORTS['A']}")
    page.locator("[data-field=UserName]").fill("userA")
    page.locator("[data-field=Password]").fill("wrong")
    page.locator("[type=submit]").click()
    expect(view.get_by_text("does not know this user name")).to_be_visible()
    page.locator("[data-field=Password]").fill("secretA")
    page.locator("[type=submit]").click()

    groups = page.locator("[data-part=kinds] .checkboxList")
    expect(groups).to_have_count(3)
    check("a login can be added", [login["Name"] for login in logins(admin)] == ["Home"])
    page.locator("[data-part=kinds] input[type=search]").first.fill("main")
    expect(groups.first.locator("label", has_text="Children")).to_be_hidden()
    groups.first.locator("label", has_text="Main").click()
    page.locator("[type=submit]").click()
    row = page.locator("[data-part=logins] .listItem")
    expect(row).to_contain_text("Mia")
    update_guide(admin)
    seen = {item["Name"] for item in mia.items("/LiveTv/Channels")}
    check("only the chosen group shows", seen == {"A News", "A Sport"}, seen)
    check("only to who may watch", admin.owners(LISTS["channels and titles"]) == "")

    # Coming back must work too, because Jellyfin keeps pages.
    view.goto(f"{SERVER}/web/#/home")
    view.wait_for_timeout(1500)
    view.goto(f"{SERVER}/web/#/configurationpage?name=Personal%20TV")
    page = view.locator("#personalTvPage:visible")
    page.locator("[data-part=logins] button", has_text="Edit").click()
    expect(page.locator("[data-part=kinds] .checkboxList").first.locator("input:checked")).to_have_count(1)
    page.locator("[data-field=Name]").fill("Living Room")
    page.locator("[type=submit]").click()
    expect(page.locator("[data-part=logins] .listItem")).to_contain_text("Living Room")
    check("a login can be changed", [login["Name"] for login in logins(admin)] == ["Living Room"])

    own = page.locator("label", has_text="People may add a login")
    own.click()
    view.wait_for_timeout(1000)
    page.locator("[data-part=logins] button", has_text="Remove").click()
    view.locator(".dialog button", has_text=re.compile("OK|Ok|Yes")).click()
    expect(page.locator("[data-part=logins] .listItem")).to_have_count(0)
    check("a login can be removed", logins(admin) == [])


def logins(admin: Person) -> list[dict]:
    return admin.ask("GET", LOGINS)[1]["Logins"]


if __name__ == "__main__":
    if len(sys.argv) != 4:
        sys.exit("How to use it: page.py <folder with jellyfin.dll> <folder with PersonalTv.dll> <folder with the web page>")
    main(*(Path(argument).resolve() for argument in sys.argv[1:]))
