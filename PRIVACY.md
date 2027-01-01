# Privacy Policy

**OctetLedger** is an offline-first network traffic monitor for Windows, Linux, and macOS.

## Data Collection and Storage

- **Offline storage**: Network statistics and application history remain in the local data directory. OctetLedger has no telemetry, crash reporting, or analytics transfer.
- **Interface monitoring**: The database records interface metadata, timestamps and received and sent byte counts.
- **Application monitoring (opt-in)**: The `apps monitor` command records observed byte totals, measurement coverage and application identity in `octetledger-apps.db`. Identity can include process name and executable path. The history contains no process command lines, addresses, ports, DNS requests, visited URLs or packet contents.
- **Local protection and backup**: On Unix, new application databases and standalone application snapshots are created with owner-only file permissions. Windows files inherit the data or backup directory's access controls. Keep both `octetledger.db` (OLDG v7) and `octetledger-apps.db` (OLAP v1, when present) when backing up or restoring a complete profile. Profile backups contain independent SQLite snapshots and remain in the chosen local directory. The interface collector's automatic backups cover the main database.
- **Local Dashboard**: The optional web dashboard (`octetledger dashboard`) binds strictly to `127.0.0.1` (loopback) and never accepts remote network connections.
- **Analytics and budgets (0.17.0)**: Statistics and forecasts use stored data locally. `budgets.json` holds definitions, scope identifiers and alert state. Alert checks run on demand. The loopback dashboard requires the current launch session key and the same browser origin for changes. Reports are generated locally and can contain application names, usage history and budget details. Profile backups include the budget file when present.
- **Updates**: Release checks and user-requested package downloads use GitHub. These requests contain no traffic history.

## Contact and Source Code

The complete source code is public and auditable under the MIT license:
<https://github.com/Roman-Cuisset/octet-ledger>
