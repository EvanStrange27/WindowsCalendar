"""ListSection records and their parent list's independently merged membership document."""
import json
import math
import time
from uuid import UUID

import requests
from urllib3.exceptions import HTTPError

from wc_session import Failure, asset_url

VERSION = 20230430
MEMBERSHIP = "MembershipsOfRemindersInSections"
ASSET = MEMBERSHIP + "AsData"
CHECKSUM = MEMBERSHIP + "Checksum"
LIMIT = 4 * 1024 * 1024


def asset_bytes(asset):
    if not asset or (asset.size or 0) > LIMIT:
        raise Failure("sections")
    raw = asset.downloadedData
    if raw is None:
        # Do not send the account cookie with a temporary CloudKit asset URL.
        with requests.get(asset_url(asset.downloadURL), timeout=(6, 12), stream=True, allow_redirects=False) as response:
            if response.status_code != 200:
                raise Failure("sections")
            raw = response.raw.read(LIMIT + 1, decode_content=True)
    if len(raw) > LIMIT:
        raise Failure("sections")
    return raw


def uid(value):
    if not isinstance(value, str) or str(UUID(value)).upper() != value.upper():
        raise ValueError()
    return value.upper()


def read_document(record):
    """Never start an empty membership table if a previous table failed to load."""
    asset = record.fields.get_value(ASSET)
    if not asset and not record.fields.get_value(CHECKSUM):
        return dict(minimumSupportedVersion=VERSION, memberships=[])
    try:
        doc = json.loads(asset_bytes(asset))
        if (type(doc["minimumSupportedVersion"]) is not int or doc["minimumSupportedVersion"] > VERSION or
                not isinstance(doc["memberships"], list) or len(doc["memberships"]) > 50000):
            return None
        members = set()
        for row in doc["memberships"]:
            member = uid(row["memberID"])
            if (member in members or type(row["modifiedOn"]) not in (float, int) or
                    not math.isfinite(row["modifiedOn"])):
                return None
            members.add(member)
            if row.get("groupID") is not None:
                uid(row["groupID"])
        return doc
    except (Failure, KeyError, TypeError, AttributeError, ValueError, OverflowError, RecursionError,
            OSError, requests.RequestException, HTTPError):
        return None


def encode_change(document, member, group):
    # The device stores raw UUIDs, not CloudKit record names. Preserve all other
    # entries, including tombstones and fields that this client does not edit.
    if document is None:
        raise Failure("sections")
    member = uid(member)
    entries = list(document["memberships"])
    prior = next((entry for entry in entries if uid(entry["memberID"]) == member), None)
    now = time.time() - 978307200  # NSDate, seconds since 2001-01-01
    changed = dict(prior or {}, memberID=member, modifiedOn=max(now, (prior or {}).get("modifiedOn", 0) + 0.001))
    if group is None:
        changed.pop("groupID", None)
    else:
        changed["groupID"] = uid(group)
    if prior is None:
        entries.append(changed)
    else:
        entries[entries.index(prior)] = changed
    data = json.dumps(dict(document, memberships=entries), allow_nan=False, separators=(",", ":")).encode()
    if len(data) > LIMIT:
        raise Failure("limit")
    return data
