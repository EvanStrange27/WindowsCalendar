"""One-shot, private-list PyiCloud probe. No credentials on the command line."""
from contextlib import contextmanager
from dataclasses import dataclass, replace
from importlib.metadata import version
from io import StringIO
import logging
import re
from unittest.mock import patch
from urllib.parse import urlsplit
from uuid import uuid4

import requests
from pyicloud import base, exceptions as errors
from pyicloud.common.cloudkit import CKErrorItem, CKRecord, CKTombstoneRecord
from pyicloud.services.reminders.exceptions import (
    RemindersApiError, RemindersAuthError, RemindersZoneNotFoundError,
)
from pyicloud.services.reminders.models import RemindersList
from pyicloud.session import PyiCloudSession
from tzlocal import get_localzone_name

import vault

PIN = "2026.12.4"
logging.disable(logging.CRITICAL)


@dataclass(frozen=True)
class Result:
    status: str = "login"
    country_verified: bool = False
    saved: bool = False
    restored: bool = False
    lists: int = 0
    queried: int = 0
    sampled: int = 0
    decoded: int = 0
    http: int | None = None
    failed_at: str | None = None
    personal_zone: bool | None = None
    shared_zones: bool | None = None
    backend: str = "cloudkit"


class Stop(Exception):
    """Only fixed application codes are safe to display."""


def allowed(method, url, china, legacy_root=None):
    """PyiCloud uses POST for CloudKit reads. Reject other databases and mutations."""
    target = urlsplit(url)
    if target.scheme != "https" or target.port not in (None, 443) or target.username is not None:
        return False
    host = target.hostname or ""
    path = target.path
    if host == "idmsa.apple.com":
        root = "/appleauth/auth"
        if not path.startswith(root):
            return False
        action = path[len(root):]
        return (method, action) in {
            ("GET", ""), ("GET", "/authorize/signin"), ("POST", "/signin/init"),
            ("POST", "/signin/complete"), ("GET", "/2sv/trust"),
            ("PUT", "/verify/phone"), ("POST", "/verify/phone/securitycode"),
            ("POST", "/verify/trusteddevice/securitycode"), ("POST", "/bridge/code/validate"),
        } or (method == "POST" and bool(re.fullmatch(r"/bridge/step/\d+", action)))
    suffix = "icloud.com.cn" if china else "icloud.com"
    if method == "GET" and path == "/rd/startup" and legacy_root:
        return host.endswith((".icloud.com", ".icloud.com.cn")) and (
            "https://" + target.netloc == legacy_root.rstrip("/")
        )
    if host == "setup." + suffix:
        return method == "POST" and path in {
            "/setup/ws/1/accountLogin", "/setup/ws/1/validate",
            "/setup/ws/1/requestWebAccessState", "/setup/ws/1/enableDeviceConsentForPCS",
            "/setup/ws/1/requestPCS",
        }
    return (method == "POST" and host.endswith((".icloud.com", ".icloud.com.cn"))
            and path in {
                "/database/1/com.apple.reminders/production/private/changes/zone",
                "/database/1/com.apple.reminders/production/private/records/query",
                "/database/1/com.apple.reminders/production/private/zones/list",
                "/database/1/com.apple.reminders/production/shared/zones/list",
            })


class MemorySession(PyiCloudSession):
    """Never let the library materialize its own .session or .cookiejar files."""

    def _load_session_data(self):
        self.cookies.filename = None

    def _save_session_data(self, *, raise_errors=False):
        pass

    def send(self, request, **kwargs):
        if not allowed(request.method, request.url, self.service.is_china_mainland,
                       getattr(self, "legacy_root", None)):
            raise Stop("blocked")
        if not kwargs.get("timeout"):
            kwargs["timeout"] = (12, 35)
        kwargs["verify"] = True
        return super().send(request, **kwargs)


@contextmanager
def connection(region, user, password=None, state=None):
    if version("pyicloud") != PIN:
        raise Stop("version")
    # This isolated program runs a single worker. PyiCloud has no session factory.
    with patch.object(base, "PyiCloudSession", MemorySession):
        api = base.PyiCloudService(
            user, password, cookie_directory=str(vault.HOME), authenticate=False,
            client_id=state["data"]["client_id"] if state else str(uuid4()),
            china_mainland=region == "CN", with_family=False, refresh_interval=None,
            verify=True, accept_terms=False,
        )
    try:
        if state:
            api.session.data.update(state["data"])
            api.session.cookies._really_load(
                StringIO(state["cookies"]), "memory", ignore_discard=True, ignore_expires=False
            )
        yield api
    finally:
        api._password_raw = None
        api._clear_trusted_device_bridge_state()
        api.session.close()


def persist(api, region):
    fields = ("client_id", "account_country", "session_token", "trust_token", "session_id", "scnt")
    data = {k: api.session.data[k] for k in fields if k in api.session.data}
    if not data.get("session_token"):
        raise Stop("untrusted")
    cookies = "#LWP-Cookies-2.0\n" + api.session.cookies.as_lwp_str(ignore_discard=True)
    vault.save(region, {"user": api.account_name, "data": data, "cookies": cookies,
                        "identity": api.data["dsInfo"]["dsid"]})


def check_identity(api, region, state=None):
    info = api.data.get("dsInfo") or {}
    identity = info.get("dsid")
    if not api.is_trusted_session or api.requires_2fa or api.requires_2sa or not identity:
        raise Stop("expired" if state else "untrusted")
    if state and str(identity) != str(state["identity"]):
        raise Stop("identity")
    country = str(api.session.data.get("account_country") or info.get("countryCode") or "").upper()
    expected = {"CN": {"CN", "CHN"}, "US": {"US", "USA"}}[region]
    if country and country not in expected:
        raise Stop("region")
    other = "US" if region == "CN" else "CN"
    if vault.session_file(other).exists():
        try:
            other_id = vault.load(other)["identity"]
        except (OSError, KeyError, ValueError):
            raise Stop("storage") from None
        if str(other_id) == str(identity):
            raise Stop("duplicate")
    return bool(country)


def private_lists(service):
    # The general lists() also fetches shared zones and may download membership assets.
    # Ask the pinned reader for private list metadata only, with no titles or attachments.
    active = {}
    tokens = set()
    for page in service._reads._iter_zone_change_pages(
        desired_record_types=["List"], desired_keys=["Deleted", "IsGroup"], results_limit=100
    ):
        if page.moreComing and (not page.syncToken or page.syncToken in tokens):
            raise Stop("pagination")
        tokens.add(page.syncToken)
        for record in page.records:
            if isinstance(record, CKErrorItem):
                raise Stop("cloud")
            if isinstance(record, CKTombstoneRecord):
                active.pop(record.recordName, None)
            elif isinstance(record, CKRecord) and record.recordType == "List":
                if record.fields.get_value("Deleted") or record.fields.get_value("IsGroup"):
                    active.pop(record.recordName, None)
                else:
                    active[record.recordName] = RemindersList(id=record.recordName, title="")
    return list(active.values())


def sample(service, result, publish):
    try:
        lists = private_lists(service)
    except RemindersZoneNotFoundError:
        # A missing private zone is not evidence of an empty list or a bad password.
        # Only check whether zones exist. Do not read records from shared zones.
        def present(client, name=None):
            try:
                return any(not zone.deleted and (not name or zone.zoneID.zoneName == name)
                           for zone in client.zones_list().zones)
            except (errors.PyiCloudException, requests.RequestException):
                return None

        return replace(result, status="no_zone", personal_zone=present(service._raw, "Reminders"),
                       shared_zones=present(service._shared_raw))
    result = replace(result, lists=len(lists), status="query")
    publish(result)
    if not lists:
        return replace(result, status="no_lists")
    for item in lists:
        batch = service.list_reminders(
            list_id=item, include_completed=True, results_limit=5,
            max_reminders=1, download_assets=False,
        )
        result = replace(result, queried=result.queried + 1)
        live = [r for r in batch.reminders if not r.deleted and r.id and r.list_id == item.id][:3]
        if live:
            good = sum(bool(r.title and r.title != "Untitled" and
                            "TitleDocument" not in r.undecodable_text_fields) for r in live)
            return replace(result, status="read" if good else "metadata",
                           sampled=len(live), decoded=good)
        publish(result)
    return replace(result, status="empty")


def legacy_sample(api, result):
    """Legacy PyiCloud startup read, only when a modern Reminders zone is absent."""
    if result.personal_zone is not False or not (api.webservices or {}).get("reminders"):
        return result
    root = api.get_webservice_url("reminders").rstrip("/")
    params = {**api.params, "clientVersion": "4.0", "lang": "en-us",
              "usertz": get_localzone_name()}
    api.session.legacy_root = root
    try:
        response = api.session.get(root + "/rd/startup", params=params, allow_redirects=False)
    finally:
        api.session.legacy_root = None
    if response.status_code != 200:
        raise Stop("legacy_unavailable")
    try:
        data = response.json()
    except ValueError:
        raise Stop("legacy_unavailable") from None
    if (not isinstance(data, dict) or not isinstance(data.get("Collections"), list)
            or not isinstance(data.get("Reminders"), list)):
        raise Stop("legacy_unavailable")
    lists = {row["guid"] for row in data["Collections"]
             if row.get("guid") and not row.get("deleted")}
    rows = [row for row in data["Reminders"]
            if row.get("pGuid") in lists and not row.get("deleted")][:3]
    good = sum(isinstance(row.get("title"), str) and bool(row["title"].strip()) for row in rows)
    status = ("read" if good else "metadata") if rows else ("empty" if lists else "no_lists")
    return replace(result, backend="legacy", status=status, lists=len(lists), queried=len(lists),
                   sampled=len(rows), decoded=good)


def classify(exc, stage):
    if isinstance(exc, Stop):
        return exc.args[0]
    for kind, code in (
        (errors.PyiCloudAccountLockedException, "locked"),
        (errors.PyiCloudAcceptTermsException, "terms"),
        (errors.PyiCloudPCSTimeoutException, "consent"),
        (errors.PyiCloudConnectionException, "network"),
        (requests.RequestException, "network"),
        (errors.PyiCloudServiceUnavailable, "unavailable"),
        (errors.PyiCloudTrustedDevicePromptException, "challenge"),
        (errors.PyiCloudTrustedDeviceVerificationException, "bad_code"),
        (errors.PyiCloudFailedLoginException, "expired" if stage == "restore" else "denied"),
        (errors.PyiCloudAuthRequiredException, "expired"),
        (RemindersZoneNotFoundError, "no_zone"),
        (RemindersAuthError, "access"),
        (RemindersApiError, "cloud"),
        (errors.PyiCloudAPIResponseException, "api"),
    ):
        if isinstance(exc, kind):
            return code
    return "storage" if stage == "save" else "unexpected"


def run(region, login, ask_code, report):
    """Sign in locally, then verify the saved state in a fresh, passwordless client."""
    current = Result()

    def publish(result):
        nonlocal current
        current = result
        report(result)

    try:
        if login:
            publish(current)
            with connection(region, *login) as api:
                del login
                api.authenticate()
                api._password_raw = None
                if api.requires_2fa:
                    if api.security_key_names:
                        raise Stop("security_key")
                    if not api.request_2fa_code():
                        raise Stop("challenge")
                    publish(replace(current, status="sms" if api.two_factor_delivery_method == "sms" else "code"))
                    code = ask_code()
                    if not code:
                        raise Stop("cancelled")
                    publish(replace(current, status="verify"))
                    if not api.validate_2fa_code(code):
                        raise Stop("bad_code")
                    del code
                elif api.requires_2sa:
                    raise Stop("legacy")
                verified = check_identity(api, region)
                publish(replace(current, status="save", country_verified=verified))
                persist(api, region)
        publish(replace(current, status="restore", saved=vault.session_file(region).is_file()))
        try:
            state = vault.load(region)
        except (OSError, ValueError):
            raise Stop("storage") from None
        with connection(region, state["user"], state=state) as api:
            api.authenticate()
            verified = check_identity(api, region, state)
            publish(replace(current, status="lists", restored=True, country_verified=verified))
            result = sample(api.reminders, current, publish)
            if result.status == "no_zone" and result.personal_zone is False:
                publish(replace(result, status="legacy_read", backend="legacy"))
                result = legacy_sample(api, result)
            publish(replace(result, status="save"))
            persist(api, region)
            return result
    except Exception as exc:
        status = getattr(getattr(exc, "response", None), "status_code", None)
        return replace(current, status=classify(exc, current.status), failed_at=current.status,
                       http=status if type(status) is int and 400 <= status < 600 else None)
