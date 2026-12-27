"""Bounded JSON over anonymous pipes. One account per process; no local service or listener."""
import json
import logging
import os
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parent))
logging.disable(logging.CRITICAL)
os.environ.pop("PYICLOUD_NOTES_DEBUG", None)
from pyicloud.services.reminders.exceptions import RemindersZoneNotFoundError
from wc_session import Failure, classify, connect, restore, seal, verify
from wc_read import CloudSnapshot, opaque, read_legacy

LIMIT = 16 * 1024 * 1024


def receive():
    raw = sys.stdin.buffer.readline(LIMIT + 1)
    if not raw or len(raw) > LIMIT or not raw.endswith(b"\n"):
        raise Failure("input")
    return json.loads(raw)


def emit(value, *, mutation=False):
    data = json.dumps(value, separators=(",", ":"), ensure_ascii=False, allow_nan=False).encode("utf-8")
    if len(data) > 32 * 1024 * 1024:
        data = b'{"ok":false,"error":"uncertain"}' if mutation else b'{"ok":false,"error":"limit"}'
    sys.stdout.buffer.write(data + b"\n")
    sys.stdout.buffer.flush()


def challenge(sms):
    emit({"challenge": "sms" if sms else "device"})
    return receive().get("code")


def run(request, ask=challenge):
    mode, region = request["mode"], request["region"]
    if mode not in ("login", "import", "read", "write", "notes"):
        raise Failure("input")
    state = None if mode == "login" else restore(region, request["session"], probe=mode == "import")
    cache = (state or {}).get("alarms", {}) if mode in ("read", "write") else {}
    with connect(region, state, request.get("login"), ask) as (api, identity):
        account = opaque("account", region, identity)
        if mode in ("read", "write", "notes") and account != request["account"]:
            raise Failure("identity")
        result_id = None
        try:
            if mode == "notes":
                from wc_notes import dispatch
                response = dispatch(api, region, account, request["query"])
                verify(api, region, {"identity": identity})
                return dict(ok=True, account=account, **response)
            try:
                snapshot = CloudSnapshot(api.reminders, account, cache)
            except RemindersZoneNotFoundError:
                if mode == "write":
                    raise Failure("readonly") from None
                data = read_legacy(api, account)
                cache = {}
            else:
                if mode == "write":
                    from wc_write import commit
                    snapshot, result_id = commit(api, snapshot, request["change"])
                data, cache = snapshot.data(), snapshot.cache
            verify(api, region, {"identity": identity})
            return dict(ok=True, account=account, loginName=api.account_name, session=seal(api, region, cache),
                        changedId=result_id, **data)
        except Exception as error:
            if api.session.sent:
                raise Failure("uncertain") from error
            raise


if __name__ == "__main__":
    if sys.stdin.isatty() or sys.stdout.isatty():
        sys.exit(2)
    try:
        command = receive()
        emit(run(command), mutation=command.get("mode") in ("write", "notes"))
    except Exception as error:
        emit({"ok": False, "error": classify(error)})
