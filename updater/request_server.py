"""Accept one update or Jellyfin export request for the Windows worker."""

import hmac
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import time

QUEUE = Path("/queue")
REQUEST = QUEUE / "request"
STATE = QUEUE / "status.json"
PASSWORD = os.environ.get("UPDATER_PASSWORD", "").encode()


def update_status():
    if not PASSWORD:
        return {"state": "offline", "message": "Обновление выключено."}
    try:
        status = json.loads(STATE.read_text(encoding="utf-8-sig"))
    except (OSError, ValueError):
        return {"state": "offline", "message": "Скрипт обновления Windows ещё не запущен."}
    if REQUEST.exists():
        if status["state"] == "running":
            return status
        return {**status, "state": "queued", "url": None, "message": "Запрос передан скрипту Windows."}
    if time.time() - status["heartbeat"] > 25:
        return {"state": "offline", "message": "Скрипт обновления Windows недоступен. Запусти Start-MediaServer.cmd."}
    return status


class Handler(BaseHTTPRequestHandler):
    def reply(self, status, payload):
        body = json.dumps(payload).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Cache-Control", "no-store")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        if self.path != "/api/update":
            self.reply(404, {"message": "Страница не найдена."})
            return
        self.reply(200, update_status())

    def do_POST(self):
        if self.path != "/api/update":
            self.reply(404, {"message": "Страница не найдена."})
            return
        try:
            length = int(self.headers.get("Content-Length", "0"))
            if self.headers.get_content_type() != "application/json" or not 1 <= length <= 4096:
                raise ValueError
            body = json.loads(self.rfile.read(length))
            password = body["password"].encode()
            action = body.get("action", "update")
            if action not in ("update", "export"):
                raise ValueError
        except (ValueError, KeyError, TypeError, AttributeError):
            self.reply(400, {"message": "Не удалось прочитать запрос."})
            return
        if not PASSWORD or not hmac.compare_digest(PASSWORD, password):
            self.reply(403, {"message": "Неверный пароль обновления."})
            return

        status = update_status()
        if status["state"] == "offline":
            self.reply(503, status)
            return
        if action == "export" and "export" not in status.get("actions", []):
            self.reply(503, {"message": "Скрипт Windows ещё не поддерживает экспорт."})
            return
        try:
            with REQUEST.open("xb") as request:
                request.write(action.encode("ascii"))
        except FileExistsError:
            self.reply(409, {"state": "running", "message": "На сервере уже выполняется задача."})
            return
        self.reply(202, {"state": "queued", "message": "Запрос передан скрипту Windows."})


if __name__ == "__main__":
    ThreadingHTTPServer(("0.0.0.0", 8090), Handler).serve_forever()
