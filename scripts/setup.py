"""Configure the media services through the services' HTTP APIs."""

from contextlib import contextmanager
from http.cookiejar import CookieJar
import json
import os
import re
from pathlib import Path
import sys
import time
from urllib.error import HTTPError, URLError
from urllib.parse import urlencode
from urllib.request import HTTPCookieProcessor, Request, build_opener, urlopen
from xml.etree import ElementTree


def wait_for(check, service):
    deadline = time.monotonic() + 120
    last_error = None
    while time.monotonic() < deadline:
        try:
            return check()
        except (OSError, ElementTree.ParseError) as error:
            last_error = error
            time.sleep(2)
    raise RuntimeError(f"{service} did not become ready within 120 seconds. Last error: {last_error}")


class Arr:
    def __init__(self, service, port, api_version):
        self.service = service
        config = ElementTree.parse(Path("/configs") / service / "config.xml")
        self.key = config.findtext("ApiKey")
        self.base_path = (config.findtext("UrlBase") or "").rstrip("/")
        self.url = f"http://{service}:{port}{self.base_path}"
        self.api = f"{self.url}/api/{api_version}"
        self.request("system/status")

    def request(self, route, payload=None, *, method=None, timeout=30):
        return request_json(
            f"{self.api}/{route}", payload, method=method, timeout=timeout,
            headers={"X-Api-Key": self.key}
        )

    def add_root(self, path):
        if not any(root["path"].rstrip("/") == path for root in self.request("rootfolder")):
            self.request("rootfolder", {"path": path})

    def add_integration(self, route, contract, name, fields, **options):
        for existing in self.request(route):
            if existing["implementation"].lower() == contract.lower():
                print(f"{route}: keeping existing {existing['name']}")
                return

        schemas = self.request(f"{route}/schema")
        schema = next(item for item in schemas if item["implementation"].lower() == contract.lower())
        payload = schema
        payload.update(name=name, **options)
        set_provider_fields(payload, fields)
        print(f"{self.service}: saving {name} ({route})")
        self.request(route, payload, timeout=90)


def enable_completed_torrent_cleanup(arr):
    clients = arr.request("downloadclient")
    local_clients = [
        client for client in clients
        if client["implementation"].lower() == "qbittorrent"
        and client.get("enable")
        and any(field["name"].lower() == "host"
                and str(field.get("value")).lower() == "qbittorrent"
                for field in client["fields"])
    ]
    for client in local_clients:
        if not client.get("removeCompletedDownloads"):
            client["removeCompletedDownloads"] = True
            arr.request(f"downloadclient/{client['id']}", client, method="PUT", timeout=90)
            print(f"{arr.service}: enabled Remove Completed for {client['name']}")

    if local_clients:
        config = arr.request("config/downloadclient")
        if config.get("enableCompletedDownloadHandling") is False:
            print(f"{arr.service}: Completed Download Handling is disabled. Enable it for cleanup to run.")


def configure_arr_login(arr, username, password):
    config = arr.request("config/host")
    if config.get("username") or config.get("authenticationMethod") not in {"none", "forms"}:
        return

    started_at = arr.request("system/status")["startTime"]
    config.update(
        authenticationMethod="forms",
        authenticationRequired="enabled",
        username=username,
        password=password,
        passwordConfirmation=password,
    )
    arr.request(f"config/host/{config['id']}", config, method="PUT")
    arr.request("system/restart", method="POST")

    def check_restarted():
        status = arr.request("system/status")
        if status["startTime"] == started_at or status["authentication"] != "forms":
            raise OSError("the service has not restarted with forms authentication yet")

    wait_for(check_restarted, arr.service)
    print(f"{arr.service}: web login configured")


def set_provider_fields(provider, values):
    fields = {field["name"].lower(): field for field in provider["fields"]}
    if missing := values.keys() - fields.keys():
        raise RuntimeError(f"{provider['implementation']} schema is missing fields: {', '.join(sorted(missing))}")
    changed = False
    for name, value in values.items():
        field = fields[name]
        if field.get("value") != value:
            field["value"] = value
            changed = True
    return changed


def configure_rutracker(prowlarr, username, password):
    indexers = prowlarr.request("indexer")
    matches = [item for item in indexers if item["implementation"].lower() == "rutracker"]
    if len(matches) > 1:
        raise RuntimeError("Multiple RuTracker indexers exist; select the Byparr tag in Prowlarr.")
    existing = matches[0] if matches else None

    proxies = prowlarr.request("indexerProxy")
    proxy_name = "Byparr (RuTracker)"
    proxy = next((item for item in proxies if item["name"].casefold() == proxy_name.casefold()), None)
    if proxy and proxy["implementation"].lower() != "flaresolverr":
        raise RuntimeError("The name Byparr (RuTracker) is already used by another proxy type.")
    indexer_tags = set(existing.get("tags") or []) if existing else set()
    if any(item is not proxy and indexer_tags.intersection(item.get("tags") or []) for item in proxies):
        raise RuntimeError("RuTracker already has another proxy tag. Remove that tag in Prowlarr and rerun setup.")

    label = "rutracker-byparr"
    tags = prowlarr.request("tag")
    tag = next((item for item in tags if item["label"] == label), None)
    if tag is None:
        tag = prowlarr.request("tag", {"label": label})
    tag_id = tag["id"]
    if any(item is not proxy and tag_id in (item.get("tags") or []) for item in proxies):
        raise RuntimeError("The rutracker-byparr tag is already assigned to another proxy.")

    if proxy is None:
        options = prowlarr.request("indexerProxy/schema")
        proxy = next(item for item in options if item["implementation"].lower() == "flaresolverr")
        proxy.update(name=proxy_name, tags=[tag_id])
        set_provider_fields(proxy, {"host": "http://byparr:8191"})
        prowlarr.request("indexerProxy", proxy, timeout=90)
    else:
        proxy_tags = set(proxy.get("tags") or [])
        changed = set_provider_fields(proxy, {"host": "http://byparr:8191"})
        if changed or tag_id not in proxy_tags:
            proxy["tags"] = sorted(proxy_tags | {tag_id})
            prowlarr.request(f"indexerProxy/{proxy['id']}", proxy, method="PUT", timeout=90)

    if existing is None:
        options = prowlarr.request("indexer/schema")
        indexer = next(item for item in options if item["implementation"].lower() == "rutracker")
        profiles = prowlarr.request("appProfile")
        if not profiles:
            raise RuntimeError("Create an application sync profile in Prowlarr.")
        indexer.update(name="RuTracker.org", enable=True, tags=[tag_id], priority=25,
                       appProfileId=min(profile["id"] for profile in profiles))
        set_provider_fields(indexer, {"username": username, "password": password})
        prowlarr.request("indexer", indexer, timeout=120)
    else:
        changed = set_provider_fields(existing, {"username": username, "password": password})
        if changed or tag_id not in indexer_tags or not existing["enable"]:
            existing.update(enable=True, tags=sorted(indexer_tags | {tag_id}))
            prowlarr.request(f"indexer/{existing['id']}", existing, method="PUT", timeout=120)
    print("RuTracker: configured in Prowlarr with Byparr.")


def configure_qbittorrent(user, password, initial_password):
    base = "http://qbittorrent:5080"
    cookies = CookieJar()
    opener = build_opener(HTTPCookieProcessor(cookies))

    def open_request(route, form=None):
        data = urlencode(form).encode() if form is not None else None
        req = Request(f"{base}/api/v2/{route}", data, {"Referer": base + "/"})
        try:
            return opener.open(req, timeout=15)
        except (TimeoutError, URLError) as error:
            if isinstance(error, TimeoutError) or isinstance(getattr(error, "reason", None), TimeoutError):
                raise TimeoutError(f"{req.get_method()} qBittorrent /api/v2/{route} timed out") from None
            raise

    def request(route, form=None):
        with open_request(route, form) as response:
            return response.read()

    def login(value):
        # qBittorrent accepts a valid session without checking the submitted password.
        cookies.clear()
        try:
            with open_request("auth/login", {"username": user, "password": value}) as response:
                return response.status == 204 or response.read().strip() == b"Ok."
        except HTTPError as error:
            if error.code == 401:
                return False
            if error.code == 403:
                raise RuntimeError(
                    "qBittorrent blocked the login request (HTTP 403). Check its logs for an IP ban or WebUI host restriction."
                ) from None
            raise

    authorized = wait_for(lambda: login(password), "qBittorrent")
    if not authorized:
        if not initial_password or initial_password == password:
            raise RuntimeError(
                "qBittorrent rejected QBITTORRENT_PASSWORD. For a fresh install, leave "
                "QBITTORRENT_INITIAL_PASSWORD empty for auto-detection or use the temporary password from "
                "'docker compose logs qbittorrent'. For an existing install, use its current password."
            )
        if not login(initial_password):
            raise RuntimeError("qBittorrent rejected both passwords. Check the latest container logs for a new temporary password.")

    preferences = json.loads(request("app/preferences"))
    if preferences["save_path"].rstrip("/") != "/data/torrents":
        if preferences.get("save_path_changed_tmm_enabled") and json.loads(request("torrents/info")):
            raise RuntimeError("Changing the qBittorrent save path would relocate existing jobs. Migrate them first.")
        changes = {"save_path": "/data/torrents"}
    else:
        changes = {}

    if preferences.get("temp_path_enabled") and preferences["temp_path"].rstrip("/") != "/data/torrents":
        changes["temp_path"] = "/data/torrents"
    if not authorized:
        changes["web_ui_password"] = password
    if changes:
        request("app/setPreferences", {"json": json.dumps(changes)})
        if not login(password):
            raise RuntimeError("qBittorrent did not accept the permanent password")
    print("qBittorrent: configured")


def request_json(url, payload=None, *, method=None, headers=None, timeout=30):
    headers = dict(headers or {})
    data = None
    if payload is not None:
        data = json.dumps(payload).encode()
        headers["Content-Type"] = "application/json"
    request = Request(url, data, headers, method=method)
    try:
        with urlopen(request, timeout=timeout) as response:
            body = response.read()
    except (TimeoutError, URLError) as error:
        if isinstance(error, TimeoutError) or isinstance(getattr(error, "reason", None), TimeoutError):
            endpoint = url.partition("?")[0]
            raise TimeoutError(f"{request.get_method()} {endpoint} timed out after {timeout} seconds") from None
        raise
    return json.loads(body) if body else None


JELLYFIN_CONFIG_DIR = Path("/desired/jellyfin")
JELLYFIN_BRANDING_ROUTE = "Branding/Configuration"
JELLYFIN_DISPLAY_ROUTE = "DisplayPreferences/usersettings?client=emby"
JELLYFIN_USER_FIELDS = {
    "AudioLanguagePreference", "PlayDefaultAudioTrack", "SubtitleLanguagePreference",
    "SubtitleMode", "DisplayCollectionsView", "DisplayMissingEpisodes", "HidePlayedInLatest",
    "RememberAudioSelections", "RememberSubtitleSelections", "EnableNextEpisodeAutoPlay",
    "CastReceiverId",
}
JELLYFIN_DISPLAY_FIELDS = {
    "ShowBackdrop", "ShowSidebar", "ScrollDirection", "ViewType", "SortBy", "IndexBy",
    "RememberIndexing", "RememberSorting", "SortOrder", "PrimaryImageHeight", "PrimaryImageWidth",
}
JELLYFIN_WEB_FIELDS = {
    "tvhome", "dashboardTheme", "skipBackLength", "skipForwardLength",
    "enableNextVideoInfoOverlay", "enableVideoRemainingTime", "useEpisodeImagesInNextUpAndResume",
}


JELLYFIN_SERVER_FIELDS = {
    "general": {
        "ServerName", "UICulture", "PreferredMetadataLanguage", "MetadataCountryCode",
        "QuickConnectAvailable", "EnableMetrics", "SortReplaceCharacters",
        "SortRemoveCharacters", "SortRemoveWords", "MinResumePct", "MaxResumePct",
        "MinResumeDurationSeconds", "MinAudiobookResume", "MaxAudiobookResume",
        "InactiveSessionThreshold", "LibraryMonitorDelay", "LibraryUpdateDuration",
        "CacheSize", "ImageSavingConvention", "MetadataOptions", "SaveMetadataHidden",
        "RemoteClientBitrateLimit", "EnableFolderView", "EnableGroupingMoviesIntoCollections",
        "EnableGroupingShowsIntoCollections", "DisplaySpecialsWithinSeasons",
        "EnableExternalContentInSuggestions", "ImageExtractionTimeoutMs",
        "EnableSlowResponseWarning", "SlowResponseThresholdMs", "ActivityLogRetentionDays",
        "LibraryScanFanoutConcurrency", "LibraryMetadataRefreshConcurrency",
        "AllowClientLogUpload", "DummyChapterDuration", "ChapterImageResolution",
        "ParallelImageEncodingLimit", "TrickplayOptions",
    },
    "encoding": {
        "EncodingThreadCount", "EnableFallbackFont", "EnableAudioVbr", "DownMixAudioBoost",
        "DownMixStereoAlgorithm", "MaxMuxingQueueSize", "EnableThrottling", "ThrottleDelaySeconds",
        "EnableSegmentDeletion", "SegmentKeepSeconds", "HardwareAccelerationType",
        "VaapiDevice", "QsvDevice", "EnableTonemapping", "EnableVppTonemapping",
        "EnableVideoToolboxTonemapping", "TonemappingAlgorithm", "TonemappingMode",
        "TonemappingRange", "TonemappingDesat", "TonemappingPeak", "TonemappingParam",
        "VppTonemappingBrightness", "VppTonemappingContrast", "H264Crf", "H265Crf",
        "EncoderPreset", "DeinterlaceDoubleRate", "DeinterlaceMethod",
        "EnableDecodingColorDepth10Hevc", "EnableDecodingColorDepth10Vp9",
        "EnableDecodingColorDepth10HevcRext", "EnableDecodingColorDepth12HevcRext",
        "EnableEnhancedNvdecDecoder", "PreferSystemNativeHwDecoder",
        "EnableIntelLowPowerH264HwEncoder", "EnableIntelLowPowerHevcHwEncoder",
        "EnableHardwareEncoding", "AllowHevcEncoding", "AllowAv1Encoding",
        "EnableSubtitleExtraction", "SubtitleExtractionTimeoutMinutes", "HardwareDecodingCodecs",
        "AllowOnDemandMetadataBasedKeyframeExtractionForExtensions", "HlsAudioSeekStrategy",
    },
    "network": {"AutoDiscovery"},
}
JELLYFIN_TASK_TRIGGER_FIELDS = {
    "Type", "TimeOfDayTicks", "IntervalTicks", "DayOfWeek", "MaxRuntimeTicks",
}


def jellyfin_server_route(section):
    return "System/Configuration" if section == "general" else f"System/Configuration/{section}"


def export_jellyfin_server_settings(request):
    settings = {
        section: {name: value for name, value in request(jellyfin_server_route(section)).items()
                  if name in fields}
        for section, fields in JELLYFIN_SERVER_FIELDS.items()
    }
    settings["tasks"] = {
        task["Key"]: [{name: value for name, value in trigger.items()
                       if name in JELLYFIN_TASK_TRIGGER_FIELDS} for trigger in task["Triggers"]]
        for task in request("ScheduledTasks?isHidden=false")
        if task.get("Key")
    }
    return settings


def apply_jellyfin_server_settings(request):
    path = JELLYFIN_CONFIG_DIR / "server.json"
    if not path.is_file():
        return
    desired = json.loads(path.read_text(encoding="utf-8-sig"))
    if not isinstance(desired, dict) or desired.keys() - (JELLYFIN_SERVER_FIELDS.keys() | {"tasks"}):
        raise RuntimeError("config/jellyfin/server.json contains unsupported sections")

    for section, fields in JELLYFIN_SERVER_FIELDS.items():
        settings = desired.get(section, {})
        if not isinstance(settings, dict) or settings.keys() - fields:
            raise RuntimeError(f"config/jellyfin/server.json contains unsupported {section} settings")

    schedules = desired.get("tasks", {})
    if not isinstance(schedules, dict) or any(
        not isinstance(triggers, list) or any(
            not isinstance(trigger, dict) or "Type" not in trigger
            or trigger.keys() - JELLYFIN_TASK_TRIGGER_FIELDS for trigger in triggers
        ) for triggers in schedules.values()
    ):
        raise RuntimeError("config/jellyfin/server.json contains unsupported scheduled task triggers")

    for section in JELLYFIN_SERVER_FIELDS:
        settings = desired.get(section)
        if settings:
            route = jellyfin_server_route(section)
            current = request(route)
            updated = {**current, **settings}
            if updated != current:
                request(route, updated)

    if schedules:
        for task in request("ScheduledTasks?isHidden=false"):
            triggers = schedules.get(task.get("Key"))
            if triggers is not None and task["Triggers"] != triggers:
                request(f"ScheduledTasks/{task['Id']}/Triggers", triggers)


def portable_web_preferences(values):
    return {
        name: value for name, value in values.items()
        if name in JELLYFIN_WEB_FIELDS
        or (name.startswith("homesection") and name.removeprefix("homesection").isdigit())
    }


def apply_jellyfin_user_preferences(request):
    path = JELLYFIN_CONFIG_DIR / "user.json"
    if not path.is_file():
        return
    desired = json.loads(path.read_text(encoding="utf-8-sig"))
    user = desired.get("configuration", {})
    display = desired.get("display", {})
    web = desired.get("web", {})
    if user.keys() - JELLYFIN_USER_FIELDS or display.keys() - JELLYFIN_DISPLAY_FIELDS or web != portable_web_preferences(web):
        raise RuntimeError("config/jellyfin/user.json includes unsupported preferences; export a new copy")

    if user:
        current = request("Users/Me")["Configuration"]
        if any(current.get(name) != value for name, value in user.items()):
            request("Users/Configuration", {**current, **user})
    if display or web:
        current = request(JELLYFIN_DISPLAY_ROUTE)
        current_web = current.get("CustomPrefs") or {}
        updated = {**current, **display, "CustomPrefs": {**current_web, **web}}
        if updated != current:
            request(JELLYFIN_DISPLAY_ROUTE, updated)
    print("Jellyfin: user and web display preferences checked")


def apply_jellyfin_branding(request):
    branding_file = JELLYFIN_CONFIG_DIR / "branding.json"
    css_file = JELLYFIN_CONFIG_DIR / "custom.css"
    desired = json.loads(branding_file.read_text(encoding="utf-8-sig")) if branding_file.is_file() else {}
    field_types = {"LoginDisclaimer": str, "SplashscreenEnabled": bool}
    if not isinstance(desired, dict) or any(
        name not in field_types or not isinstance(value, field_types[name])
        for name, value in desired.items()
    ):
        raise RuntimeError("config/jellyfin/branding.json accepts LoginDisclaimer (string) and SplashscreenEnabled (boolean)")
    if css_file.is_file():
        desired["CustomCss"] = css_file.read_text(encoding="utf-8-sig")
    if not desired:
        return

    current = request(JELLYFIN_BRANDING_ROUTE)
    if any(current.get(name) != value for name, value in desired.items()):
        updated = {
            "LoginDisclaimer": current.get("LoginDisclaimer"),
            "CustomCss": current.get("CustomCss"),
            "SplashscreenEnabled": current["SplashscreenEnabled"],
        }
        updated.update(desired)
        request("System/Configuration/Branding", updated)
        print("Jellyfin: branding applied")


@contextmanager
def jellyfin_session(username, password, *, initialize=False):
    base = "http://jellyfin:8096"
    headers = {
        "Authorization": 'MediaBrowser Client="Media Setup", Device="Docker", '
                         'DeviceId="media-stack-setup", Version="1.0"'
    }

    def request(route, payload=None, *, method=None, timeout=30):
        return request_json(f"{base}/{route}", payload, method=method, headers=headers, timeout=timeout)

    def read_startup_status():
        status = request("System/Info/Public")
        if not isinstance(status, dict) or not status.get("Id") or not isinstance(
            status.get("StartupWizardCompleted"), bool
        ):
            raise OSError("Jellyfin has not published its startup status yet")
        return status

    status = wait_for(read_startup_status, "Jellyfin")
    fresh = status["StartupWizardCompleted"] is False
    if fresh and not initialize:
        raise RuntimeError("Complete Jellyfin setup before exporting preferences")
    if fresh:
        # Jellyfin 12.4 creates the first user when this endpoint is read.
        request("Startup/User")
        try:
            request("Startup/User", {"Name": username, "Password": password})
        except HTTPError as error:
            if error.code != 403:
                raise
            # A previous invocation may have set the password before completing setup.

    login = request("Users/AuthenticateByName", {"Username": username, "Pw": password})
    if not login["User"]["Policy"]["IsAdministrator"]:
        raise RuntimeError("JELLYFIN_ADMIN_USER must be a Jellyfin administrator")
    headers["Authorization"] += f', Token="{login["AccessToken"]}"'

    try:
        if fresh:
            request("Startup/RemoteAccess", {"EnableRemoteAccess": True, "EnableAutomaticPortMapping": False})
            request("Startup/Complete", method="POST")
        yield request, status["Id"]
    finally:
        try:
            request("Sessions/Logout", method="POST")
        except OSError:
            print("Jellyfin: could not close the setup session", file=sys.stderr)


def configure_jellyfin(username, password):
    print("Jellyfin: checking API and libraries")
    with jellyfin_session(username, password, initialize=True) as (request, server_id):
        apply_jellyfin_server_settings(request)
        names = configure_jellyfin_libraries(request)
        apply_jellyfin_branding(request)
        apply_jellyfin_user_preferences(request)
    print("Jellyfin: libraries configured")
    return server_id, names


def jellyfin_libraries():
    return (
        (os.environ["JELLYFIN_MOVIES_NAME"], "movies", "/library/movies"),
        (os.environ["JELLYFIN_TVSHOWS_NAME"], "tvshows", "/library/tvshows"),
        (os.environ["JELLYFIN_ANIME_NAME"], "tvshows", "/library/anime"),
    )


def jellyfin_library_matches(folders, path):
    return [folder for folder in folders
            if any(location.rstrip("/") == path for location in folder.get("Locations", []))]


def portable_library_options(options):
    return {key: value for key, value in options.items() if key != "PathInfos"}


def configure_jellyfin_libraries(request):
    libraries = jellyfin_libraries()
    settings_path = JELLYFIN_CONFIG_DIR / "libraries.json"
    desired = json.loads(settings_path.read_text(encoding="utf-8-sig")) if settings_path.is_file() else {}
    if not isinstance(desired, dict) or set(desired) - {path for _, _, path in libraries} or any(
        not isinstance(options, dict) or "PathInfos" in options for options in desired.values()
    ):
        raise RuntimeError("config/jellyfin/libraries.json must contain library options keyed by Compose media path")
    names = [name.casefold() for name, _, _ in libraries]
    if len(set(names)) != len(names):
        raise RuntimeError("Jellyfin library names in .env must be distinct")
    existing = request("Library/VirtualFolders")
    selected_names = set()
    for name, kind, path in libraries:
        options = desired.get(path, {})
        matches = jellyfin_library_matches(existing, path)
        if matches:
            if options:
                if len(matches) != 1:
                    raise RuntimeError(f"Multiple Jellyfin libraries use {path}; cannot apply library options")
                folder = matches[0]
                current = folder["LibraryOptions"]
                updated = {**current, **options}
                if updated != current:
                    request("Library/VirtualFolders/LibraryOptions", {
                        "Id": folder["ItemId"], "LibraryOptions": updated,
                    }, method="POST")
            selected_names.update(folder["Name"] for folder in matches)
            continue
        if any(folder["Name"].casefold() == name.casefold() for folder in existing):
            raise RuntimeError(f"Jellyfin library {name!r} already exists with another path")
        query = urlencode({"name": name, "collectionType": kind, "paths": path, "refreshLibrary": "true"})
        payload = {"LibraryOptions": options} if options else {}
        request(f"Library/VirtualFolders?{query}", payload, method="POST")
        selected_names.add(name)

    return selected_names


def export_jellyfin():
    password = os.environ["JELLYFIN_ADMIN_PASSWORD"]
    if not password:
        raise RuntimeError("Set JELLYFIN_ADMIN_PASSWORD to the current Jellyfin password before exporting")

    with jellyfin_session(os.environ["JELLYFIN_ADMIN_USER"], password) as (request, _):
        branding = request(JELLYFIN_BRANDING_ROUTE)
        user = request("Users/Me")["Configuration"]
        display = request(JELLYFIN_DISPLAY_ROUTE)
        folders = request("Library/VirtualFolders")
        libraries = {}
        for _, _, path in jellyfin_libraries():
            matches = jellyfin_library_matches(folders, path)
            if len(matches) != 1:
                raise RuntimeError(f"Expected exactly one Jellyfin library using {path}; found {len(matches)}")
            libraries[path] = portable_library_options(matches[0]["LibraryOptions"])

        snapshot = {
            "libraries": libraries,
            "server": export_jellyfin_server_settings(request),
            "branding": {
                "LoginDisclaimer": branding.get("LoginDisclaimer") or "",
                "SplashscreenEnabled": branding["SplashscreenEnabled"],
            },
            "css": branding.get("CustomCss") or "",
            "user": {
                "configuration": {name: value for name, value in user.items() if name in JELLYFIN_USER_FIELDS},
                "display": {name: value for name, value in display.items() if name in JELLYFIN_DISPLAY_FIELDS},
                "web": portable_web_preferences(display.get("CustomPrefs") or {}),
            },
        }
    print(json.dumps(snapshot, sort_keys=True))


def restore_jellyfin(archive):
    if not re.fullmatch(r"jellyfin-backup-[0-9]{14}\.zip", archive):
        raise RuntimeError("Invalid Jellyfin backup archive name")

    password = os.environ["JELLYFIN_ADMIN_PASSWORD"]
    if not password:
        raise RuntimeError("Set JELLYFIN_ADMIN_PASSWORD to the current Jellyfin password before restoring")

    with jellyfin_session(os.environ["JELLYFIN_ADMIN_USER"], password) as (request, _):
        query = urlencode({"path": archive})
        if not request(f"Backup/Manifest?{query}"):
            raise RuntimeError("Jellyfin could not read the backup manifest")
        request("Backup/Restore", {"ArchiveFileName": archive})


def backup_jellyfin():
    password = os.environ["JELLYFIN_ADMIN_PASSWORD"]
    if not password:
        raise RuntimeError("Set JELLYFIN_ADMIN_PASSWORD to the current Jellyfin password before creating a backup")

    with jellyfin_session(os.environ["JELLYFIN_ADMIN_USER"], password) as (request, _):
        manifest = request("Backup/Create", {
            "Database": True, "Metadata": False, "Subtitles": False, "Trickplay": False,
        }, timeout=1800)
        path = manifest.get("Path", "") if isinstance(manifest, dict) else ""
        if not isinstance(path, str) or not re.fullmatch(r"/config/data/(?:data/)?backups/jellyfin-backup-[0-9]{14}\.zip", path):
            raise RuntimeError("Jellyfin returned an unexpected backup archive path")
        print(path)


def quality_profile(arr, variable):
    profiles = arr.request("qualityprofile")
    name = os.environ[variable]
    available = [profile for profile in profiles if not name or profile["name"] == name]
    if not available:
        raise RuntimeError(f"No quality profile matches {variable}={name!r}; available: "
                           + ", ".join(profile["name"] for profile in profiles))
    return min(available, key=lambda profile: profile["id"])


def configure_seerr(apps, jellyfin=None, username=None, password=None):
    settings_file = Path("/configs/seerr/settings.json")
    base = "http://jellyseerr:5055/api/v1"

    def request(route, payload=None, *, method=None, key=None):
        headers = {"X-Api-Key": key} if key else {}
        return request_json(f"{base}/{route}", payload, method=method, headers=headers)

    print("Seerr: checking API and service connections")
    try:
        public = wait_for(lambda: request("settings/public"), "Seerr")
    except RuntimeError as error:
        print(f"Seerr setup skipped: {error}. Check 'docker compose logs --tail 60 jellyseerr'.")
        return
    fresh = not public["initialized"]
    if fresh and jellyfin is None:
        print("Seerr: set JELLYFIN_ADMIN_PASSWORD to run automatic setup.")
        return

    settings = json.loads(settings_file.read_text())
    if fresh and not settings["jellyfin"]["ip"]:
        # Seerr 3.5.2 interpolates urlBase directly when building the Jellyfin URL.
        login = {"hostname": "jellyfin", "port": 8096, "useSsl": False, "urlBase": "",
                 "username": username, "password": password, "serverType": 2}
        if os.environ["SEERR_ADMIN_EMAIL"]:
            login["email"] = os.environ["SEERR_ADMIN_EMAIL"]
        request("auth/jellyfin", login)
        settings = json.loads(settings_file.read_text())

    key = settings["main"]["apiKey"]
    host = os.environ["PUBLIC_HOST"]
    if jellyfin is not None:
        server_id, names = jellyfin
        linked = request("settings/jellyfin", key=key)
        if linked.get("serverId") == server_id:
            external_url = f"http://{host}:{os.environ['JELLYFIN_PORT']}"
            if linked.get("externalHostname") != external_url:
                request("settings/jellyfin", {"externalHostname": external_url}, key=key)
            libraries = request("settings/jellyfin/library", key=key)
            if names.difference(library["name"] for library in libraries):
                libraries = request("settings/jellyfin/library/sync", method="POST", key=key)
            for library in libraries:
                if library["name"] in names and not library["enabled"]:
                    request(f"settings/jellyfin/library/{library['id']}",
                            {"enabled": True}, method="PUT", key=key)
            missing = names - {library["name"] for library in libraries}
            if missing:
                raise RuntimeError("Seerr could not find Jellyfin libraries: " + ", ".join(sorted(missing)))
        elif fresh:
            raise RuntimeError("Seerr is linked to a different media server; finish its setup in the browser.")

    for service, arr in apps.items():
        port = os.environ[f"{service.upper()}_PORT"]
        external_url = f"http://{host}:{port}{arr.base_path}"
        route = f"settings/{service}"
        instances = request(route, key=key)
        is_radarr = service == "radarr"
        profile_variable = f"SEERR_{service.upper()}_PROFILE"
        anime_variable = "SEERR_SONARR_ANIME_PROFILE"
        managed = [instance for instance in instances if instance["hostname"] == service]
        default = next((instance for instance in managed if instance["isDefault"] and not instance["is4k"]), None)
        profile_settings = {}
        if default is not None and os.environ[profile_variable]:
            profile = quality_profile(arr, profile_variable)
            profile_settings.update(activeProfileId=profile["id"], activeProfileName=profile["name"])
        if default is not None and not is_radarr and os.environ[anime_variable]:
            anime = quality_profile(arr, anime_variable)
            profile_settings.update(activeAnimeProfileId=anime["id"], activeAnimeProfileName=anime["name"])
        for instance in managed:
            changes = {"externalUrl": external_url}
            if instance is default:
                changes.update(profile_settings)
            if any(instance.get(name) != value for name, value in changes.items()):
                instance.update(changes)
                request(f"{route}/{instance['id']}", instance, method="PUT", key=key)
        if jellyfin is None or instances:
            continue

        profile = quality_profile(arr, profile_variable)
        payload = {
            "name": service.capitalize(), "hostname": service, "port": 7878 if is_radarr else 8989,
            "apiKey": arr.key, "useSsl": False, "baseUrl": arr.base_path, "externalUrl": external_url,
            "activeProfileId": profile["id"], "activeProfileName": profile["name"],
            "activeDirectory": "/data/movies" if is_radarr else "/data/tvshows",
            "is4k": False, "isDefault": True, "syncEnabled": True, "preventSearch": False,
            "tags": [], "tagRequests": False, "overrideRule": [],
        }
        if is_radarr:
            payload["minimumAvailability"] = "released"
        else:
            anime_profile = (quality_profile(arr, "SEERR_SONARR_ANIME_PROFILE")
                             if os.environ["SEERR_SONARR_ANIME_PROFILE"] else profile)
            payload.update(enableSeasonFolders=True, seriesType="standard", animeSeriesType="anime",
                           monitorNewItems="all", animeTags=[], activeAnimeDirectory="/data/anime",
                           activeAnimeProfileId=anime_profile["id"], activeAnimeProfileName=anime_profile["name"])
        request(route, payload, key=key)

    if fresh:
        request("settings/initialize", method="POST", key=key)
    print("Seerr: service connections configured")


def configure_jellyfin_enhanced(*, install=True):
    desired_file = JELLYFIN_CONFIG_DIR / "enhanced.json"
    if not desired_file.is_file():
        return 0
    integration = json.loads(desired_file.read_text(encoding="utf-8-sig"))
    repository_url = integration["repositoryUrl"]
    plugin_name = "Jellyfin Enhanced"
    plugin_id = "f69e946a-4b3c-4e9a-8f0a-8d7c1b2c4d9b"
    settings = json.loads(Path("/configs/seerr/settings.json").read_text())
    key = settings["main"]["apiKey"]
    linked = request_json("http://jellyseerr:5055/api/v1/settings/jellyfin", headers={"X-Api-Key": key})

    with jellyfin_session(os.environ["JELLYFIN_ADMIN_USER"],
                          os.environ["JELLYFIN_ADMIN_PASSWORD"]) as (request, server_id):
        if linked.get("serverId") != server_id:
            raise RuntimeError("Seerr must be linked to this Jellyfin server")

        def find_plugin():
            return next((plugin for plugin in request("Plugins")
                         if plugin["Id"].replace("-", "").lower() == plugin_id.replace("-", "")
                         and plugin["Status"] != "Superseded"), None)

        plugin = find_plugin()
        if plugin is None and install:
            repositories = request("Repositories")
            repository = next((item for item in repositories if item["Url"] == repository_url), None)
            if repository is None:
                repositories.append({"Name": plugin_name, "Url": repository_url, "Enabled": True})
                request("Repositories", repositories)
            elif not repository["Enabled"]:
                raise RuntimeError("The Jellyfin Enhanced repository is disabled")
            query = urlencode({"repositoryUrl": repository_url, "assemblyGuid": plugin_id})
            request(f"Packages/Installed/Jellyfin%20Enhanced?{query}", method="POST", timeout=90)

            # The install API waits for extraction, but /Plugins may only list the new plugin after restart.
            print("Jellyfin Enhanced: package installed, restarting Jellyfin to load it")
            return 10

        if plugin is None:
            raise RuntimeError("Jellyfin Enhanced was not found after restart. "
                               "Check 'docker compose logs --tail 100 jellyfin'.")
        if plugin["Status"] == "Restart" and install:
            return 10
        if plugin["Status"] != "Active":
            raise RuntimeError(f"Jellyfin Enhanced has status {plugin['Status']}")

        route = f"Plugins/{plugin_id}/Configuration"
        config = request(route)
        desired = dict(integration["settings"], JellyseerrApiKey=key)
        # Preserve the JSON property spelling returned by the Jellyfin API.
        names = {name.lower(): name for name in config}
        updates = {names.get(name.lower(), name): value for name, value in desired.items()}
        if any(config.get(name) != value for name, value in updates.items()):
            config.update(updates)
            request(route, config)
            saved = {name.lower(): value for name, value in request(route).items()}
            unsaved = [name for name, value in integration["settings"].items()
                       if saved.get(name.lower()) != value]
            if unsaved:
                raise RuntimeError("Jellyfin Enhanced did not save: " + ", ".join(unsaved))
        print("Jellyfin Enhanced: Seerr search configured")
        return 0


def main():
    qbit_password = os.environ["QBITTORRENT_PASSWORD"]
    jellyfin_password = os.environ["JELLYFIN_ADMIN_PASSWORD"]
    jellyfin_user = os.environ["JELLYFIN_ADMIN_USER"]
    tracker_user = os.environ["RUTRACKER_USERNAME"].strip()
    tracker_password = os.environ["RUTRACKER_PASSWORD"]
    arr_user = os.environ.get("ARR_ADMIN_USERNAME") or jellyfin_user
    arr_password = os.environ.get("ARR_ADMIN_PASSWORD") or jellyfin_password
    prowlarr = None
    if qbit_password:
        print("qBittorrent: configuring access and download paths")
        if len(qbit_password) < 6:
            raise RuntimeError("Set QBITTORRENT_PASSWORD to a strong password of at least 6 characters")
        configure_qbittorrent(os.environ["QBITTORRENT_USER"], qbit_password,
                              os.environ["QBITTORRENT_INITIAL_PASSWORD"])
        prowlarr = wait_for(lambda: Arr("prowlarr", 9696, "v1"), "Prowlarr")

    apps = (
        ("radarr", 7878, ("movies",), "moviecategory"),
        ("sonarr", 8989, ("tvshows", "anime"), "tvcategory"),
    )
    configured_apps = {}
    for name, port, folders, category_field in apps:
        print(f"{name}: checking API and library roots")
        arr = wait_for(lambda: Arr(name, port, "v3"), name)
        for folder in folders:
            arr.add_root(f"/data/{folder}")
        if qbit_password:
            arr.add_integration(
                "downloadclient", "QBittorrent", "qBittorrent",
                {"host": "qbittorrent", "port": 5080, "username": os.environ["QBITTORRENT_USER"],
                 "password": qbit_password, category_field: name},
                enable=True, removeCompletedDownloads=True,
            )
            enable_completed_torrent_cleanup(arr)
            prowlarr.add_integration(
                "applications", name, name.capitalize(),
                {"prowlarrurl": prowlarr.url, "baseurl": arr.url, "apikey": arr.key},
                syncLevel="fullSync",
            )
        configured_apps[name] = arr
    jellyfin = configure_jellyfin(jellyfin_user, jellyfin_password) if jellyfin_password else None
    # Seerr is optional; do not prevent the launcher from publishing a configured
    # Jellyfin on the LAN if Seerr fails after its readiness check.
    try:
        configure_seerr(configured_apps, jellyfin, jellyfin_user, jellyfin_password)
    except HTTPError as error:
        print(f"Seerr setup failed: HTTP {error.code} from {error.url}. "
              "Continuing without Seerr. Check 'docker compose logs --tail 60 jellyseerr'.")
    except (RuntimeError, OSError, ValueError, StopIteration, KeyError) as error:
        print(f"Seerr setup failed: {error}. Continuing without Seerr. "
              "Check 'docker compose logs --tail 60 jellyseerr'.")

    if tracker_user and tracker_password:
        try:
            if prowlarr is None:
                prowlarr = wait_for(lambda: Arr("prowlarr", 9696, "v1"), "Prowlarr")
            configure_rutracker(prowlarr, tracker_user, tracker_password)
        except RuntimeError as error:
            print(f"RuTracker setup skipped: {error}")
        except (OSError, ValueError, StopIteration):
            print("RuTracker setup failed. Check Prowlarr System > Logs and the Byparr container.")
    elif tracker_user or tracker_password:
        print("RuTracker setup skipped: set both RUTRACKER_USERNAME and RUTRACKER_PASSWORD in .env.")

    if arr_password:
        if prowlarr is None:
            prowlarr = wait_for(lambda: Arr("prowlarr", 9696, "v1"), "Prowlarr")
        for arr in (*configured_apps.values(), prowlarr):
            configure_arr_login(arr, arr_user, arr_password)



if __name__ == "__main__":
    try:
        if sys.argv[1:] == ["export-jellyfin"]:
            export_jellyfin()
        elif sys.argv[1:] == ["backup-jellyfin"]:
            backup_jellyfin()
        elif len(sys.argv) == 3 and sys.argv[1] == "restore-jellyfin":
            restore_jellyfin(sys.argv[2])
        elif sys.argv[1:] in (["setup-jellyfin-enhanced"], ["configure-jellyfin-enhanced"]):
            try:
                raise SystemExit(configure_jellyfin_enhanced(install=sys.argv[1] == "setup-jellyfin-enhanced"))
            except (HTTPError, RuntimeError, OSError, ValueError, KeyError) as error:
                raise SystemExit(f"Jellyfin Enhanced setup failed: {error}") from None
        elif len(sys.argv) == 1:
            main()
        else:
            raise RuntimeError("Expected no arguments, export-jellyfin, backup-jellyfin or restore-jellyfin ARCHIVE")
    except HTTPError as error:
        raise SystemExit(f"Setup failed: HTTP {error.code} from {error.url}") from None
    except (RuntimeError, OSError, ValueError, StopIteration) as error:
        raise SystemExit(f"Setup failed: {error}") from None
