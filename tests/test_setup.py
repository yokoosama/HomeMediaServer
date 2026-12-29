"""Regression coverage for the optional Seerr setup in the launcher entry point."""
import contextlib
import importlib.util
import io
import json
import os
from pathlib import Path
import unittest
from unittest.mock import Mock, patch
from urllib.error import HTTPError

spec = importlib.util.spec_from_file_location(
    "media_setup", Path(__file__).resolve().parents[1] / "scripts" / "setup.py"
)
setup = importlib.util.module_from_spec(spec)
spec.loader.exec_module(setup)


class SetupTests(unittest.TestCase):
    def setUp(self):
        env = {
            "QBITTORRENT_PASSWORD": "",
            "JELLYFIN_ADMIN_PASSWORD": "test-password",
            "JELLYFIN_ADMIN_USER": "test-admin",
            "RUTRACKER_USERNAME": "",
            "RUTRACKER_PASSWORD": "",
            "SEERR_ADMIN_EMAIL": "",
            "PUBLIC_HOST": "localhost",
            "JELLYFIN_PORT": "8096",
        }
        self.enterContext(patch.dict(os.environ, env, clear=True))
        self.jellyfin = self.enterContext(patch.object(
            setup, "configure_jellyfin", return_value=("server", {"Movies"})
        ))
        self.arr_login = self.enterContext(patch.object(setup, "configure_arr_login"))
        self.enterContext(patch.object(
            setup, "wait_for", side_effect=lambda check, service: check() if service == "Seerr" else Mock()
        ))
        self.output = self.enterContext(contextlib.redirect_stdout(io.StringIO()))

    def test_seerr_login_failure_does_not_abort_setup(self):
        login_url = "http://jellyseerr:5055/api/v1/auth/jellyfin"

        def request(url, *args, **kwargs):
            if url.endswith("/settings/public"):
                return {"initialized": False}
            if url == login_url:
                raise HTTPError(url, 503, "Service Unavailable", {}, None)
            self.fail(f"Unexpected request: {url}")

        with patch.object(setup.Path, "read_text", return_value=json.dumps({"jellyfin": {"ip": ""}})), \
                patch.object(setup, "request_json", side_effect=request):
            setup.main()

        self.jellyfin.assert_called_once()
        self.assertIn("Seerr setup failed: HTTP 503", self.output.getvalue())
        self.assertEqual(self.arr_login.call_count, 3)

    def test_seerr_library_sync_failure_does_not_abort_setup(self):
        settings = {"jellyfin": {"ip": "jellyfin"}, "main": {"apiKey": "test-key"}}

        def request(url, *args, **kwargs):
            if url.endswith("/settings/public"):
                return {"initialized": True}
            if url.endswith("/settings/jellyfin"):
                return {"serverId": "server", "externalHostname": "http://localhost:8096"}
            if url.endswith("/settings/jellyfin/library"):
                return []
            if url.endswith("/settings/jellyfin/library/sync"):
                return []  # Seerr failed to find the required library even after syncing
            self.fail(f"Unexpected request: {url}")

        with patch.object(setup.Path, "read_text", return_value=json.dumps(settings)), \
                patch.object(setup, "request_json", side_effect=request):
            setup.main()

        self.assertIn("Seerr setup failed:", self.output.getvalue())
        self.assertEqual(self.arr_login.call_count, 3)

    def test_jellyfin_setup_failure_is_still_fatal(self):
        self.jellyfin.side_effect = RuntimeError("Jellyfin administrator setup failed")
        with patch.object(setup, "configure_seerr") as seerr:
            with self.assertRaisesRegex(RuntimeError, "Jellyfin administrator setup failed"):
                setup.main()
        seerr.assert_not_called()
        self.arr_login.assert_not_called()

    def test_successful_seerr_setup_still_runs(self):
        with patch.object(setup, "configure_seerr") as seerr:
            setup.main()
        seerr.assert_called_once()
        self.assertNotIn("Seerr setup failed:", self.output.getvalue())
        self.assertEqual(self.arr_login.call_count, 3)


    def test_enhanced_install_requests_restart_without_waiting_for_plugin_list(self):
        repository_url = "https://example.com/manifest.json"
        request = Mock(side_effect=lambda route, **kwargs: {
            "Plugins": [],
            "Repositories": [{"Url": repository_url, "Enabled": True}],
        }.get(route))
        with patch.object(setup.Path, "is_file", return_value=True), \
                patch.object(setup.Path, "read_text", side_effect=[
                    json.dumps({"repositoryUrl": repository_url}),
                    json.dumps({"main": {"apiKey": "test-key"}}),
                ]), \
                patch.object(setup, "request_json", return_value={"serverId": "server"}), \
                patch.object(setup, "jellyfin_session",
                             return_value=contextlib.nullcontext((request, "server"))):
            self.assertEqual(setup.configure_jellyfin_enhanced(), 10)

        self.assertEqual([call.args[0].split("?")[0] for call in request.call_args_list],
                         ["Plugins", "Repositories", "Packages/Installed/Jellyfin%20Enhanced"])
        self.assertEqual(request.call_args.kwargs["method"], "POST")


    def test_enhanced_configures_plugin_with_compact_jellyfin_id(self):
        plugin_id = "f69e946a-4b3c-4e9a-8f0a-8d7c1b2c4d9b"
        route = f"Plugins/{plugin_id}/Configuration"
        saved = {"JellyseerrEnabled": False}

        def handle_request(path, payload=None):
            if path == "Plugins":
                return [{"Id": plugin_id.replace("-", ""), "Status": "Active"}]
            if payload is not None:
                saved.update(payload)
                return None
            return dict(saved)

        request = Mock(side_effect=handle_request)
        with patch.object(setup.Path, "is_file", return_value=True), \
                patch.object(setup.Path, "read_text", side_effect=[
                    json.dumps({"repositoryUrl": "https://example.com/manifest.json",
                                "settings": {"JellyseerrEnabled": True}}),
                    json.dumps({"main": {"apiKey": "test-key"}}),
                ]), \
                patch.object(setup, "request_json", return_value={"serverId": "server"}), \
                patch.object(setup, "jellyfin_session",
                             return_value=contextlib.nullcontext((request, "server"))):
            self.assertEqual(setup.configure_jellyfin_enhanced(install=False), 0)

        request.assert_any_call(route, {"JellyseerrEnabled": True, "JellyseerrApiKey": "test-key"})
        request.assert_called_with(route)


if __name__ == "__main__":
    unittest.main()
