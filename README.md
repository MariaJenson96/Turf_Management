# Turf & Coaching Management Application

Blazor Web App (**Interactive Server**, .NET 8) + **EF Core 8** + **Microsoft SQL Server**, built from
*Blazor Turf Coaching Management Application – Requirements (Updated)*.

There is no internal Web API: Razor components call server-side C# services, and those services use EF Core directly
(through `IDbContextFactory`, one short-lived context per operation). The connection string stays on the server.

## Top-level navigation (single level, no submenus)

Dashboard · Financial Management · Students · Student Fees · Coaches · Attendance · Revenue Allocation · Reports ·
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
dotnet user-secrets set "SeedOwner:Password" "<choose a strong password>"
```

```bash
dotnet ef database update
```

```bash
dotnet run
```

In Development, migrations are applied automatically on startup (`Database:ApplyMigrationsOnStartup`). The first
start creates the roles and, if there are no users yet, the owner account `SeedOwner:Email` (`owner@turf.local` in
Development). If `SeedOwner:Password` is not set, a random password is generated and written to the log once.
Public self-registration is disabled; the Owner creates staff accounts under **Settings → Users**.

Production: set `ConnectionStrings__DefaultConnection`, `SeedOwner__Email`, `SeedOwner__Password` and provider
secrets as environment variables. Apply migrations as a deployment step (`dotnet ef database update`, or generate a
script with `dotnet ef migrations script --idempotent`). Never commit credentials.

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

## Key design rules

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
| Coach salary | `CompensationType` (Revenue share / Fixed / Hybrid) and base salary are stored separately; accrued allocation is **not** a payout. Draft → Approved (Owner/Admin) → Paid; marking paid can post an expense in the grid. |
| Fee model | Fee plans with Monthly / Quarterly / Half-yearly / Yearly / One-time billing; per-student override; invoices generated per period. Partial payments, credits (overpayment) and adjustments are supported. |
| Notification timing | Sent after a configurable delay (default 30 min) by a background worker, so a quick correction cancels the message. |
| Recipient | Per-student choice (Student / Guardian / Both); **minors are always redirected to the guardian**. |
| Channel | Per-student Email and/or WhatsApp. WhatsApp needs a recorded opt-in and uses an approved template; email is sent unless the address has opted out. Automation is **off** until enabled in Notifications. |
| Turf / Pool fields | Configurable per category in Settings → Categories (seeded: Time Slot, Hours, Booked By; Session Type, No. of Persons, Lane). |
| Menu | The six required views, plus Student Fees (§7 asks for a separate view), Reports, Notifications and Settings, all at the top level. |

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
