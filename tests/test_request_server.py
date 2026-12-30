import importlib.util
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch


spec = importlib.util.spec_from_file_location(
    "request_server", Path(__file__).resolve().parents[1] / "updater" / "request_server.py"
)
server = importlib.util.module_from_spec(spec)
spec.loader.exec_module(server)


class UpdaterPasswordTests(unittest.TestCase):
    def setUp(self):
        queue = Path(self.enterContext(tempfile.TemporaryDirectory()))
        self.password_file = queue / "updater-password"
        self.enterContext(patch.object(server, "QUEUE", queue))
        self.enterContext(patch.object(server, "PASSWORD_FILE", self.password_file))
        self.enterContext(patch.dict(os.environ, {"UPDATER_PASSWORD": ""}))

    def test_existing_env_password_takes_precedence(self):
        self.password_file.write_bytes(b"previous")
        with patch.dict(os.environ, {"UPDATER_PASSWORD": "owner-password"}):
            self.assertEqual(server.load_password(), b"owner-password")
        self.assertEqual(self.password_file.read_bytes(), b"previous")

    def test_fresh_install_generates_private_password_and_reuses_it(self):
        password = server.load_password()
        self.assertGreaterEqual(len(password), 32)
        self.assertEqual(server.load_password(), password)
        self.assertEqual(self.password_file.read_bytes().strip(), password)
        if os.name == "posix":
            self.assertEqual(self.password_file.stat().st_mode & 0o777, 0o600)
        self.assertFalse((server.QUEUE / ".env").exists())
