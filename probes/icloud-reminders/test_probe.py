"""Offline Windows tests. No real credentials or unmocked network calls."""
from dataclasses import asdict
import json
from pathlib import Path
import sys
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch
from urllib.parse import urlsplit

import requests

sys.path.insert(0, str(Path(__file__).resolve().parent))
import probe
import vault
from pyicloud.services.reminders._protocol import _encode_crdt_document
from pyicloud.services.reminders.models import Reminder, RemindersList
from pyicloud.services.reminders.exceptions import RemindersZoneNotFoundError

USER = "reader@example.invalid"
SECRET = "artificial-password"
TITLE = "虚构的提醒事项"


def account(region):
    zone = "icloud.com.cn" if region == "CN" else "icloud.com"
    return {"dsInfo": {"dsid": "test-" + region, "countryCode": region},
            "hsaTrustedBrowser": True,
            "webservices": {"ckdatabasews": {"url": "https://p01-ckdatabasews." + zone}}}


def signed_in(api, region):
    api.data = account(region)
    api.session.data.update(session_token="artificial-session", account_country=region)
    api.session.cookies.set("X-APPLE-WEBAUTH-TOKEN", "artificial-token",
                            domain=".icloud.com.cn" if region == "CN" else ".icloud.com")


class Checks(unittest.TestCase):
    def setUp(self):
        directory = TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.enterContext(patch.object(vault, "HOME", Path(directory.name)))
        self.routes = []
        self.enterContext(patch("socket.socket.connect", side_effect=AssertionError("No network")))
        self.enterContext(patch("requests.adapters.HTTPAdapter.send", side_effect=self.respond))
        self.enterContext(patch("pyicloud.base.get_password_from_keyring",
                                side_effect=AssertionError("No keyring")))

    def respond(self, request, **kwargs):
        target = urlsplit(request.url)
        method = target.path.rsplit("/", 1)[-1]
        self.routes.append((target.hostname, method))
        self.assertTrue(kwargs["verify"])
        self.assertTrue(kwargs["timeout"])
        if method == "validate":
            self.assertIn("artificial-token", request.headers["Cookie"])
            body = account("CN" if target.hostname.endswith(".cn") else "US")
        elif method == "requestWebAccessState":
            body = {"isICDRSDisabled": False}
        elif method == "zone":
            incoming = json.loads(request.body)["zones"][0]
            self.assertEqual(incoming["desiredRecordTypes"], ["List"])
            self.assertEqual(incoming["desiredKeys"], ["Deleted", "IsGroup"])
            first = not incoming.get("syncToken")
            records = [{"recordName": "sample", "recordType": "List", "fields": {}}]
            if first:
                records = [{"recordName": "group", "recordType": "List",
                            "fields": {"IsGroup": {"type": "INT64", "value": 1}}},
                           {"recordName": "removed", "recordType": "List", "fields": {}}]
            else:
                records.append({"recordName": "removed", "deleted": True})
            body = {"zones": [{"zoneID": incoming["zoneID"], "records": records,
                               "syncToken": "A" if first else "B", "moreComing": first}]}
        elif method == "query":
            self.assertEqual(json.loads(request.body)["resultsLimit"], 5)
            body = {"records": [{"recordName": "reminder", "recordType": "Reminder",
                                 "fields": {"List": {"type": "REFERENCE", "value": {
                                     "recordName": "sample", "action": "VALIDATE"}},
                                     "TitleDocument": {"type": "STRING",
                                                       "value": _encode_crdt_document(TITLE)}}}]}
        else:
            self.fail("Unexpected request")
        response = requests.Response()
        response.url = request.url
        response.request = request
        response.status_code = 200
        response.headers["Content-Type"] = "application/json"
        response._content = json.dumps(body).encode()
        return response

    def seed(self, region):
        with probe.connection(region, USER, SECRET) as api:
            signed_in(api, region)
            api.session._save_session_data()
            self.assertIsNone(api.session.cookies.filename)
            probe.persist(api, region)

    def test_two_regions_private_lists_paging_and_read(self):
        for region in ("CN", "US"):
            self.seed(region)
            events = []
            result = probe.run(region, None, self.fail, events.append)
            self.assertEqual(result, probe.Result("read", True, True, True, 1, 1, 1, 1))
            self.assertEqual([action for _, action in self.routes],
                             ["validate", "requestWebAccessState", "zone", "zone", "query"])
            self.assertTrue(all(host.endswith(".cn") == (region == "CN") for host, _ in self.routes))
            self.routes.clear()
            state = vault.load(region)
            self.assertNotIn(SECRET, str(state))
            self.assertNotIn(TITLE, str(state))
            for value in (TITLE, SECRET, USER, "artificial-session", "artificial-token"):
                self.assertNotIn(value, str([asdict(x) for x in events + [result]]))
                self.assertNotIn(value.encode(), vault.session_file(region).read_bytes())
        self.assertEqual(sorted(x.name for x in vault.HOME.iterdir()), ["CN.dpapi", "US.dpapi"])

    def test_dpapi_isolation_and_bad_cache(self):
        self.seed("US")
        sealed = vault.session_file("US").read_bytes()
        with self.assertRaises(OSError):
            vault.protect("CN", sealed, decrypt=True)
        vault.session_file("CN").write_bytes(sealed[:20])
        self.assertEqual(probe.run("CN", None, self.fail, self.fail_if_read).status, "storage")
        self.assertFalse(self.routes)

    def fail_if_read(self, event):
        self.assertNotIn(event.status, ("lists", "query"))

    def test_scope(self):
        base = "https://p01-ckdatabasews.icloud.com/database/1/com.apple.reminders/production/"
        url = base + "private/records/query"
        self.assertTrue(probe.allowed("POST", url, False))
        for path in ("private/records/modify", "private/zones/modify", "shared/records/query"):
            self.assertFalse(probe.allowed("POST", base + path, False))
        for bad in (url.replace("https:", "http:"), url.replace(".com/", ".com.invalid/"),
                    url.replace("reminders", "notes"), "https://setup.icloud.com/setup/ws/1/logout"):
            self.assertFalse(probe.allowed("POST", bad, False))
        with probe.connection("US", USER) as api:
            for method in ("POST", "DELETE", "PATCH", "PUT"):
                with self.assertRaises(probe.Stop):
                    api.session.request(method, base + "private/records/modify")
        self.assertFalse(self.routes)

    def test_region_or_identity_mismatch(self):
        with probe.connection("CN", USER) as api:
            signed_in(api, "US")
            with self.assertRaisesRegex(probe.Stop, "region"):
                probe.check_identity(api, "CN")
            with self.assertRaisesRegex(probe.Stop, "identity"):
                probe.check_identity(api, "US", {"identity": "other"})
            self.seed("CN")
            api.data["dsInfo"]["dsid"] = "test-CN"
            with self.assertRaisesRegex(probe.Stop, "duplicate"):
                probe.check_identity(api, "US")

    def test_two_factor_and_new_client(self):
        original = probe.base.PyiCloudService.authenticate

        def challenge(api):
            if api._password_raw is None:
                return original(api)
            api._requires_mfa = True

        def verify(api, code):
            if code != "012345":
                return False
            signed_in(api, "US")
            api._requires_mfa = False
            return True

        cls = probe.base.PyiCloudService
        with (patch.object(cls, "authenticate", challenge),
              patch.object(cls, "request_2fa_code", return_value=True),
              patch.object(cls, "validate_2fa_code", verify)):
            for code, expected in ((None, "cancelled"), ("000000", "bad_code"), ("012345", "read")):
                result = probe.run("US", (USER, SECRET), lambda: code, lambda _: None)
                self.assertEqual(result.status, expected)
                self.assertEqual(vault.session_file("US").exists(), expected == "read")

    def test_empty_distinct_from_inaccessible(self):
        from unittest.mock import Mock
        service = Mock()
        service.list_reminders.return_value.reminders = []
        item = RemindersList(id="only", title="Private")
        with patch.object(probe, "private_lists", return_value=[]):
            self.assertEqual(probe.sample(service, probe.Result(), lambda _: None).status, "no_lists")
        with patch.object(probe, "private_lists", return_value=[item]):
            self.assertEqual(probe.sample(service, probe.Result(), lambda _: None).status, "empty")
            service.list_reminders.return_value.reminders = [
                Reminder(id="x", list_id="only", title="Untitled")]
            self.assertEqual(probe.sample(service, probe.Result(), lambda _: None).status, "metadata")
        self.assertEqual(probe.classify(RemindersZoneNotFoundError("missing"), "lists"), "no_zone")

    def test_expired_no_relogin_or_overwrite(self):
        self.seed("US")
        path = vault.session_file("US")
        before = path.read_bytes()
        with patch.object(probe.base.PyiCloudService, "authenticate",
                          side_effect=probe.errors.PyiCloudFailedLoginException(SECRET)):
            result = probe.run("US", None, self.fail, self.fail_if_read)
        self.assertEqual(result.status, "expired")
        self.assertNotIn(SECRET, str(result))
        self.assertEqual(path.read_bytes(), before)

    def test_legacy_only_if_apple_offers_endpoint(self):
        host = "https://p01-reminders.icloud.com"
        self.assertFalse(probe.allowed("GET", host + "/rd/startup", False))
        self.assertFalse(probe.allowed("POST", host + "/rd/startup", False, host))
        self.assertFalse(probe.allowed("GET", host + "/rd/update", False, host))
        self.assertFalse(probe.allowed("GET", host + "/rd/startup", False, host + ".invalid"))
        self.assertTrue(probe.allowed("GET", host + "/rd/startup", False, host))
        with probe.connection("US", USER) as api:
            api.webservices = {"reminders": {"url": host}}
            missing = probe.Result(status="no_zone", personal_zone=False)
            with patch.object(api.session, "get") as get:
                get.return_value.status_code = 200
                get.return_value.json.return_value = {
                    "Collections": [{"guid": "abc", "title": "List"}],
                    "Reminders": [{"pGuid": "abc", "title": TITLE},
                                  {"pGuid": "missing", "title": "Other"}]}
                result = probe.legacy_sample(api, missing)
                self.assertEqual((result.status, result.backend, result.decoded), ("read", "legacy", 1))
                self.assertNotIn(TITLE, str(result))
                self.assertIsNone(api.session.legacy_root)
                get.return_value.json.return_value = {}
                with self.assertRaisesRegex(probe.Stop, "legacy_unavailable"):
                    probe.legacy_sample(api, missing)

    def test_missing_zone_is_not_login_failure(self):
        self.seed("US")
        with patch.object(probe, "private_lists", side_effect=RemindersZoneNotFoundError("missing")):
            def zones(request, **kwargs):
                path = urlsplit(request.url).path
                if not path.endswith("/zones/list"):
                    return self.respond(request, **kwargs)
                self.routes.append(("scope", path.split("/")[-3]))
                payload = [{"zoneID": {"zoneName": "test-shared"}}] if "/shared/" in path else []
                response = requests.Response()
                response.url = request.url
                response.request = request
                response.status_code = 200
                response.headers["Content-Type"] = "application/json"
                response._content = json.dumps({"zones": payload}).encode()
                return response

            with patch("requests.adapters.HTTPAdapter.send", side_effect=zones):
                result = probe.run("US", None, self.fail, lambda _: None)
            self.assertEqual(result.status, "no_zone")
            self.assertTrue(result.saved and result.restored)
            self.assertIs(result.personal_zone, False)
            self.assertIs(result.shared_zones, True)
            self.assertEqual(self.routes[-2:], [("scope", "private"), ("scope", "shared")])


if __name__ == "__main__":
    unittest.main(verbosity=2)
