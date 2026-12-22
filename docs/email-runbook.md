# Email runbook

Operating notes for the email platform: how addresses get into the database, and what to do
before and while campaigns send. Measurement queries are in [email-metrics.md](email-metrics.md).

## Where addresses come from

The API never asks users for an email address. It copies the one Auth0 holds:

- **Live sync.** The Auth0 post-login Action in [`docs/auth0/add-email-claims.js`](auth0/add-email-claims.js)
  adds `https://3dprintlog.com/email` and `https://3dprintlog.com/email_verified` to the API
  access token. On each authenticated request the claims transformer copies them onto
  `Users.Email` / `Users.EmailVerified` when they differ from what it last wrote for that user,
  and writes only when something changed (`EmailUpdatedAt` records the last real change). A
  token issued before the one that last wrote (another device, say) never overwrites it.
- **Backfill.** Users who have not signed in since the Action was deployed carry no address
  until they do. The offline backfill below fills them from an Auth0 export.

A token without the claim is treated as unknown and never blanks a stored address.

### Deploying the Auth0 Action (one time)

1. Auth0 dashboard > Actions > Library > Create Action > Build from scratch: Login / Post Login,
   Node 22 (or newest).
2. Paste `docs/auth0/add-email-claims.js`, Deploy.
3. Actions > Triggers > post-login (older dashboards: Flows > Login): drag the Action between
   Start and Complete, Apply. Safe before this API ships: unknown claims are ignored.
4. Sign in to the site, then call `GET /api/Users/me/email`: it should return your address.

## Backfilling email addresses

Run this once after deploying the Action, and again before each monthly recap until most
active users have signed in since. It is idempotent: re-running changes only rows whose Auth0
data changed.

1. **Export from Auth0.** Create a Management API token with `read:users` (dashboard >
   Applications > APIs > Auth0 Management API > API Explorer), then:

   ```powershell
   ./scripts/auth0-export-users.ps1 -Domain <tenant>.auth0.com -Token $token -OutFile $HOME/auth0-users.json.gz
   ```

   The file holds every user's address. Keep it outside the repository.

2. **Dry run.** Nothing is written; the counts show what would change.

   ```powershell
   dotnet run --project PrintLogApi.Tools -c Release -- email-backfill `
     --file $HOME/auth0-users.json.gz --connection "<production connection string>" --dry-run
   ```

3. **Check the counts.**
   - `Read`: Auth0 accounts in the export.
   - `Matched`: those that are 3D Print Log users. Close to the `Users` row count.
   - `Unmatched`: Auth0 accounts that never reached the API (abandoned signups). Expected, not an error.
   - `Updated`: rows that change. On the first run, roughly `Matched`; later, small.
   - `Verified` / `Unverified`: only verified addresses receive email.

4. **Real run.** The same command without `--dry-run`. Re-running it should report `Updated 0`.

5. **Delete the export file.**

The backfill also fills `Users.CreatedDate` from Auth0's `created_at` where the API has no
signup date. It never overwrites one the API recorded.

## Configuration

Everything lives in the `Email` section. On App Service, set it as application settings with
double underscores, for example `Email__Enabled` or `Email__Campaigns__monthly_recap__Enabled`.
Campaign keys use underscores where the campaign name has a hyphen: App Service on Linux
rejects a setting name containing `-`, and the app refuses to start on a hyphenated key.
Arrays take an index: `Email__AllowListUserIds__0`. Every key and its default is in
`EmailOptions.cs`; the ones you will touch:

| Setting | Use |
|---|---|
| `Email__Enabled` | Master switch. `false` stops all sending within one dispatch tick (2 min). |
| `Email__DryRun` | Render and record everything, send nothing. |
| `Email__AllowListUserIds__N` | When any are set, only these users receive mail; everyone else waits. |
| `Email__DailyCap` | Maximum sends per UTC day. Empty means unlimited. |
| `Email__Campaigns__<key>__Enabled` | Per-campaign switch: `onboarding`, `printer_silent`, `monthly_recap`. These default off. `device_paired` (the security notice, api#287) defaults **on**; set it to `false` only to stop it. |
| `Email__Onboarding__StartDate` | Only users who sign up on or after this instant get onboarding. |
| `Email__Notice__Required` | Leave `true`: only users who have seen the in-app notice get engagement mail. |

With `Enabled` and `DryRun` both `false` (the default), the workers run but do nothing. The
app refuses to start when either is on and a required key (`PostalAddress`, `FromAddress`,
`WebBaseUrl`, `ApiBaseUrl`, `UnsubscribeSigningKeys`, `SuppressionPeppers`) is missing. The
`Ses` credentials are not checked at startup; a wrong key shows up as `Email_Failed` events on
the first real send, so confirm one send after changing them.

**Do not scale the App Service plan out while email is enabled.** The daily cap, the send rate
and one-email-per-user-per-tick are enforced per process. Two instances would not send the same
row twice, but they would send at double the rate and could exceed the cap. Keep **Always On**
enabled: the workers only run while the process is alive.

## Dry run

1. Set `Email__DryRun=true` and enable every campaign you want to measure.
2. Let it run for about a week. Rows end as `Skipped` with `SkipReason = 'dry-run'`, and the
   `Email_DryRun` event shows the real volume per campaign.
3. Check volumes:

   ```sql
   SELECT Campaign, CAST(CreatedAt AS date) AS Day, COUNT(*) AS Rows
   FROM EmailOutbox WHERE SkipReason = 'dry-run'
   GROUP BY Campaign, CAST(CreatedAt AS date) ORDER BY Day, Campaign;
   ```

4. **Before going live, delete the dry-run rows.** They hold the `(UserId, Campaign,
   PeriodKey)` key, so leaving them would stop those periods from ever being sent, and their
   exposure would pollute the holdout metrics:

   ```sql
   DELETE FROM EmailOutbox WHERE SkipReason = 'dry-run';
   ```

   Then set `Email__DryRun=false`.

## Going live

1. Confirm every image an email can reference is live on the UI. The images are permanent files
   under `www.3dprintlog.com/assets/email/v1/`, generated in the UI repo (see its AGENTS.md,
   "Email assets"), so this repo's CI never sees them:

   ```bash
   EMAIL_ASSET_SMOKE=1 dotnet test --project PrintLogApi.IntegrationTests -- --filter-class "*EmailAssetSmokeTests"
   ```

   Re-run it after adding an achievement family: the UI must regenerate and deploy its badge
   images before a recap can show the new badge.
2. `Email__Enabled=true` with `Email__AllowListUserIds__0=<your user id>`. Look up your id with
   `SELECT Id FROM Users WHERE Email = '<your address>'`.
3. Check a real email in Gmail (web, iOS and Android), Apple Mail, Outlook for Mac, new Outlook
   and classic Outlook for Windows, each in light mode, dark mode and with images blocked:
   layout, links, footer address. Only a real send shows how Gmail and classic Outlook recolor
   for dark mode. Seed accounts work; so does a free trial of Litmus or Email on Acid. To check
   layout before a send, `EMAIL_PREVIEW=1` writes every template to `artifacts/email-preview/`
   with images loaded from a local UI dev server.
4. In Gmail, "Show original": SPF, DKIM and DMARC all `PASS`, and the DKIM signature's `h=`
   list includes `List-Unsubscribe` and `List-Unsubscribe-Post`. Without those two in `h=`,
   Gmail ignores one-click unsubscribe.
5. Press Gmail's own "Unsubscribe" link next to the sender. The category should switch off in
   Settings > Email.
6. Remove the allow-list entries. Enable `onboarding` first (new signups only), then
   `printer-silent`, then `monthly-recap`.

### Monthly recap ramp

The first recap is the largest single send. Ramp the daily cap over the first days of the
month: `500`, then `1000`, `2500`, `5000`. Rows over the cap wait for the next UTC day; a
recap row expires five days after its send time, so the ramp must finish by the 5th.

**Re-run the Auth0 backfill (above) a few days before each recap** until nearly every active
user has signed in since the Auth0 Action was deployed. A user without a verified address is
skipped as `unverified`.

## Watching reputation

The numbers SES enforces are the CloudWatch alarms on `Reputation.ComplaintRate` and
`Reputation.BounceRate`, which page the alert subscription. SES pauses sending at its own
thresholds. The dispatcher then logs `Email_SendingPaused`, puts the row back untouched and
ends the tick; it tries again every tick, so the event repeats every 2 minutes until AWS
resumes the account. Set `Email__Enabled=false` to quiet it while you deal with AWS.

To find which campaign is behind a rise, compare complaints with sends per campaign over the
last 7 days. Complaints are recorded as suppressions keyed by the same address hash the outbox
records in `SentTo`:

```sql
WITH sent AS (
    SELECT Campaign, SentTo FROM EmailOutbox
    WHERE Status = 2 AND SentAt >= DATEADD(day, -7, SYSDATETIMEOFFSET())
)
SELECT s.Campaign,
       COUNT(*) AS Sent,
       COUNT(c.Id) AS Complaints,
       CAST(100.0 * COUNT(c.Id) / COUNT(*) AS decimal(6, 3)) AS ComplaintPercent
FROM sent s
LEFT JOIN EmailSuppressions c
       ON c.EmailHash = s.SentTo AND c.Reason = 2
      AND c.CreatedAt >= DATEADD(day, -7, SYSDATETIMEOFFSET())
GROUP BY s.Campaign;
```

Anything above 0.1% for a campaign is worth pausing it (`Email__Campaigns__<name>__Enabled=false`)
while you look at its content and audience. This is a leading indicator, not the rate SES
computes.

## Rotating keys

- **SES access key.** Create a second key for the IAM user in the infra repo, set
  `Email__Ses__AccessKeyId` / `Email__Ses__SecretAccessKey` to it, restart, confirm a send,
  then delete the old key. There is no overlap problem: the client is created per process.
- **Unsubscribe signing keys.** Prepend a new base64 key (32+ bytes) to
  `Email__UnsubscribeSigningKeys` and keep the old one second. New links are signed with the
  first; links already in inboxes still verify against the second. Remove the old key after
  at least 60 days (the manage-link lifetime). Unsubscribe links in old emails signed only by a
  removed key stop working, so keep it longer if in doubt.
- **Suppression peppers.** Never rotate in place. Prepending a new pepper is supported (all are
  checked on lookup), but removing one forgets every suppression hashed with it.

## Pausing everything

Set `Email__Enabled=false`. Pending rows stay pending and resume when it is turned back on,
unless they pass their expiry first (they then end as `Skipped(expired)`).

## Year recap

Year recap ("Sliced") snapshots are written by `YearRecapJob`, not by the email pipeline, but the
year-recap email reads them, so they are run from here.

**Turning it on.** Set `YearRecap__Enabled=true` in App Service (it ships `false`). The same
switch turns on the recap endpoints, which answer 404 while it is off. `YearRecap__Year` is the
year computed (default 2026). The first run starts fifteen minutes after the app starts, unless a
run already completed that UTC day. Later runs happen daily at `YearRecap__RunHourUtc` (default
9). Each run computes users least recently computed first, in batches of `YearRecap__BatchSize`
(200), pausing `YearRecap__PerUserDelay` (100 ms) after each user and `YearRecap__BatchDelay`
(5 s) after each batch. A run stops after `YearRecap__MaxRunDuration` (30 min) and the next one
starts `YearRecap__ResumeAfter` (1 h) later. A user's snapshot becomes final three days after
their local year ends, and later runs leave it alone. The job stops once the community row is
final: after a complete run with no failures on or after Jan 4 12:00 UTC of the next year.

**Checking a run.** Application Insights logs `Year recap run wrote {Count} users ({Failed} failed,
complete: {Complete}) for {Year}` at the end of each run. A failed user is logged as `Year recap
failed for user {UserId}`; their row is kept and the run carries on. A run with more than 50 (or
5%) failures logs `had {Failed} failures; removing no rows` and deletes nothing. A run cut short
logs `stopped after {Duration}`. A user with no prints left loses their row, unless they had
published it: then it is withdrawn (`IsWithdrawn`, hidden everywhere) and comes back if they print
again.

**Totals for the video.** The community row holds the platform totals and the persona
distribution:

```sql
SELECT StatsJson, EligibleUsers, ComputedAt, IsFinal FROM YearRecapCommunities WHERE Year = 2026;
```

**Persona check after the first run** (spec §6). If any persona other than `maker` holds more
than 40% of non-light users, raise that rule's threshold in `PersonaRules` and ship a patch
release:

```sql
SELECT PersonaKey, COUNT(*) FROM YearRecaps WHERE Year = 2026 GROUP BY PersonaKey;
-- Non-light users only (light = 1 to 4 prints):
SELECT PersonaKey, COUNT(*) FROM YearRecaps
WHERE Year = 2026 AND JSON_VALUE(StatsJson, '$.isLight') = 'false'
GROUP BY PersonaKey;
```

### The year-recap email

`year-recap` sends once per user with a recap row, period key `2026`, on
`Email__Campaigns__year_recap__SendDate` (default 2026-12-15) at `LocalSendHour` (09:00) in each
user's zone. Every zone's send falls within about 26 hours. A queued row lives five days, then
expires. It is switched by `Email__Campaigns__year_recap__Enabled`.

> **Warning: the `2026` send happens once per user.** Don't test it by moving `SendDate` to
> today, turning the campaign on with `AllowListUserIds` set, or turning on `DryRun` during the
> send window. Each of these queues every user's `2026` row. With an allow-list, everyone else's
> row waits and then expires after five days. With dry run, every row ends `Skipped(dry-run)`.
> Either way those users never get the year recap, because the key is spent. Use a test send.

**Test send (any day, as often as needed).** Test sends are their own campaign,
`year-recap-test`. They never queue a `2026` row, never count toward or wait for the frequency
cap, and skip the holdout.

1. Make sure the recipient has a recap row (`SELECT * FROM YearRecaps WHERE UserId = <id> AND
   Year = 2026`); opening `/year/2026` once creates it.
2. Set these App Service settings:

   | Setting | Value |
   |---|---|
   | `Email__Campaigns__year_recap__TestSend__UserIds__0` | `<your user id>` |
   | `Email__Campaigns__year_recap__TestSend__Variant` | `Standard`, `Light` or `Quiet`; leave it unset for the variant the user would really get |
   | `Email__Campaigns__year_recap__TestSend__Enabled` | `true` |

   Email itself must be on (`Email__Enabled=true`, not dry run).
3. Within one evaluator tick (15 minutes), the email is queued as `2026-test-<variant>-<utc
   yyyyMMddHHmm>` and sent by the next dispatch.
4. To see another variant, change `TestSend__Variant`. The same variant is not queued again within
   an hour while test sends stay on.
5. When done, set `TestSend__Enabled=false`, or test emails keep coming hourly.

**Daily cap, before the send date.** Every recap counts against `Email__DailyCap` (per UTC day,
shared with the other campaigns). Compare:

```sql
SELECT COUNT(*) FROM YearRecaps WHERE Year = 2026 AND IsWithdrawn = 0;
```

If that count is above `DailyCap` (or close to it, with monthly recaps and printer alerts on the
same days), raise the cap for Dec 15 and 16. Rows the cap holds back wait for the next UTC day,
and any still unsent five days after their send time expire, so those users miss the email.
