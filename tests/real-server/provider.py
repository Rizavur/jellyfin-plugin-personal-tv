#!/usr/bin/env python3
"""A pretend Xtream provider with three channels, a guide and real video. For check.py."""

import json
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import parse_qs, unquote, urlparse

PACKETS = 188 * 200
SECONDS = 60  # How long the video is. It begins again after that.


class Provider(ThreadingHTTPServer):
    """Its name is one letter, which every channel and title begins with. So a test sees at once whose they are."""

    daemon_threads = True

    def __init__(self, port: int, name: str, video: bytes):
        super().__init__(("127.0.0.1", port), Answer)
        self.name, self.video = name, video
        self.watching = 0
        self.turn = threading.Lock()
        self.channels = [
            {"num": 1, "name": f"{name} News", "stream_id": 1, "epg_channel_id": f"{name}.1", "category_id": "1"},
            {"num": 2, "name": f"{name} Sport", "stream_id": 2, "epg_channel_id": f"{name}.2", "category_id": "1"},
            {"num": 3, "name": f"{name} Kids", "stream_id": 3, "epg_channel_id": f"{name}.3", "category_id": "2"},
        ]

    def knows(self, user: str | None, password: str | None) -> bool:
        return (user, password) == (f"user{self.name}", f"secret{self.name}")

    def guide(self) -> str:
        def moment(hour: int) -> str:
            return time.strftime("%Y%m%d%H%M%S +0000", time.gmtime((time.time() // 3600 + hour) * 3600))

        programmes = "".join(
            f'<programme start="{moment(hour)}" stop="{moment(hour + 1)}" channel="{channel["epg_channel_id"]}">'
            f'<title>{self.name}show {channel["stream_id"]} {hour}</title></programme>'
            for channel in self.channels
            for hour in range(-1, 30)
        )
        return f'<?xml version="1.0"?><tv>{programmes}</tv>'


class Answer(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    server: Provider

    def log_message(self, *_):
        pass

    def do_GET(self):
        url = urlparse(self.path)
        query = {name: values[0] for name, values in parse_qs(url.query).items()}
        match url.path.split("/"):
            case ["", "watching"]:
                self.send(json.dumps(self.server.watching))
            case ["", "player_api.php"]:
                self.send(json.dumps(self.about(query)))
            case ["", "xmltv.php"] if self.server.knows(query.get("username"), query.get("password")):
                self.send(self.server.guide())
            case ["", "live", user, password, _] if self.server.knows(unquote(user), unquote(password)):
                self.show()
            case _:
                self.send_error(404)

    def about(self, query: dict[str, str]):
        if not self.server.knows(query.get("username"), query.get("password")):
            return {"user_info": {"auth": 0}}
        match query.get("action"):
            case None:
                return {"user_info": {"auth": 1, "status": "Active", "max_connections": "1"}}
            case "get_live_categories":
                return [{"category_id": "1", "category_name": "Main"}, {"category_id": "2", "category_name": "Children"}]
            case "get_live_streams":
                return self.server.channels
            case _:
                return []

    def send(self, text: str):
        body = text.encode()
        self.send_response(200)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def show(self):
        """Sends the video as fast as it plays, with three seconds in advance."""
        self.send_response(200)
        self.send_header("Content-Type", "video/mp2t")
        self.send_header("Connection", "close")
        self.end_headers()
        self.close_connection = True
        self.count(1)
        try:
            video, start, sent = self.server.video, time.time(), 0
            while True:
                at = sent % len(video)
                sent += self.wfile.write(video[at : at + PACKETS])
                time.sleep(max(0, sent * SECONDS / len(video) - (time.time() - start) - 3))
        except OSError:
            pass  # Whoever watched is gone.
        finally:
            self.count(-1)

    def count(self, change: int):
        with self.server.turn:
            self.server.watching += change


if __name__ == "__main__":
    Provider(int(sys.argv[1]), sys.argv[2], Path(sys.argv[3]).read_bytes()).serve_forever()
