# Turf & Coaching Management Application

Blazor Web App (**Interactive Server**, .NET 8) + **EF Core 8** + **Microsoft SQL Server**, built from
*Blazor Turf Coaching Management Application – Requirements (Updated)*.

There is no internal Web API: Razor components call server-side C# services, and those services use EF Core directly
(through `IDbContextFactory`, one short-lived context per operation). The connection string stays on the server.

## Top-level navigation (single level, no submenus)

Dashboard · Bank Reconciliation · Students · Student Fees · Coaches · Attendance · Revenue Allocation · Reports ·
Notifications · Settings. Users see only the items their role allows.

## Getting started

Prerequisites: .NET 8 SDK and SQL Server (LocalDB, Express, Developer or a container).

```bash
dotnet tool restore
```

```bash
cd src/TurfCoaching.Web
dotnet user-secrets set "ConnectionStrings:DefaultConnection" "Server=localhost;Database=TurfCoaching;Trusted_Connection=True;TrustServerCertificate=True"
```

```bash
dotnet user-secrets set "Jwt:Key" "<random string, at least 32 characters>"
```

```bash
dotnet ef database update
```

```bash
dotnet run
```

**The database is created and updated automatically at every start-up** (all environments): if the database or its
tables do not exist they are created, and only the migrations a database is missing are applied, so existing data is
kept. The log shows "Applying N database migration(s)…" or "Database schema is up to date." If SQL Server is still
starting (e.g. after a reboot) the app retries for about a minute. The SQL login needs permission to create the
database and tables (`dbcreator` / `db_owner`). To manage the schema yourself instead, set
`Database:ApplyMigrationsOnStartup` to `false` and run `dotnet ef database update`.

**Business time zone**: "today" (Dashboard, defaults on every form) and all displayed times use `App:TimeZone`
(default `Asia/Kolkata`), so the app behaves the same on a server set to UTC. Student, coach, invoice and receipt
codes stay sequential: SQL Server's identity cache is switched off by a migration (skipped silently when the login
lacks permission).

In Development, if `Jwt:Key` is not set a temporary key is generated (everyone is signed out when the app restarts).

### First login

When the `Users` table is empty, the first start creates one Owner account:

| User name | Password |
|---|---|
| `admin` | `Admin@123` |

You must change this password at the first login; no page opens until you do. Then create staff accounts under
**Settings → Users**. Public self-registration is disabled.

Production: set `ConnectionStrings__DefaultConnection`, `Jwt__Key` and provider secrets as environment variables
(the app refuses to start without `Jwt__Key`). The first start creates the database; log in as `admin` straight away
and change the password. If your DBA prefers to apply schema changes, generate a script with
`dotnet ef migrations script --idempotent` and set `Database:ApplyMigrationsOnStartup` to `false`. Never commit
credentials.

## Authentication & authorization (JWT)

* **Users table**: logins are stored in `dbo.Users` (user name, full name, role, active flag, lockout, security
  stamp). Login checks the user name and password against this table only. Passwords are stored as salted
  PBKDF2 hashes (`PasswordHash`), never in plain text, and hashes are masked in the audit log.
* **JWT**: after a successful login the server issues a signed JWT (HMAC-SHA256, 8-hour expiry) holding the user id,
  name, role and security stamp. The browser keeps it in an `HttpOnly`, `SameSite=Strict` cookie (`turf_auth`), so
  page scripts cannot read it. The JWT bearer handler validates the signature, issuer, audience and expiry on every
  request; an `Authorization: Bearer` header is accepted too.
* **Revocation**: every request re-checks that the user still exists, is active and has the same security stamp. A
  password change, password reset, role change or deactivation therefore ends the user's existing sessions. Open
  Blazor connections are re-checked every 5 minutes.
* **Protection**: 5 failed attempts lock the account for 15 minutes. A password needs at least 8 characters with
  upper case, lower case, a digit and a symbol. Return URLs are restricted to local paths.
* **Authorization**: role policies (below) are enforced on pages and again inside the services. Every policy also
  requires that any forced password change has been completed.
* Settings (`Jwt` section): `Issuer`, `Audience`, `ExpiryHours`, `MaxFailedAttempts`, `LockoutMinutes`; `Key` must
  come from user-secrets or the environment.

### Migrations

```bash
dotnet ef migrations add <Name> -p src/TurfCoaching.Web -o Data/Migrations
```

Seed data is limited to lookup and configuration values: categories (Coach, Turf, Swimming Pool), their detail
fields, activities, the confirmed 34%/6% allocation rule and default notification templates.

### Backup / restore (SQL Server)

```sql
BACKUP DATABASE TurfCoaching TO DISK = N'/var/opt/mssql/backup/TurfCoaching.bak' WITH COMPRESSION, CHECKSUM;
RESTORE DATABASE TurfCoaching FROM DISK = N'/var/opt/mssql/backup/TurfCoaching.bak' WITH REPLACE;
```

Schedule a nightly full backup plus log backups (FULL recovery model), and test a restore regularly.

## Tests

```bash
dotnet test
```

Unit tests (money, INR formatting, allocation split, fee status, billing periods, notification targeting,
validation) always run. Integration tests exercise the real services against SQL Server; they are skipped unless
`TURF_TEST_SQL` is set to a connection string **without** a database name. A temporary database is created,
migrated and dropped for each run:

```bash
TURF_TEST_SQL="Server=localhost,1433;User Id=sa;Password=<pwd>;TrustServerCertificate=True" dotnet test
```

## Solution layout

| Area | Contents |
|---|---|
| `Components/Pages` | Dashboard, FinancialManagement, Students, StudentFees, Coaches, Attendance, RevenueAllocation, Reports, Notifications, Settings |
| `Components/Shared` | SummaryCards, FinancialGrid (with its inline editor), SearchableSelect, MoneyInput, GrandTotalFooter, StatusBadge, AlertBar, AppComponentBase |
| `Services` | Student, Coach, FinancialEntry, Fee, Allocation, Attendance, Notification (+ processor/worker), Report, Lookup, UserAdmin |
| `Data` | ApplicationDbContext (audit, concurrency, decimal(18,2)), Fluent configurations, migrations, seed |
| `Domain` | Entities, enums, business rules (`Money`, `AllocationCalculator`, `FeeRules`, `ContactRules`) |
| `Infrastructure` | Roles/policies, current user, DbContext factory, email (SMTP) and WhatsApp Business Platform (Cloud API) adapters |

## Dashboard grid

Columns: Date | Details | **Income** (GP Pay, Cash) | **Expense** (GP Pay, Cash) | Total Amount. Type the amount under
Income or under Expense; the side used decides the entry type (an entry cannot have amounts on both sides — the
other side is disabled while one side has an amount). The footer shows the four column totals and the net
(Income − Expense).

## Bank Reconciliation

Top-level view that compares the income recorded in the app with the deposits on the bank statement.

* **Flow assumed**: GP Pay income is credited to the business bank account directly (UPI) and the day's cash is
  deposited into the same account, so for a reconciled day *bank deposits = app income (GP Pay + Cash)*.
* **Upload**: the owner exports the bank e-statement as PDF and uploads it (max 10 MB). The parser reads
  Date | Particulars | Withdrawals | Deposits | Balance statements (e.g. Tamilnad Mercantile Bank), decides
  deposit vs withdrawal from the running balance, and classifies rows as UPI / cash deposit / IMPS / NEFT / charges.
  Only the parsed rows are stored, **not the PDF**; account numbers (also inside file names) are masked to the last
  four digits. The same file cannot be uploaded twice and rows from overlapping statements are not double counted.
* **Compare**: choose a range and group by Day, Month or Year (presets: Today, This month, This year, Latest
  statement). Each row shows app GP Pay / Cash / Total against bank UPI / Cash deposit / Other / Total, the
  difference and a status: ✓ Tally, ✗ Not tally (amounts in **red**), Partial (some income days have no statement)
  or No statement. Year → month → day drill-down by clicking a row.
* **Day detail**: app income entries next to bank credits; GP Pay entries are matched to UPI credits of the same
  amount (✓). Credits that are not income (e.g. the owner's own transfers) can be excluded with a reason.
* Access: view = Owner, Admin, Finance, Front desk; upload / exclude / delete = Owner, Admin, Finance.

## Key design rules

* **Required fields**: every data-entry form must be filled completely before it saves (marked `*`): the Dashboard
  row (date, category, GP Pay or Cash amount, the student for Coach, and every active detail field such as
  Start/Stop/Persons), Student and Coach forms, Student Fees payment (reference and remarks) and manual invoice,
  new attendance session, settlement payout reference, and the Settings forms. The rules are enforced in the
  server-side services, not only in the browser. Optional by design: a fee plan's "Valid to" (blank = no end date)
  and the per-student remarks on the attendance sheet.

* **Amount fields**: accept numbers only (letters and symbols are blocked as you type or paste), at most two
  decimals, and are shown in Indian format (`1,50,000.00`); the server re-validates every amount.

* **Money**: `decimal` everywhere, `decimal(18,2)` columns, en-IN display (`₹1,50,000.00`). Percentage shares are
  rounded half away from zero to 2 dp, and the business remainder is calculated by subtraction, so the
  coach + admin + business amounts always add up exactly to the fee.
* **No double counting**: the grid's totals come only from `PaymentTransaction` rows. A student fee receipt creates
  exactly one financial entry (Coach / Income), with a unique link between the two. Nested detail rows are
  informational and never added to totals.
* **Corrections**: posted receipts, payouts and reversed entries are locked. They are corrected with offsetting
  **reversal** entries, never deleted. Manual entries are soft-deleted and audited.
* **Concurrency**: version tokens on financial entries, invoices, receipts, attendance and settlements. Fee
  posting and settlement generation run in serializable transactions.
* **Audit**: every change to a domain entity is written to `AuditLogs` (user, time, before/after values), and
  records carry created/modified metadata.
* **History**: students and coaches with history cannot be hard-deleted; set them Inactive or Left instead.

## Open business decisions: defaults implemented (all configurable)

| Question (§17) | Implemented default |
|---|---|
| Coach / admin % | 34% / 6% of fees **actually collected** (effective-dated rule; snapshotted on each allocation line). Settings → Allocation rules adds future rules. Percentages are never shown in the allocation view. |
| Multiple coaches | The coach share goes to the student's **primary coach effective on the payment date** (assignment history is kept automatically when the coach changes). Unassigned accruals can be re-attributed before settlement. |
| Coach salary | Coaches are on a fixed monthly salary (required on the coach form). Revenue allocation still accrues a 34% coach share from collected fees as in the original requirement — **to confirm** whether that share should continue now that coaches are salaried. Accrued allocation is **not** a payout: Draft → Approved (Owner/Admin) → Paid. |
| Fee model | Fee plans with Monthly / Quarterly / Half-yearly / Yearly / One-time billing; every student must have a fee plan; invoices generated per period. Partial payments, credits (overpayment) and adjustments are supported. |
| Notification timing | Sent after a configurable delay (default 30 min) by a background worker, so a quick correction cancels the message. |
| Recipient | The student's own email address (required on the student form). The guardian fields were removed from the form; existing guardian settings are kept. |
| Channel | New students get email absence notices by default. WhatsApp needs a recorded opt-in and an approved template; email is sent unless the address has opted out. Automation is **off** until enabled in Notifications. |
| Turf / Pool fields | Configurable per category in Settings → Categories; the Dashboard entry row shows each category's active fields inline. Active by default — Turf and Swimming Pool: Time Slot (Start–Stop, 12-hour AM/PM) and No. of Persons (whole number). Hours, Booked By, Session Type and Lane are seeded inactive. Coach shows the student picker. |
| Menu | Dashboard (summary cards + the single financial grid, opens on today), Bank Reconciliation, Students, Student Fees, Coaches, Attendance, Revenue Allocation, Reports, Notifications and Settings, all at the top level. Entries are made on the Dashboard. |

## Roles

| Role | Access |
|---|---|
| Owner | Everything, including settings, users and allocation rules |
| Admin | Finance, students, coaches, fees, attendance, allocation, payout approval, notification settings |
| Finance | Finance edits, fees, allocation views (no payout approval) |
| FrontDesk | Students, fee collection, attendance, finance view |
| Coach | Attendance, student and coach lists (no salary or allocation data) |

## Notification providers

`Notifications:EmailProvider` = `Smtp` | `Log`, and `Notifications:WhatsAppProvider` = `CloudApi` | `Log`.
`Log` providers write to the application log and record the message as Sent, for development. Supply
`Notifications__Smtp__Password` and `Notifications__WhatsApp__AccessToken` as secrets.
