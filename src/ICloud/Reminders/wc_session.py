"""Single-request PyiCloud session. No password, token or account name on disk or command line."""
import base64
import ctypes as ct
from ctypes import wintypes as win
from contextlib import contextmanager
from importlib.metadata import version
from io import StringIO
import json
import logging
import re
import sys
from tempfile import TemporaryDirectory
from unittest.mock import patch
from urllib.parse import urlsplit
from uuid import uuid4

import requests
from pyicloud import base, exceptions as errors
from pyicloud.services.reminders.exceptions import RemindersApiError, RemindersAuthError
from pyicloud.session import PyiCloudSession

PIN = "2026.12.4"
COUNTRIES = {"CN": {"CN", "CHN"}, "US": {"US", "USA"}}
DB = "/database/1/com.apple.reminders/production/private/"
NOTES_DB = "/database/1/com.apple.notes/production/private/"
logging.disable(logging.CRITICAL)


class Failure(Exception):
    """Only application-defined codes may leave this process."""


class Blob(ct.Structure):
    _fields_ = [("size", win.DWORD), ("data", ct.c_void_p)]

    @classmethod
    def of(cls, data):
        return cls(len(data), ct.cast(ct.c_char_p(data), ct.c_void_p))


def dpapi(region, payload, *, decrypt=False, probe=False):
    if region not in COUNTRIES or not 0 < len(payload) <= 512 * 1024 or probe and not decrypt:
        raise Failure("storage")
    crypt = ct.WinDLL("crypt32", use_last_error=True)
    func = crypt.CryptUnprotectData if decrypt else crypt.CryptProtectData
    ptr = ct.POINTER(Blob)
    func.argtypes = [ptr, ct.c_void_p, ptr, ct.c_void_p, ct.c_void_p, win.DWORD, ptr]
    func.restype = win.BOOL
    context = "RemindersProbe.v1." if probe else "WindowsCalendar.Reminders.v1."
    data, entropy, result = Blob.of(payload), Blob.of((context + region).encode("ascii")), Blob()
    if not func(ct.byref(data), None, ct.byref(entropy), None, None, 1, ct.byref(result)):
        raise Failure("storage")
    try:
        return ct.string_at(result.data, result.size)
    finally:
        ct.memset(result.data, 0, result.size)
        free = ct.WinDLL("kernel32").LocalFree
        free.argtypes = [ct.c_void_p]
        free.restype = ct.c_void_p
        free(result.data)


def restore(region, sealed, *, probe=False):
    try:
        state = json.loads(dpapi(region, base64.b64decode(sealed, validate=True), decrypt=True, probe=probe))
        if (not isinstance(state["user"], str) or not state["user"] or not state["identity"]
                or not state["data"]["session_token"] or not state["data"]["client_id"]
                or not state["cookies"].startswith("#LWP-Cookies-2.0")):
            raise Failure("storage")
        return state
    except (TypeError, ValueError, AttributeError, KeyError):
        raise Failure("storage") from None


def seal(api, region, cache):
    keys = ("client_id", "account_country", "session_token", "trust_token", "session_id", "scnt")
    data = {k: api.session.data[k] for k in keys if k in api.session.data}
    if not data.get("session_token"):
        raise Failure("expired")
    cookies = "#LWP-Cookies-2.0\n" + api.session.cookies.as_lwp_str(ignore_discard=True)
    state = {"user": api.account_name, "identity": str(api.data["dsInfo"]["dsid"]),
             "data": data, "cookies": cookies, "alarms": cache}
    raw = json.dumps(state, separators=(",", ":")).encode("utf-8")
    encrypted = dpapi(region, raw)
    if dpapi(region, encrypted, decrypt=True) != raw:
        raise Failure("storage")
    return base64.b64encode(encrypted).decode("ascii")


def safe_url(url):
    target = urlsplit(url)
    if (target.scheme != "https" or not target.hostname or target.port not in (None, 443)
            or target.username is not None or "\\" in target.netloc or target.fragment):
        raise Failure("blocked")
    return target


def asset_url(url):
    target = safe_url(url)
    if not target.hostname.endswith((".icloud-content.com.cn", ".icloud-content.com")):
        raise Failure("blocked")
    return url


def allowed(method, url, region, *, login=False, root=None, write=False, legacy=None, notes=False, note_asset=False):
    target = safe_url(url)
    host, path = target.hostname, target.path
    if login and host == "idmsa.apple.com" and path.startswith("/appleauth/auth"):
        action = path[len("/appleauth/auth"):]
        return (method, action) in {
            ("GET", ""), ("GET", "/authorize/signin"), ("POST", "/signin/init"),
            ("POST", "/signin/complete"), ("GET", "/2sv/trust"),
            ("PUT", "/verify/phone"), ("POST", "/verify/phone/securitycode"),
            ("POST", "/verify/trusteddevice/securitycode"), ("POST", "/bridge/code/validate"),
        } or (method == "POST" and bool(re.fullmatch(r"/bridge/step/\d+", action)))
    if not host.endswith((".icloud.com", ".icloud.com.cn")):
        return False
    if host == ("setup.icloud.com.cn" if region == "CN" else "setup.icloud.com"):
        return method == "POST" and path in {
            "/setup/ws/1/accountLogin", "/setup/ws/1/validate", "/setup/ws/1/requestWebAccessState",
            "/setup/ws/1/enableDeviceConsentForPCS", "/setup/ws/1/requestPCS",
        }
    if method == "GET":
        return not notes and legacy and "https://" + target.netloc == legacy and path == "/rd/startup"
    if not root or "https://" + target.netloc != root or method != "POST":
        return False
    if notes:
        return path in (NOTES_DB + "changes/zone", NOTES_DB + "records/query", NOTES_DB + "records/lookup") or (
            write and (path == NOTES_DB + "records/modify" or note_asset and path == NOTES_DB + "assets/upload"))
    return path in (DB + "changes/zone", DB + "records/query", DB + "records/lookup", DB + "zones/list") or (
        write and path in (DB + "records/modify", DB + "assets/upload"))


class MemorySession(PyiCloudSession):
    region = ""
    login = False
    root = legacy = None
    notes = write = sent = False

    def _load_session_data(self):
        self.cookies.filename = None

    def _save_session_data(self, *, raise_errors=False):
        pass

    def request(self, method, url, **kwargs):
        if method.upper() == "POST" and isinstance(kwargs.get("data"), bytes):
            if self.notes or not self.write or not getattr(self, "uploading", False):
                raise Failure("blocked")
            # A CloudKit asset has its own one-shot URL. Never forward account cookies.
            return requests.post(asset_url(url), data=kwargs["data"], timeout=(10, 40),
                                 headers={"Content-Type": "application/octet-stream"}, allow_redirects=False)
        # The normal Apple session may re-authenticate and repeat failed requests.
        # Mutating CloudKit POSTs must be sent exactly once, without redirects.
        if urlsplit(url).path in (DB + "records/modify", DB + "assets/upload"):
            kwargs["allow_redirects"] = False
            return requests.Session.request(self, method, url, **kwargs)
        return super().request(method, url, **kwargs)

    def send(self, request, **kwargs):
        if not allowed(request.method, request.url, self.region, login=self.login, root=self.root,
                       write=self.write, legacy=self.legacy, notes=self.notes):
            raise Failure("blocked")
        # Notes mutations must go through the pinned one-shot adapter in wc_notes.
        if urlsplit(request.url).path == NOTES_DB + "records/modify":
            raise Failure("blocked")
        if urlsplit(request.url).path == DB + "records/modify":
            if self.sent:
                raise Failure("replay")
            self.sent = True
        kwargs["timeout"] = (10, 35)
        kwargs["verify"] = True
        return super().send(request, **kwargs)


def verify(api, region, state):
    info = api.data.get("dsInfo") or {}
    identity = info.get("dsid")
    if not api.is_trusted_session or api.requires_2fa or api.requires_2sa or not identity:
        raise Failure("expired")
    if state and str(identity) != str(state["identity"]):
        raise Failure("identity")
    country = str(api.session.data.get("account_country") or info.get("countryCode") or "").upper()
    if country not in COUNTRIES[region]:
        raise Failure("region")
    return str(identity)


@contextmanager
def connect(region, state, login, ask):
    if region not in COUNTRIES or sys.version_info[:2] != (3, 12) or version("pyicloud") != PIN:
        raise Failure("version")
    # One worker, one account. Suppress both normal and class-qualified cookie writes.
    with TemporaryDirectory(prefix="wcal-rem-") as tmp, patch.object(base, "PyiCloudSession", MemorySession), \
            patch.object(PyiCloudSession, "_save_session_data", MemorySession._save_session_data):
        api = base.PyiCloudService(
            state["user"] if state else login["user"], None if state else login.pop("password"),
            cookie_directory=tmp, authenticate=False,
            client_id=state["data"]["client_id"] if state else str(uuid4()),
            china_mainland=region == "CN", with_family=False, refresh_interval=None,
            verify=True, accept_terms=False)
        session = api.session
        session.region, session.login = region, not state
        try:
            if state:
                session.data.update(state["data"])
                session.cookies._really_load(StringIO(state["cookies"]), "memory",
                                             ignore_discard=True, ignore_expires=False)
            api.authenticate()
            api._password_raw = None
            if not state and api.requires_2fa:
                if api.security_key_names or not api.request_2fa_code():
                    raise Failure("challenge")
                code = ask(api.two_factor_delivery_method == "sms")
                if not code or not re.fullmatch(r"[0-9]{6}", code) or not api.validate_2fa_code(code):
                    raise Failure("code")
                del code
            session.login = False
            identity = verify(api, region, state)
            session.root = api.reminders.service_root.rstrip("/")
            yield api, identity
        finally:
            api._password_raw = None
            api._clear_trusted_device_bridge_state()
            session.close()


def classify(exc):
    if isinstance(exc, Failure):
        return exc.args[0]
    for kind, code in (
        (errors.PyiCloudAccountLockedException, "locked"),
        (errors.PyiCloudAcceptTermsException, "terms"),
        (errors.PyiCloudPCSTimeoutException, "consent"),
        (errors.PyiCloudConnectionException, "network"),
        (requests.RequestException, "network"),
        (errors.PyiCloudTrustedDeviceVerificationException, "code"),
        (errors.PyiCloudFailedLoginException, "expired"),
        (errors.PyiCloudAuthRequiredException, "expired"),
        (RemindersAuthError, "expired"),
        (RemindersApiError, "cloud"),
        (errors.PyiCloudAPIResponseException, "service"),
    ):
        if isinstance(exc, kind):
            return code
    return "unexpected"
