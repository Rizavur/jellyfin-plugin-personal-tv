#!/usr/bin/env python3
"""Runs the plugin in a real Jellyfin, with pretend providers and people, and tries to see what belongs to others.

    check.py <folder with jellyfin.dll> <folder with PersonalTv.dll>

Needs dotnet and ffmpeg. Everything happens in a new folder, and never on a server that somebody uses.
"""

import json
import shutil
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request
from pathlib import Path
from urllib.parse import quote

HERE = Path(__file__).resolve().parent
SERVER = "http://127.0.0.1:8096"
PORTS = {"A": 9101, "B": 9102}
LOGINS = "/PersonalTv/Logins"
VIDEO = ["-f", "lavfi", "-i", "testsrc2=size=640x360:rate=25", "-f", "lavfi", "-i", "sine", "-t", "60"]
FILM = 600  # Seconds
PLAYER = {
    "DirectPlayProfiles": [{"Type": "Video", "Container": "ts,mpegts,mp4"}],
    "TranscodingProfiles": [{"Type": "Video", "Container": "ts", "VideoCodec": "h264", "AudioCodec": "aac", "Protocol": "hls"}],
}
# Nothing here may go through a proxy.
web = urllib.request.build_opener(urllib.request.ProxyHandler({}))
failures = []


def check(what: str, is_right: bool, seen=None):
    print("ok  " if is_right else "BAD ", what, "" if is_right else seen)
    if not is_right:
        failures.append(what)


def wait(until, seconds: float = 60) -> bool:
    end = time.time() + seconds
    while time.time() < end:
        if until():
            return True
        time.sleep(0.3)
    return False


class Person:
    """Somebody with an account, asking the server like an app does."""

    def __init__(self, name: str | None):
        self.token, self.id = None, None
        if name:
            answer = self.ask("POST", "/Users/AuthenticateByName", {"Username": name, "Pw": "pw"})[1]
            self.token, self.id = answer["AccessToken"], answer["User"]["Id"]

    def open(self, method: str, path: str, body=None):
        headers = {"Authorization": 'MediaBrowser Client="Check", Device="Check", DeviceId="check", Version="1"'}
        if self.token:
            headers["Authorization"] += f', Token="{self.token}"'
        if body is not None:
            headers["Content-Type"] = "application/json"
        data = None if body is None else json.dumps(body).encode()
        return web.open(urllib.request.Request(SERVER + path, data, headers, method=method), timeout=60)

    def ask(self, method: str, path: str, body=None):
        try:
            with self.open(method, path, body) as answer:
                text = answer.read()
                return answer.status, json.loads(text) if text else None
        except urllib.error.HTTPError as problem:
            return problem.code, None

    def items(self, path: str) -> list[dict]:
        return self.ask("GET", f"{path}{'&' if '?' in path else '?'}userId={self.id}&limit=1000")[1]["Items"]

    def channels(self) -> dict[str, dict]:
        return {channel["Name"]: channel for channel in self.items("/LiveTv/Channels")}

    def owners(self, path: str) -> str:
        """Whose channels and titles are in a list, such as "AB"."""
        return "".join(sorted({item["Name"][0] for item in self.items(path)}))

    def play(self, channel: str):
        body = {"UserId": self.id, "AutoOpenLiveStream": True, "MaxStreamingBitrate": 10**8, "DeviceProfile": PLAYER}
        answer = self.ask("POST", f"/Items/{channel}/PlaybackInfo?userId={self.id}", body)[1]
        return (answer or {}).get("MediaSources", [None])[0] if (answer or {}).get("MediaSources") else None

    def stop(self, source: dict):
        self.ask("POST", "/LiveStreams/Close?liveStreamId=" + quote(source["LiveStreamId"]))


class House:
    """The server and the providers."""

    def __init__(self, jellyfin: Path, plugin: Path, page: Path | None = None):
        self.jellyfin = jellyfin
        self.page = ["--webdir", page] if page else ["--nowebclient"]
        self.folder = Path(tempfile.mkdtemp(prefix="personal-tv-"))
        self.running: dict[str, subprocess.Popen] = {}
        subprocess.run(
            ["ffmpeg", "-v", "error", *VIDEO, "-c:v", "libx264", "-preset", "ultrafast", "-g", "25", "-c:a", "aac",
             "-f", "mpegts", self.folder / "video.ts"],
            check=True,
        )  # fmt: skip
        # Jellyfin does not remember the place in what is shorter than five minutes.
        film = ["-f", "lavfi", "-i", "testsrc2=size=160x90:rate=10", "-f", "lavfi", "-i", "sine", "-t", str(FILM)]
        film += ["-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", self.folder / "film.mp4"]
        subprocess.run(["ffmpeg", "-v", "error", *film], check=True)
        place = self.folder / "data/plugins/Personal TV_0.0.0.0"
        place.mkdir(parents=True)
        shutil.copy(plugin / "PersonalTv.dll", place)

    def start_provider(self, name: str):
        self.start(name, [sys.executable, HERE / "provider.py", str(PORTS[name]), name, self.folder / "video.ts",
                          self.folder / "film.mp4"])  # fmt: skip

    def start_server(self):
        folders = [part for name in ("data", "cache", "log", "config") for part in (f"--{name}dir", self.folder / name)]
        self.start("server", ["dotnet", self.jellyfin / "jellyfin.dll", *self.page, *folders])

        def answers():
            try:
                # While it starts, it answers everything with a page that says so.
                return b'"Version"' in web.open(SERVER + "/System/Info/Public", timeout=2).read()
            except OSError:
                return False

        if not wait(answers, 90):
            sys.exit(f"Jellyfin does not start. See {self.folder}")

    def start(self, name: str, command: list):
        with open(self.folder / f"{name}.log", "ab") as log:
            self.running[name] = subprocess.Popen(command, stdout=log, stderr=log, cwd=self.folder)

    def stop(self, name: str):
        program = self.running.pop(name)
        program.terminate()
        try:
            program.wait(30)
        except subprocess.TimeoutExpired:
            program.kill()

    def watching(self, name: str, what: str = "watching") -> int:
        return json.load(web.open(f"http://127.0.0.1:{PORTS[name]}/{what}"))

    def written(self) -> str:
        return "".join(file.read_text(errors="ignore") for file in self.folder.rglob("*.log"))


def update_guide(admin: Person, starts: bool = False):
    update(admin, "RefreshGuide", starts)


def update(admin: Person, what: str, starts: bool):
    task = next(task["Id"] for task in admin.ask("GET", "/ScheduledTasks")[1] if task["Key"] == what)
    if starts:
        admin.ask("POST", f"/ScheduledTasks/Running/{task}")
    time.sleep(1)
    wait(lambda: admin.ask("GET", f"/ScheduledTasks/{task}")[1]["State"] == "Idle", 120)


LISTS = {
    "channels and titles": "/Items?recursive=true&includeItemTypes=LiveTvProgram,LiveTvChannel",
    "on now": "/LiveTv/Programs/Recommended?isAiring=true",
    "guide": "/LiveTv/Programs",
    # Without recordings, which belong to everyone.
    "search": "/Items?searchTerm=show&recursive=true&includeItemTypes=LiveTvProgram,LiveTvChannel",
}


def check_lists(when: str, **expected: tuple[Person, str]):
    for name, (person, owners) in expected.items():
        for what, path in LISTS.items():
            seen = person.owners(path)
            # The search stops after some hits, so with two logins it may show only one of them.
            is_right = seen == owners or (what == "search" and seen and set(seen) < set(owners))
            check(f"{when}: {what} of {name}", bool(is_right), seen)


def main(jellyfin: Path, plugin: Path):
    house = House(jellyfin, plugin)
    try:
        for name in PORTS:
            house.start_provider(name)
        house.start_server()
        run(house)
        check("no password in any log", "secret" not in house.written())
    finally:
        for name in list(house.running):
            house.stop(name)
    if failures:
        sys.exit(f"{len(failures)} failed. Everything is in {house.folder}")
    shutil.rmtree(house.folder)
    print("Everything is right")


def run(house: House):
    nobody = Person(None)
    nobody.ask("GET", "/Startup/User")
    nobody.ask("POST", "/Startup/User", {"Name": "Admin", "Password": "pw"})
    nobody.ask("POST", "/Startup/Complete")
    admin = Person("Admin")
    for name in ("Mia", "Ben"):
        admin.ask("POST", "/Users/New", {"Name": name, "Password": "pw"})
    mia, ben = Person("Mia"), Person("Ben")

    check("nobody gets in without an account", nobody.ask("GET", LOGINS)[0] == 401)
    draft = {"Address": f"127.0.0.1:{PORTS['A']}", "UserName": "userA", "Password": "secretA"}
    check("people cannot lead the server into the home network", mia.ask("POST", LOGINS, draft)[0] == 422)
    check("a wrong password is refused", admin.ask("POST", LOGINS, draft | {"Password": "no"})[0] == 422)
    places = {}
    for name, person in (("A", mia), ("B", ben)):
        draft = {"Address": f"127.0.0.1:{PORTS[name]}", "UserName": f"user{name}", "Password": f"secret{name}"}
        login = admin.ask("POST", LOGINS, draft | {"Name": name, "Viewers": [person.id]})[1]
        places[name] = f"{LOGINS}/{login['Id']}"
        admin.ask("PUT", places[name] + "/Choice", {"Groups": {"1": [], "2": []}, "Changes": {}})
    update_guide(admin)
    check_lists("at first", mia=(mia, "A"), ben=(ben, "B"), admin=(admin, ""))

    check_watching(house, mia, ben)
    check_changes(house, admin, mia, ben, places)
    check_recording(house, admin, ben)
    check_library(house, admin, mia, ben, places)
    check_catch_up(house, admin, mia, ben, places)

    admin.ask("DELETE", places["A"])
    check("a removed login is hidden at once", mia.owners(LISTS["channels and titles"]) + mia.owners(TITLES["films and shows"]) == "")
    update_guide(admin)
    check("its libraries go too", wait(lambda: names_of(admin) == {"B Films", "B Shows"}), names_of(admin))
    house.stop("server")
    house.start_server()
    check_lists("after removing and a restart", mia=(mia, ""), ben=(ben, "B"), admin=(admin, ""))
    check_titles("after removing and a restart", mia=(mia, ""), ben=(ben, "B"), admin=(admin, ""))


TITLES = {
    "films and shows": "/Items?recursive=true&includeItemTypes=Movie,Series",
    "seasons and episodes": "/Items?recursive=true&includeItemTypes=Episode&fields=Path&sortBy=SeriesName",
    "search for films": "/Items?searchTerm=film&recursive=true&includeItemTypes=Movie",
    "libraries": "/UserViews",
}


def names_of(admin: Person) -> set[str]:
    return {folder["Name"] for folder in admin.ask("GET", "/Library/VirtualFolders")[1]} - {"Recordings"}


def check_titles(when: str, **expected: tuple[Person, str]):
    for name, (person, owners) in expected.items():
        for what, path in TITLES.items():
            items = [item for item in person.items(path) if item.get("CollectionType") != "livetv" and item["Type"] != "Channel" and item["Name"] != "Recordings"]  # fmt: skip
            seen = "".join(sorted({(item.get("SeriesName") or item["Name"])[0] for item in items}))
            check(f"{when}: {what} of {name}", seen == owners, seen)
        latest = person.ask("GET", f"/Items/Latest?userId={person.id}")[1]
        seen = "".join(sorted({(item.get("SeriesName") or item["Name"])[0] for item in latest}))
        check(f"{when}: newest of {name}", seen == owners, seen)


def check_library(house: House, admin: Person, mia: Person, ben: Person, places: dict[str, str]):
    everything = {"IsOn": True, "Groups": {"5": [], "8": []}}
    # Ben may use only certain libraries, and none was chosen for him.
    policy = admin.ask("GET", f"/Users/{ben.id}")[1]["Policy"] | {"EnableAllFolders": False, "EnabledFolders": []}
    admin.ask("POST", f"/Users/{ben.id}/Policy", policy)
    for place in places.values():
        choice = admin.ask("GET", place + "/Choice")[1]
        admin.ask("PUT", place + "/Choice", choice | {"Films": everything, "Shows": everything})
    films, episodes = TITLES["films and shows"], TITLES["seasons and episodes"]
    arrived = wait(lambda: all(len(person.items(films)) == 3 and len(person.items(episodes)) == 4 for person in (mia, ben)), 120)
    check("films and shows arrive", arrived, [len(person.items(way)) for person in (mia, ben) for way in (films, episodes)])
    check_titles("with films", mia=(mia, "A"), ben=(ben, "B"), admin=(admin, ""))

    film = next((item for item in mia.items(films + "&fields=Overview") if item["Name"] == "A Film"), {})
    check("a film has its real name and what the provider says", (film.get("ProductionYear"), film.get("Overview")) == (2001, "What happens"), film)
    theirs = next(item["Id"] for item in ben.items(films) if item["Type"] == "Movie")
    check("the page of a hidden film", mia.ask("GET", f"/Items/{theirs}?userId={mia.id}")[0] in (403, 404))
    check("a hidden film does not play", mia.play(theirs) is None)
    check_film(house, mia, film["Id"])

    admin.ask("PUT", places["B"], {"Viewers": [mia.id, ben.id]})
    check_titles("shared", mia=(mia, "AB"), ben=(ben, "B"))
    admin.ask("PUT", places["B"], {"Viewers": [ben.id]})
    house.stop("A")
    update(admin, "PersonalTvLibrary", starts=True)
    check_titles("while the provider is down", mia=(mia, "A"), ben=(ben, "B"))
    house.start_provider("A")
    admin.ask("POST", "/Library/Refresh")
    update(admin, "RefreshLibrary", starts=False)
    check_titles("after everything was read again", mia=(mia, "A"), ben=(ben, "B"), admin=(admin, ""))
    check("the place in the film is still known", mia.ask("GET", f"/Items/{film['Id']}?userId={mia.id}")[1]["UserData"]["PlaybackPositionTicks"] > 0)


def check_film(house: House, mia: Person, film: str):
    begin = time.time()
    source = mia.play(film)
    print(f"     ready to play after {time.time() - begin:.1f} s")
    real = (house.folder / "film.mp4").read_bytes()
    check("a film plays as it is, through the server", bool(source and source["SupportsDirectPlay"] and not source["IsRemote"]), source)
    check("its length is known", bool(source) and abs(source.get("RunTimeTicks", 0) / 10**7 - FILM) < 2, source)
    check("the app learns nothing about the provider or the link", not any(
        secret in json.dumps(source) for secret in ("secretA", "userA", str(PORTS["A"]), "seal", "8096")), source)  # fmt: skip
    way = f"/Videos/{film}/stream?static=true&mediaSourceId={source['Id']}"
    with mia.open("GET", way) as video:
        check("all of the film arrives", video.read() == real)
    headers = {"Range": f"bytes={len(real) - 1000}-", "Authorization": f'MediaBrowser Token="{mia.token}"'}
    with web.open(urllib.request.Request(SERVER + way, headers=headers), timeout=60) as video:
        check("a player can jump", video.status == 206 and video.read() == real[-1000:], video.status)
    check("never more connections than allowed", house.watching("A", "refused") == 0, house.watching("A", "refused"))
    played = {"ItemId": film, "MediaSourceId": source["Id"], "PositionTicks": FILM // 3 * 10**7}
    mia.ask("POST", "/Sessions/Playing", played | {"PositionTicks": 0})
    mia.ask("POST", "/Sessions/Playing/Stopped", played)
    resume = lambda: [item["Name"] for item in mia.items("/UserItems/Resume?mediaTypes=Video")]  # noqa: E731
    check("it can be continued later", wait(lambda: resume() == ["A Film"], 10), resume())

    mine = next(iter(mia.channels().values()))["Id"]
    channel = mia.play(mine)
    check("a channel plays right after a film", bool(channel), channel)
    if channel:
        mia.stop(channel)


def check_catch_up(house: House, admin: Person, mia: Person, ben: Person, places: dict[str, str]):
    for name, place in places.items():
        choice = admin.ask("GET", place + "/Choice")[1]
        admin.ask("PUT", place + "/Choice", choice | {"Groups": {"1": []}, "Changes": {}, "CatchUp": True})
    update_guide(admin)
    update(admin, "RefreshInternetChannels", starts=True)

    def folder(person: Person):
        return next((view for view in person.items("/UserViews") if view["Name"] == "Catch-Up TV"), None)

    for name, person, owner in (("mia", mia, "A"), ("ben", ben, "B")):
        root = folder(person)
        check(f"catch-up is there for {name}", bool(root))
        if not root:
            continue
        channels = person.items(f"/Items?parentId={root['Id']}")
        check(f"only the channels of {name}", [item["Name"] for item in channels] == [f"{owner} News"], channels)
        programmes = [programme for channel in channels for day in person.items(f"/Items?parentId={channel['Id']}")
                      for programme in person.items(f"/Items?parentId={day['Id']}")]  # fmt: skip
        check(f"programmes for {name}", len(programmes) == 3 and all(item["Name"].endswith(f"{owner}show") for item in programmes), programmes)
        if name == "mia":
            hidden = [ben.ask("GET", f"/Items/{item['Id']}?userId={ben.id}")[0] for item in (*channels, *programmes)]
            check("hidden from others", set(hidden) <= {403, 404}, hidden)
            check("also in the search", ben.owners("/Items?recursive=true&searchTerm=Ashow") == "")
            source = person.play(programmes[0]["Id"])
            check("a programme plays", bool(source and source["SupportsDirectPlay"]) and "seal" not in json.dumps(source), source)
            with person.open("GET", f"/Videos/{programmes[0]['Id']}/stream?static=true&mediaSourceId={source['Id']}") as video:
                check("the video of it arrives", len(video.read(200_000)) == 200_000)
    check("nothing for an administrator who does not watch", folder(admin) is None)


def check_watching(house: House, mia: Person, ben: Person):
    mine, theirs = mia.channels()["A News"]["Id"], ben.channels()["B News"]["Id"]
    check("the page of a hidden channel", mia.ask("GET", f"/Items/{theirs}?userId={mia.id}")[0] in (403, 404))
    check("a hidden channel does not play", mia.play(theirs) is None)

    source = mia.play(mine)
    check("a channel plays as it is", bool(source and source["SupportsDirectPlay"]), source)
    check("a channel says at once what is in it", source["MediaStreams"][0].get("Codec") == "h264" and source["Bitrate"] > 1_000_000, source)
    check("the player learns nothing about the provider", not any(
        secret in json.dumps(source) for secret in ("secretA", "userA", f":{PORTS['A']}")))  # fmt: skip
    way = f"/Videos/{mine}/stream.ts?static=true&mediaSourceId={source['Id']}&liveStreamId={source['LiveStreamId']}"
    with mia.open("GET", way) as video:
        packets = video.read(188 * 500)
        check("the video arrives", all(packets[at] == 0x47 for at in range(0, len(packets), 188)))
        check("a second channel is one too many", mia.play(mia.channels()["A Kids"]["Id"]) is None)
        again, other = mia.play(mine), ben.play(theirs)
        check("the same channel twice is one connection", bool(again) and house.watching("A") == 1, house.watching("A"))
        check("two people watch at the same time", bool(other) and house.watching("B") == 1)
    # Nobody told the server that the first channel is over.
    kids = mia.play(mia.channels()["A Kids"]["Id"])
    check("a channel without a viewer makes room", bool(kids) and wait(lambda: house.watching("A") == 1, 3), house.watching("A"))
    for person, opened in ((mia, source), (mia, again), (mia, kids), (ben, other)):
        person.stop(opened)
    check("the connections are given back", wait(lambda: house.watching("A") + house.watching("B") == 0, 10))


def check_changes(house: House, admin: Person, mia: Person, ben: Person, places: dict[str, str]):
    admin.ask("PUT", places["B"], {"Viewers": [mia.id, ben.id]})
    check_lists("shared", mia=(mia, "AB"), ben=(ben, "B"))
    admin.ask("PUT", places["B"], {"Viewers": [ben.id]})
    admin.ask("POST", "/Users/New", {"Name": "Guest", "Password": "pw"})
    check_lists("not shared any more", mia=(mia, "A"), guest=(Person("Guest"), ""))

    policy = admin.ask("GET", f"/Users/{mia.id}")[1]["Policy"] | {"BlockedTags": ["horror"]}
    admin.ask("POST", f"/Users/{mia.id}/Policy", policy)
    time.sleep(1)
    check_lists("after an old page wrote the account back", mia=(mia, "A"))
    check("other hidden tags stay", "horror" in admin.ask("GET", f"/Users/{mia.id}")[1]["Policy"]["BlockedTags"])

    favourite = mia.channels()["A News"]["Id"]
    mia.ask("POST", f"/UserFavoriteItems/{favourite}?userId={mia.id}")
    house.stop("A")
    update_guide(admin, starts=True)
    check("channels stay when the provider is down", len(mia.channels()) == 3, list(mia.channels()))
    check_lists("while it is down", mia=(mia, "A"), ben=(ben, "B"))
    house.start_provider("A")

    choice = {"Groups": {"1": [1]}, "Changes": {"1": {"Name": "A Renamed", "Number": 5}}}
    admin.ask("PUT", places["A"] + "/Choice", choice)
    update_guide(admin)
    channels = mia.channels()
    check("only the chosen channel is left", list(channels) == ["A Renamed"], list(channels))
    check("a renamed channel stays a favourite", channels.get("A Renamed", {}).get("UserData", {}).get("IsFavorite") is True)


def check_recording(house: House, admin: Person, ben: Person):
    policy = admin.ask("GET", f"/Users/{ben.id}")[1]["Policy"] | {"EnableLiveTvManagement": True}
    admin.ask("POST", f"/Users/{ben.id}/Policy", policy)
    news = ben.channels()["B News"]["Id"]
    programme = next(item["Id"] for item in ben.items("/LiveTv/Programs?isAiring=true") if item["ChannelId"] == news)
    ben.ask("POST", "/LiveTv/Timers", ben.ask("GET", f"/LiveTv/Timers/Defaults?programId={programme}")[1])
    check("a recording starts", wait(lambda: house.watching("B") == 1, 20))
    time.sleep(8)
    for timer in ben.ask("GET", "/LiveTv/Timers")[1]["Items"]:
        ben.ask("DELETE", f"/LiveTv/Timers/{timer['Id']}")
    check("and lets go again", wait(lambda: house.watching("B") == 0, 20))
    files = [file for file in (house.folder / "data").rglob("*show*.*") if file.suffix in (".ts", ".mkv", ".mp4")]
    check("something was recorded", any(file.stat().st_size > 100_000 for file in files), files)
    # Recordings belong to everyone. Without them, everybody has only their own again.
    for file in files:
        file.unlink()
    admin.ask("POST", "/Library/Refresh")
    wait(lambda: not ben.items(TITLES["films and shows"]), 30)


if __name__ == "__main__":
    if len(sys.argv) != 3:
        sys.exit(__doc__)
    main(Path(sys.argv[1]).resolve(), Path(sys.argv[2]).resolve())
