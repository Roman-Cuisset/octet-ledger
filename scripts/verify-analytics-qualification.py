"""Check packaged analytics against independent byte counts in a disposable profile."""

from concurrent.futures import ThreadPoolExecutor
from contextlib import closing
import csv
from datetime import datetime, timezone
import io
import json
import os
from pathlib import Path
import shutil
import sqlite3
import subprocess

from html.parser import HTMLParser


class TableRows(HTMLParser):
    def __init__(self):
        super().__init__()
        self.rows = []
        self.cells = []
        self.value = None
        self.resources = []

    def handle_starttag(self, tag, attrs):
        if tag in ("td", "th"):
            self.value = ""
        if tag in ("script", "link", "img", "iframe") or any(k in ("src", "href") for k, _ in attrs):
            self.resources.append(tag)

    def handle_data(self, data):
        if self.value is not None:
            self.value += data

    def handle_endtag(self, tag):
        if tag in ("td", "th"):
            self.cells.append(self.value)
            self.value = None
        elif tag == "tr":
            self.rows.append(self.cells)
            self.cells = []


def verify(candidate, stable, directory, run, sha256):
    profile = directory / "analytics profile"
    seed = subprocess.run(
        ["dotnet", "run", "--project", "tests/OctetLedger.Benchmarks", "-c", "Release", "--no-restore",
         "--", "analytics", str(profile), "30", "25", "2026-12-28T00:00:00Z"],
        check=True, capture_output=True, encoding="utf-8", timeout=180,
    )
    assert json.loads(seed.stdout.splitlines()[-1])["appCount"] == 25
    primary = profile / "octetledger.db"
    applications = profile / "octetledger-apps.db"
    budgets = profile / "budgets.json"
    original = [sha256(primary), sha256(applications)]
    first = int(datetime(2026, 12, 1, tzinfo=timezone.utc).timestamp())
    last = int(datetime(2026, 12, 4, tzinfo=timezone.utc).timestamp())
    dates = ("--from", "2026-12-01", "--to", "2026-12-04", "--zone", "UTC")
    with closing(sqlite3.connect(primary)) as db:
        assert db.execute("PRAGMA user_version").fetchone()[0] == 7
        expected = db.execute(
            "SELECT SUM(bytes_received), SUM(bytes_sent) FROM traffic_minute WHERE adapter_key=1 AND minute_epoch>=? AND minute_epoch<?",
            (first, last),
        ).fetchone()
    with closing(sqlite3.connect(applications)) as db:
        assert db.execute("PRAGMA user_version").fetchone()[0] == 1
        app_expected = db.execute(
            """SELECT SUM(rx), SUM(tx) FROM application_hour AS h JOIN application AS a ON a.id=h.application
               WHERE a.identity='fixture:app:1' AND h.mechanism='windows-etw' AND h.hour_s>=? AND h.hour_s<?""",
            (first, last),
        ).fetchone()

    for granularity in ("hour", "day", "week", "month", "year", "total"):
        row = json.loads(run(candidate, profile, "stats", *dates, "--granularity", granularity, "--json"))["statistics"]
        assert tuple(row["observed"][field] for field in ("received", "sent", "total")) == (*expected, sum(expected))
        assert sum(value["observed"]["total"] for value in row["intervals"] if value["observed"] is not None) == sum(expected)

    app = json.loads(run(candidate, profile, "stats", *dates, "--application", "fixture:app:1",
                         "--mechanism", "windows-etw", "--app-scope", "processTcpUdpPayload", "--json"))
    assert app["statistics"]["observed"]["total"] == sum(app_expected)
    assert app["statistics"]["coverage"]["quality"] == "partial"
    comparison = json.loads(run(candidate, profile, "compare", *dates, "--reference-from", "2026-11-28",
                                "--reference-to", "2026-12-01", "--full", "--json"))["comparison"]
    assert comparison["current"]["observed"]["total"] == sum(expected)
    forecast = json.loads(run(candidate, profile, "forecast", *dates, "--json"))["forecast"]
    assert forecast["estimatedEndVolume"] is None

    exports = {}
    for format_name in ("json", "csv", "html", "text"):
        destination = directory / f"analytics.{format_name}"
        options = ("report", *dates, "--format", format_name, "--output", str(destination))
        run(candidate, profile, *options)
        before = sha256(destination)
        run(candidate, profile, *options, expected=1)
        assert sha256(destination) == before
        exports[format_name] = destination.read_text(encoding="utf-8")
    assert json.loads(exports["json"])["statistics"]["observed"]["total"] == sum(expected)
    csv_total = next(row for row in csv.DictReader(io.StringIO(exports["csv"]))
                     if row["section"] == "Summary" and row["label"] == "Observed · total")
    assert int(csv_total["value"]) == sum(expected)
    html = TableRows()
    html.feed(exports["html"])
    assert not html.resources and "@media print" in exports["html"]
    assert any(row[:4] == ["Summary", "Observed · total", str(sum(expected)), "B"] for row in html.rows)
    assert f"Observed · total  {sum(expected)} B" in exports["text"]

    definition = directory / "new budget.json"
    definition.write_text(json.dumps({
        "name": "Synthetic RX qualification",
        "scope": {"kind": "interface", "identity": "synthetic-ethernet"},
        "direction": "received", "limit": 1, "unit": "bytes", "timeZoneId": "UTC",
        "cycle": {"kind": "fixed", "startDate": "2026-12-01", "endDateExclusive": "2030-01-01"},
        "thresholdPercents": [50, 100], "enabled": True,
    }), encoding="utf-8")
    budget_id = run(candidate, profile, "budget", "create", str(definition))
    with ThreadPoolExecutor(max_workers=4) as pool:
        list(pool.map(lambda _: run(candidate, profile, "budget", "evaluate", "--json"), range(4)))
    alerts = [a for a in json.loads(run(candidate, profile, "alerts", "--json"))["alerts"] if a["budgetId"] == budget_id]
    assert {(row["kind"], row["thresholdPercent"]) for row in alerts} == {("threshold", 50), ("threshold", 100), ("exceeded", None)}
    assert len(alerts) == 3
    saved = sha256(budgets)
    run(stable, profile, "--version")
    run(stable, profile, "db", "check")
    run(stable, profile, "apps", "database", "check")
    assert sha256(budgets) == saved

    backup = directory / "analytics backup"
    run(candidate, profile, "database", "backup-profile", str(backup))
    assert {file.name for file in backup.iterdir()} == {primary.name, applications.name, budgets.name}
    reopened = json.loads(run(candidate, backup, "stats", *dates, "--json"))
    assert reopened["statistics"]["observed"]["total"] == sum(expected)
    assert json.loads(run(candidate, backup, "alerts", "--json"))["alerts"]
    assert [sha256(primary), sha256(applications)] == original
    if os.name != "nt":
        assert budgets.stat().st_mode & 0o777 == 0o600
    unsupported = directory / "unsupported budgets"
    unsupported.mkdir()
    path = unsupported / "budgets.json"
    for document in ('{"version":2,"entries":[]}', '{"version":1,"entries":['):
        path.write_text(document, encoding="utf-8")
        run(candidate, unsupported, "budget", "create", str(definition), expected=1)
        assert path.read_text(encoding="utf-8") == document
    # Restoring the profile means reassembling independently consistent snapshots.
    restored = directory / "restored analytics"
    shutil.copytree(backup, restored)
    assert run(candidate, restored, "database", "check").endswith("OK")
    assert run(candidate, restored, "apps", "database", "check").endswith("OK")
    assert json.loads(run(candidate, restored, "alerts", "--json"))["alerts"]
    return {
        "received": expected[0], "sent": expected[1], "applicationBytes": sum(app_expected),
        "resolutions": 6, "exports": list(exports), "observedAlerts": len(alerts),
        "profileSourceHashesPreserved": True, "restoredProfile": True,
        "invalidBudgetFilesPreserved": True, "v016PreservedBudgetFile": True,
    }
