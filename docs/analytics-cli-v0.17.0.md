# Analytics CLI · 0.17.0 candidate

```text
octetledger stats --period week --granularity hour
octetledger stats --from 2026-01-01 --to 2026-04-01 --zone Europe/Paris --granularity week
octetledger stats --interface stored-id --sort sent --limit 20 --offset 20 --json
octetledger compare --period month --reference previous-year --full
octetledger compare --from 2026-05-29 --to 2026-06-29 --reference-from 2026-04-29 --reference-to 2026-05-29
octetledger forecast --period today --forecast-method weekly-profile --limit-bytes 5000000000
octetledger report --period year --include comparison,forecast,applications,budgets,alerts --format html --output traffic.html
```

`--period` accepts `today`, `week`, `month`, `year` and `all-time`. Custom dates require both endpoints and the end is exclusive. `--zone` accepts a system time zone ID. Resolutions are hour, day, week, month, year and total. Choose a coarser resolution when a request exceeds 10,000 intervals. Select either `--interface ID` or all of `--application ID --mechanism SOURCE --app-scope SCOPE`. Application identity, source and scope are available in the Applications view and the JSON application ranking. The application ranking uses whole UTC hours.

Formats are `text`, `json`, `csv` and `html`. The default is text. JSON uses schema version 1, camel-case property and enum names, ISO-8601 timestamps, a time zone ID, and exact integral byte values serialized as JSON numbers. Consumers that require exact values beyond JavaScript's safe integer range should use a decimal-aware JSON parser. CSV is UTF-8 with CRLF line endings, comma delimiters, a fixed `section,label,value,unit,quality` header, quoted fields and invariant numbers. HTML is standalone UTF-8 with print styling. Export to standard output or a new file with `--output`. Console messages and exit status distinguish invalid arguments (2), I/O failures (1), cancellation (130) and successful queries (0). Consult missing values and coverage even when a query succeeds.

Use Ctrl+C to cancel an analytics request. SQLite grouping checks for cancellation while the statement runs. Signed numeric comparison values remain numeric in CSV.

## Local budget configuration

```json
{
  "name": "Home plan",
  "scope": { "kind": "network" },
  "direction": "both",
  "limit": 500,
  "unit": "gb",
  "timeZoneId": "Europe/Paris",
  "cycle": { "kind": "billing", "startDate": "2026-01-31" },
  "thresholdPercents": [50, 75, 90, 100],
  "enabled": true
}
```

Create with `octetledger budget create budget.json` and keep the returned ID. To update, include that ID as the `id` field and run `budget update budget.json`. For interface budgets use scope kind `interface` and the stored interface identity. For an application also provide `mechanism` and `applicationScope`, such as `processTcpUdpPayload`. Fixed periods take `endDateExclusive`. Use `budget list --json` to retrieve definitions, `budget evaluate --json` to record alerts and inspect usage, `budget enable|disable|delete ID` to manage saved budgets, and `budget backup NEW_FILE` for a standalone backup. Use `alerts --json` to read recorded alert state and `alerts --evaluate` to refresh it.

The existing `budget set/status/remove` and positional `compare today yesterday` and `compare this-month last-month` commands remain available. The [architecture](architecture-v0.17.0.md) describes measurement, forecast, and coverage semantics.
