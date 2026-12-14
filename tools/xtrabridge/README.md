# XtraBridge

A small always-on helper for the owner's Windows PCs. Claude threads drop a request file into
`C:\XtraBridge\queue\in`, XtraBridge runs it with the logins already saved on that PC, and writes the
result to `C:\XtraBridge\queue\out`. Claude reads and writes those files with the approved-folder tools,
so no Claude Code permission prompt and no typed login is needed.

- No network port is opened. It only watches the queue folder.
- Logins stay DPAPI-encrypted in `%USERPROFILE%\.xtrapos-creds\<key>.cred.xml` (same files as the
  xtrapos-terminals windows). Only that Windows user on that PC can decrypt them. Never in Google Drive or git.
- `C:\XtraBridge` is readable only by that user, SYSTEM and Administrators.
- Every request (full SQL / command text), its start and its result are appended to `C:\XtraBridge\logs\audit-YYYY-MM.log`.
- It runs as the scheduled task `XtraBridge` under the signed-in user (hidden, at logon, re-checked every 5 minutes),
  because only that user can decrypt the saved logins. It stops while nobody is signed in.

## Install (any Windows PC)

Double-click `Install-XtraBridge.cmd`. It copies the scripts to `C:\XtraBridge\bin`, asks once for any SQL
login not saved yet, checks SSH (offers to add a key for this PC), checks the deploy clone and deploy key,
registers the task and pings every server through the queue. Run it again to update. `Uninstall-XtraBridge.cmd` removes the task.

Settings: `C:\XtraBridge\config.json` (`Targets`, `SshHost`, `SshKey`, `DeployRepo`, `RepoUrl`, `MaxParallel`).

## Request format

File name = request id (`[A-Za-z0-9_-]`, up to 80 chars) + `.json`, UTF-8:

```json
{ "job": "sql", "target": "central", "database": "XtraPOS_Central", "mode": "read",
  "sql": "SELECT TOP 5 * FROM Branches", "timeoutSec": 120, "requestedBy": "thread title" }
```

| job | fields | what it does |
|---|---|---|
| `sql` | `target` (central, shop1, shop2), optional `database`, `mode` read/write, `sql`, `noTransaction` | read: write keywords rejected, always rolled back. write: one transaction over all `GO` batches, committed only if all succeed (`noTransaction: true` for BACKUP and similar). |
| `ssh` | `command` | runs on the app server via `SshHost` (BatchMode, no password). |
| `backup-central` | | COPY_ONLY backup of XtraPOS_Central into the SQL default backup folder. |
| `deploy` | `dotnetFilter`, `webTests`, `skipTests`, `backupFirst`, optional `repo` | in the deploy clone: [central backup] then `scripts\pull-test-publish.ps1` then `deploy\app-site\Publish-AppSite.ps1 -Update`, then reads app.vellpos.com/release.json. One deploy at a time. |
| `ping` | | tests every SQL target and SSH. |

Results: `queue\out\<id>.txt` (output, written live for long jobs) and `queue\out\<id>.status.json`
(`state`: running, done, failed, rejected, interrupted). `queue\out\_heartbeat.json` is refreshed every 10 s
while the dispatcher runs. Results older than 14 days are removed; the audit log is kept.
