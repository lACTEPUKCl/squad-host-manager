"""Check overdue Cherry rentals independently of the coordinator process."""
from contextlib import closing
import datetime as dt
import json
import pathlib
import re
import sqlite3
import sys
import urllib.error
import urllib.request

ROOT = pathlib.Path(__file__).resolve().parent
HOOK = re.compile(r"https://discord\.com/api(?:/v10)?/webhooks/[0-9]{17,22}/[A-Za-z0-9_-]{30,200}")


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args):
        return None


def check():
    now = dt.datetime.now(dt.timezone.utc)
    with closing(sqlite3.connect(f"file:{ROOT}/data/pool.db?mode=ro", uri=True)) as db:
        primary = json.loads(db.execute("select value from documents where id='pool'").fetchone()[0])
        if primary.get("Provider", "cherry") == "cherry":
            pool = primary
        else:
            row = db.execute("select value from documents where id='pool-cherry'").fetchone()
            if not row:
                return
            pool = json.loads(row[0])
        owners = [r[0] for r in db.execute("select id from users where admin=1 and id not in (select id from disabled_users)")]
    lease = pool.get("Lease")
    if not lease or lease["HostId"] != pool.get("HostId"):
        return
    if not lease.get("Closing") and now < dt.datetime.fromisoformat(lease["End"]):
        return
    host = lease["HostId"]
    if not re.fullmatch(r"[0-9]+", host):
        raise ValueError("Invalid Cherry server ID")
    opener = urllib.request.build_opener(NoRedirect())
    key = (ROOT / "secrets/cherry-token").read_text().strip()
    request = urllib.request.Request(f"https://api.cherryservers.com/v1/servers/{host}", headers={"Authorization": "Bearer " + key})
    try:
        with opener.open(request, timeout=15) as response:
            if str(json.load(response)["id"]) != host:
                raise ValueError("Unexpected Cherry server ID")
    except urllib.error.HTTPError as error:
        if error.code == 404:
            return
        raise
    hooks = {pool.get("Discord", {}).get(owner, {}).get("Webhook") for owner in owners
             if pool.get("Discord", {}).get(owner, {}).get("Enabled")}
    hooks = {hook for hook in hooks if hook and HOOK.fullmatch(hook)}
    if not hooks:
        raise RuntimeError("Overdue rental: configure Discord notifications for the hosting owner")
    receipt = pathlib.Path("/var/lib/squad-cherry-watch") / host
    if receipt.exists() and now.timestamp() - receipt.stat().st_mtime < 3600:
        return
    message = f"Cherry #{host}: cancellation is overdue. Open the Cherry Servers panel, verify the host and cancel its rental to stop charges."
    body = json.dumps({"content": message, "allowed_mentions": {"parse": []}}).encode()
    for hook in hooks:
        with opener.open(urllib.request.Request(hook + "?wait=true", data=body, headers={"Content-Type": "application/json"}), timeout=15):
            pass
    receipt.touch()


if __name__ == "__main__":
    try:
        check()
    except Exception as error:
        print("Cherry lease monitor:", type(error).__name__, getattr(error, "code", ""), file=sys.stderr)
        sys.exit(1)
