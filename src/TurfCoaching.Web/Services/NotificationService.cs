using Microsoft.EntityFrameworkCore;
using TurfCoaching.Web.Data;
using TurfCoaching.Web.Domain.Entities;
using TurfCoaching.Web.Domain.Enums;
using TurfCoaching.Web.Domain.Rules;
using TurfCoaching.Web.Infrastructure;
using TurfCoaching.Web.Infrastructure.Notifications;

namespace TurfCoaching.Web.Services;

public record NotificationRow(int Id, DateTime CreatedAtUtc, DateOnly SessionDate, string StudentName, NotificationChannel Channel,
    NotificationRecipient RecipientType, string? Recipient, NotificationStatus Status, int AttemptCount, DateTime? SentAtUtc,
    DateTime? NextAttemptAtUtc, string? ProviderReference, string? LastError);

public class NotificationFilter
{
    public DateOnly? From { get; set; }
    public DateOnly? To { get; set; }
    public NotificationStatus? Status { get; set; }
    public NotificationChannel? Channel { get; set; }
    public string? Search { get; set; }
}

/// <summary>
/// Consent-aware absence notifications. Rules (documented defaults for the open business decisions):
/// • Only an explicit Absent mark queues a message – never Unmarked, Late or Excused.
/// • Recipient follows the student's preference; for minors (&lt; 18) "Student" is redirected to the guardian.
/// • WhatsApp requires a stored opt-in for that number; email is sent unless the address has opted out.
/// • Messages are sent after the configured delay so quick corrections cancel them; one message per absence/channel/recipient.
/// </summary>
public class NotificationService(IAppDbContextFactory dbFactory, ICurrentUser currentUser, TimeProvider clock)
{
    internal async Task QueueAbsenceAsync(ApplicationDbContext db, int attendanceId)
    {
        var settings = await db.NotificationSettings.AsNoTracking().OrderBy(x => x.Id).FirstAsync();
        var a = await db.StudentAttendances.Include(x => x.Student).ThenInclude(s => s!.Consents)
            .Include(x => x.Session).FirstAsync(x => x.Id == attendanceId);
        if (a.Status != AttendanceStatus.Absent) return;
        var now = clock.GetUtcNow().UtcDateTime;
        var existing = await db.NotificationLogs.Where(n => n.StudentAttendanceId == attendanceId).ToListAsync();

        foreach (var target in ResolveTargets(a.Student!, a.Session!.SessionDate))
        {
            var log = existing.FirstOrDefault(n => n.Channel == target.Channel && n.RecipientType == target.RecipientType);
            if (log is { Status: NotificationStatus.Sent or NotificationStatus.Pending }) continue; // no duplicates
            if (log is null)
            {
                log = new NotificationLog
                {
                    StudentAttendanceId = attendanceId, StudentId = a.StudentId, Channel = target.Channel,
                    RecipientType = target.RecipientType, CreatedAtUtc = now
                };
                db.NotificationLogs.Add(log);
            }
            log.Recipient = target.Address;
            log.AttemptCount = 0;
            log.LastError = null;
            log.ScheduledAtUtc = now.AddMinutes(settings.SendDelayMinutes);
            log.NextAttemptAtUtc = log.ScheduledAtUtc;
            var suppress = !settings.AutomationEnabled ? "Automation is disabled."
                : target.SuppressReason;
            if (suppress is not null)
            {
                log.Status = NotificationStatus.Suppressed;
                log.LastError = suppress;
                log.NextAttemptAtUtc = null;
            }
            else log.Status = NotificationStatus.Pending;
        }
    }

    internal async Task CancelForAttendanceAsync(ApplicationDbContext db, int attendanceId, string reason)
    {
        var pending = await db.NotificationLogs.Where(n => n.StudentAttendanceId == attendanceId && n.Status == NotificationStatus.Pending).ToListAsync();
        foreach (var n in pending)
        {
            n.Status = NotificationStatus.Cancelled;
            n.LastError = reason;
            n.NextAttemptAtUtc = null;
        }
    }

    public record Target(NotificationChannel Channel, NotificationRecipient RecipientType, string? Address, string? SuppressReason);

    public static List<Target> ResolveTargets(Student s, DateOnly onDate)
    {
        var targets = new List<Target>();
        if (s.ChannelPreference == ChannelPreference.None)
        {
            targets.Add(new Target(NotificationChannel.Email, NotificationRecipient.Student, s.Email, "Student has no notification channel selected."));
            return targets;
        }
        var recipient = s.NotificationRecipient;
        var isMinor = s.AgeOn(onDate) is < 18;
        if (isMinor && recipient == NotificationRecipient.Student) recipient = NotificationRecipient.Guardian;

        var who = recipient switch
        {
            NotificationRecipient.Both => new[] { NotificationRecipient.Student, NotificationRecipient.Guardian },
            var r => new[] { r }
        };
        foreach (var w in who)
        {
            if (s.ChannelPreference.HasFlag(ChannelPreference.Email))
            {
                var email = w == NotificationRecipient.Guardian ? s.GuardianEmail : s.Email;
                string? reason = string.IsNullOrWhiteSpace(email) ? $"No {w.ToString().ToLower()} email on file."
                    : s.Consents.Any(c => c.Channel == NotificationChannel.Email && c.ContactValue.Equals(email, StringComparison.OrdinalIgnoreCase) && !c.IsOptedIn)
                        ? "Email address has opted out." : null;
                targets.Add(new Target(NotificationChannel.Email, w, email, reason));
            }
            if (s.ChannelPreference.HasFlag(ChannelPreference.WhatsApp))
            {
                var mobile = w == NotificationRecipient.Guardian ? s.GuardianMobile : s.MobileNumber;
                string? reason;
                string? address = null;
                if (!ContactRules.IsValidIndianMobile(mobile)) reason = $"No valid {w.ToString().ToLower()} mobile on file.";
                else
                {
                    address = ContactRules.ToE164(mobile!);
                    var consent = s.Consents.FirstOrDefault(c => c.Channel == NotificationChannel.WhatsApp && c.ContactValue == address);
                    reason = consent is null ? "No WhatsApp opt-in recorded." : !consent.IsOptedIn ? "WhatsApp number has opted out." : null;
                }
                targets.Add(new Target(NotificationChannel.WhatsApp, w, address, reason));
            }
        }
        return targets;
    }

    // ---------- History / management ----------

    public async Task<List<NotificationRow>> GetLogsAsync(NotificationFilter f)
    {
        await currentUser.EnsureAsync(Policies.StudentsView);
        await using var db = await dbFactory.CreateAsync();
        var q = db.NotificationLogs.AsNoTracking().AsQueryable();
        if (f.From is { } from) q = q.Where(n => n.StudentAttendance!.Session!.SessionDate >= from);
        if (f.To is { } to) q = q.Where(n => n.StudentAttendance!.Session!.SessionDate <= to);
        if (f.Status is { } s) q = q.Where(n => n.Status == s);
        if (f.Channel is { } c) q = q.Where(n => n.Channel == c);
        if (!string.IsNullOrWhiteSpace(f.Search)) q = q.Where(n => n.Student!.StudentName.Contains(f.Search));
        return await q.OrderByDescending(n => n.Id).Take(500).Select(n => new NotificationRow(n.Id, n.CreatedAtUtc,
            n.StudentAttendance!.Session!.SessionDate, n.Student!.StudentName, n.Channel, n.RecipientType, n.Recipient, n.Status,
            n.AttemptCount, n.SentAtUtc, n.NextAttemptAtUtc, n.ProviderReference, n.LastError)).ToListAsync();
    }

    public async Task RetryAsync(int id)
    {
        await currentUser.EnsureAsync(Policies.NotificationsManage);
        await using var db = await dbFactory.CreateAsync();
        var n = await db.NotificationLogs.FindAsync(id) ?? throw new BusinessRuleException("Notification not found.");
        if (n.Status is not (NotificationStatus.Failed or NotificationStatus.Suppressed))
            throw new BusinessRuleException("Only failed or suppressed notifications can be retried.");
        // Re-evaluate consent/recipient on retry.
        var a = await db.StudentAttendances.Include(x => x.Student).ThenInclude(s => s!.Consents).Include(x => x.Session)
            .FirstAsync(x => x.Id == n.StudentAttendanceId);
        if (a.Status != AttendanceStatus.Absent) throw new BusinessRuleException("The student is no longer marked absent.");
        var target = ResolveTargets(a.Student!, a.Session!.SessionDate)
            .FirstOrDefault(t => t.Channel == n.Channel && t.RecipientType == n.RecipientType);
        if (target is null || target.SuppressReason is not null)
            throw new BusinessRuleException(target?.SuppressReason ?? "This channel/recipient is no longer configured for the student.");
        n.Recipient = target.Address;
        n.Status = NotificationStatus.Pending;
        n.AttemptCount = 0;
        n.LastError = null;
        n.NextAttemptAtUtc = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync();
    }

    public async Task CancelAsync(int id)
    {
        await currentUser.EnsureAsync(Policies.NotificationsManage);
        await using var db = await dbFactory.CreateAsync();
        var n = await db.NotificationLogs.FindAsync(id) ?? throw new BusinessRuleException("Notification not found.");
        if (n.Status != NotificationStatus.Pending) throw new BusinessRuleException("Only pending notifications can be cancelled.");
        n.Status = NotificationStatus.Cancelled;
        n.LastError = "Cancelled by " + db.CurrentUserName;
        n.NextAttemptAtUtc = null;
        await db.SaveChangesAsync();
    }

    public async Task<NotificationSetting> GetSettingsAsync()
    {
        await currentUser.EnsureAsync(Policies.NotificationsManage);
        await using var db = await dbFactory.CreateAsync();
        return await db.NotificationSettings.AsNoTracking().OrderBy(x => x.Id).FirstAsync();
    }

    public async Task SaveSettingsAsync(NotificationSetting model)
    {
        await currentUser.EnsureAsync(Policies.NotificationsManage);
        if (string.IsNullOrWhiteSpace(model.EmailSubjectTemplate) || string.IsNullOrWhiteSpace(model.EmailBodyTemplate))
            throw new BusinessRuleException("Email subject and body templates are required.");
        await using var db = await dbFactory.CreateAsync();
        var s = await db.NotificationSettings.OrderBy(x => x.Id).FirstAsync();
        s.AutomationEnabled = model.AutomationEnabled;
        s.SendDelayMinutes = model.SendDelayMinutes;
        s.MaxAttempts = model.MaxAttempts;
        s.Language = model.Language;
        s.EmailSubjectTemplate = model.EmailSubjectTemplate;
        s.EmailBodyTemplate = model.EmailBodyTemplate;
        s.WhatsAppTemplateName = model.WhatsAppTemplateName;
        s.WhatsAppTemplateLanguage = model.WhatsAppTemplateLanguage;
        await db.SaveChangesAsync();
    }
}

/// <summary>Sends due notifications. Runs in the background worker, independent of any open UI.</summary>
public class NotificationProcessor(IDbContextFactory<ApplicationDbContext> dbFactory, IEmailProvider email, IWhatsAppProvider whatsApp,
    TimeProvider clock, ILogger<NotificationProcessor> log)
{
    public async Task<int> ProcessDueAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        db.CurrentUserName = "notification-worker";
        var now = clock.GetUtcNow().UtcDateTime;
        var settings = await db.NotificationSettings.AsNoTracking().OrderBy(x => x.Id).FirstAsync(ct);
        var due = await db.NotificationLogs
            .Include(n => n.StudentAttendance).ThenInclude(a => a!.Session).ThenInclude(s => s!.Coach)
            .Include(n => n.StudentAttendance).ThenInclude(a => a!.Session).ThenInclude(s => s!.Activity)
            .Include(n => n.Student).ThenInclude(s => s!.Consents)
            .Where(n => n.Status == NotificationStatus.Pending && n.NextAttemptAtUtc <= now)
            .OrderBy(n => n.NextAttemptAtUtc).Take(50).ToListAsync(ct);

        foreach (var n in due)
        {
            var a = n.StudentAttendance!;
            if (a.Status != AttendanceStatus.Absent || a.Session!.Status == SessionStatus.Cancelled)
            {
                Close(n, NotificationStatus.Cancelled, "Student no longer marked absent.");
                continue;
            }
            if (!settings.AutomationEnabled)
            {
                Close(n, NotificationStatus.Suppressed, "Automation is disabled.");
                continue;
            }
            var target = NotificationService.ResolveTargets(n.Student!, a.Session.SessionDate)
                .FirstOrDefault(t => t.Channel == n.Channel && t.RecipientType == n.RecipientType);
            if (target is null || target.SuppressReason is not null)
            {
                Close(n, NotificationStatus.Suppressed, target?.SuppressReason ?? "Channel no longer configured.");
                continue;
            }

            var values = new Dictionary<string, string>
            {
                ["StudentName"] = n.Student!.StudentName,
                ["RecipientName"] = n.RecipientType == NotificationRecipient.Guardian ? n.Student.GuardianName ?? "Parent/Guardian" : n.Student.StudentName,
                ["SessionDate"] = a.Session.SessionDate.ToString("dd-MMM-yyyy"),
                ["SessionTime"] = a.Session.StartTime.ToString("hh:mm tt"),
                ["Activity"] = a.Session.Activity?.Name ?? a.Session.Name ?? "coaching",
                ["CoachName"] = a.Session.Coach?.CoachName ?? ""
            };
            n.AttemptCount++;
            n.LastAttemptAtUtc = now;
            SendResult result;
            try
            {
                if (n.Channel == NotificationChannel.Email)
                {
                    var subject = ContactRules.Render(settings.EmailSubjectTemplate, values);
                    var body = ContactRules.Render(settings.EmailBodyTemplate, values);
                    n.Message = subject;
                    result = await email.SendAsync(new EmailMessage(target.Address!, subject, body), ct);
                }
                else
                {
                    var parameters = new[] { values["StudentName"], values["SessionDate"], values["Activity"], values["CoachName"] };
                    n.Message = $"{settings.WhatsAppTemplateName}({string.Join(", ", parameters)})";
                    result = await whatsApp.SendTemplateAsync(new WhatsAppTemplateMessage(target.Address!, settings.WhatsAppTemplateName,
                        settings.WhatsAppTemplateLanguage, parameters), ct);
                }
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Notification {Id} failed unexpectedly", n.Id);
                result = SendResult.Transient(ex.Message);
            }

            if (result.Success)
            {
                n.Status = NotificationStatus.Sent;
                n.SentAtUtc = now;
                n.ProviderReference = result.ProviderReference;
                n.LastError = null;
                n.NextAttemptAtUtc = null;
            }
            else if (result.IsTransient && n.AttemptCount < settings.MaxAttempts)
            {
                n.LastError = result.Error;
                n.NextAttemptAtUtc = now.AddMinutes(Math.Pow(2, n.AttemptCount)); // 2, 4, 8, 16 … minutes
            }
            else Close(n, NotificationStatus.Failed, result.Error);
        }
        await db.SaveChangesAsync(ct);
        return due.Count;
    }

    private static void Close(NotificationLog n, NotificationStatus status, string? reason)
    {
        n.Status = status;
        n.LastError = reason;
        n.NextAttemptAtUtc = null;
    }
}

public class NotificationWorker(IServiceScopeFactory scopes, Microsoft.Extensions.Options.IOptions<NotificationOptions> options,
    ILogger<NotificationWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(5, options.Value.WorkerIntervalSeconds)));
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var processed = await scope.ServiceProvider.GetRequiredService<NotificationProcessor>().ProcessDueAsync(stoppingToken);
                if (processed > 0) log.LogInformation("Processed {Count} notification(s)", processed);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception ex) { log.LogError(ex, "Notification worker iteration failed"); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
