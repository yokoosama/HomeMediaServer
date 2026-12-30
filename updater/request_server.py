"""Accept one update or Jellyfin maintenance request for the host worker."""

import hmac
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import re
import secrets
import tempfile
import time

QUEUE = Path("/queue")
REQUEST = QUEUE / "request"
STATE = QUEUE / "status.json"
PASSWORD_FILE = QUEUE / "updater-password"
PASSWORD = b""


def load_password():
    configured = os.environ.get("UPDATER_PASSWORD")
    if configured:
        return configured.encode()

    try:
        existing = PASSWORD_FILE.read_bytes().strip()
        if existing:
            return existing
    except FileNotFoundError:
        pass

    password = secrets.token_urlsafe(24).encode("ascii")
    with tempfile.NamedTemporaryFile(dir=QUEUE, delete=False) as temporary:
        temporary.write(password + b"\n")
    try:
        os.replace(temporary.name, PASSWORD_FILE)
    finally:
        Path(temporary.name).unlink(missing_ok=True)
    return password



def update_status(*, include_backups=False):
    if not PASSWORD:
        return {"state": "offline", "message": "Обновление выключено."}
    try:
        status = json.loads(STATE.read_text(encoding="utf-8-sig"))
    except (OSError, ValueError):
        return {"state": "offline", "message": "Обновлятор сервера ещё не запущен."}
    if not include_backups:
        status.pop("backups", None)
    if REQUEST.exists():
        if status["state"] == "running":
            return status
        return {**status, "state": "queued", "message": "Запрос передан обновлятору."}
    if time.time() - status["heartbeat"] > 25:
        return {"state": "offline", "message": "Обновлятор недоступен. Проверь контейнер release-worker."}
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
            if action not in ("update", "export", "backup", "list-backups", "restore"):
                raise ValueError
        except (ValueError, KeyError, TypeError, AttributeError):
            self.reply(400, {"message": "Не удалось прочитать запрос."})
            return
        if not PASSWORD or not hmac.compare_digest(PASSWORD, password):
            self.reply(403, {"message": "Неверный пароль обновления."})
            return

        status = update_status(include_backups=True)
        backups = status.pop("backups", [])
        if status["state"] == "offline":
            self.reply(503, status)
            return
        capability = "restore" if action == "list-backups" else action
        if capability not in status.get("actions", ["update"]):
            self.reply(503, {"message": "Эта операция недоступна на сервере."})
            return
        if action == "list-backups":
            self.reply(200, {"backups": backups})
            return

        queued_request = action
        if action == "restore":
            archive = body.get("archive")
            if not isinstance(archive, str) or not re.fullmatch(r"jellyfin-backup-[0-9]{14}\.zip", archive):
                self.reply(400, {"message": "Выбери ZIP из списка резервных копий."})
                return
            if archive not in backups:
                self.reply(404, {"message": "Архив не найден. Обнови список резервных копий."})
                return
            queued_request = json.dumps({"action": action, "archive": archive}) + "\n"
        try:
            with REQUEST.open("xb") as request:
                request.write(queued_request.encode("ascii"))
        except FileExistsError:
            self.reply(409, {"state": "running", "message": "На сервере уже выполняется задача."})
            return
        self.reply(202, {"state": "queued", "message": "Запрос передан обновлятору."})


if __name__ == "__main__":
    PASSWORD = load_password()
    ThreadingHTTPServer(("0.0.0.0", 8090), Handler).serve_forever()
