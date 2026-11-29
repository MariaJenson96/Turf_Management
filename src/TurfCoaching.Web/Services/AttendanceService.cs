using Microsoft.EntityFrameworkCore;
using TurfCoaching.Web.Domain.Entities;
using TurfCoaching.Web.Domain.Enums;
using TurfCoaching.Web.Infrastructure;

namespace TurfCoaching.Web.Services;

public record SessionRow(int Id, DateOnly SessionDate, TimeOnly StartTime, TimeOnly? EndTime, string? Name, int CoachId,
    string CoachName, int? ActivityId, string? Activity, SessionStatus Status, int Expected, int Marked, int Absent);

/// <summary>Status null = Unmarked (distinct from Absent; never triggers a notification).</summary>
public record AttendanceSheetRow(int StudentId, string StudentCode, string StudentName, bool IsExpected,
    AttendanceStatus? Status, string? Remarks, string? MarkedBy, DateTime? MarkedAtUtc, string? NotificationStatus);

public record AttendanceMark(int StudentId, AttendanceStatus? Status, string? Remarks);

public class AttendanceReportFilter
{
    public DateOnly From { get; set; }
    public DateOnly To { get; set; }
    public int? CoachId { get; set; }
    public int? StudentId { get; set; }
    public int? ActivityId { get; set; }
}

public record AttendanceSummaryRow(int StudentId, string StudentName, string? CoachName, int Present, int Absent, int Late,
    int Excused, int Unmarked)
{
    public int Marked => Present + Absent + Late + Excused;
    public decimal AttendancePercent => Marked == 0 ? 0 : Math.Round((Present + Late) * 100m / Marked, 1);
}

public record AttendanceRecordRow(DateOnly Date, TimeOnly Time, string Session, string CoachName, string StudentName,
    AttendanceStatus Status, string? MarkedBy, string? Remarks, string? NotificationStatus);

public class AttendanceService(IAppDbContextFactory dbFactory, ICurrentUser currentUser, NotificationService notifications)
{
    public async Task<List<SessionRow>> GetSessionsAsync(DateOnly date, int? coachId, int? activityId)
    {
        await currentUser.EnsureAsync(Policies.AttendanceMark);
        await using var db = await dbFactory.CreateAsync();
        var q = db.AttendanceSessions.AsNoTracking().Where(s => s.SessionDate == date);
        if (coachId is { } c) q = q.Where(s => s.CoachId == c);
        if (activityId is { } a) q = q.Where(s => s.ActivityId == a);
        return await q.OrderBy(s => s.StartTime).Select(s => new SessionRow(s.Id, s.SessionDate, s.StartTime, s.EndTime, s.Name,
            s.CoachId, s.Coach!.CoachName, s.ActivityId, s.Activity!.Name, s.Status,
            db.Students.Count(st => st.Status == StudentStatus.Active && st.AssignedCoachId == s.CoachId
                                    && (s.ActivityId == null || st.ActivityId == s.ActivityId)),
            s.Attendance.Count, s.Attendance.Count(a => a.Status == AttendanceStatus.Absent))).ToListAsync();
    }

    public async Task<int> CreateSessionAsync(AttendanceSession input)
    {
        await currentUser.EnsureAsync(Policies.AttendanceMark);
        var missing = new List<string>();
        if (input.CoachId == 0) missing.Add("Select a coach.");
        if (input.ActivityId is null) missing.Add("Select an activity.");
        if (input.EndTime is null) missing.Add("Select an end time.");
        if (string.IsNullOrWhiteSpace(input.Name)) missing.Add("Enter a name / group.");
        if (missing.Count > 0) throw new BusinessRuleException(string.Join(" ", missing));
        if (input.EndTime is { } end && end <= input.StartTime) throw new BusinessRuleException("End time must be after start time.");
        await using var db = await dbFactory.CreateAsync();
        if (await db.AttendanceSessions.AnyAsync(s => s.SessionDate == input.SessionDate && s.CoachId == input.CoachId && s.StartTime == input.StartTime))
            throw new BusinessRuleException("A session for this coach at this date and time already exists.");
        var entity = new AttendanceSession
        {
            SessionDate = input.SessionDate, StartTime = input.StartTime, EndTime = input.EndTime, CoachId = input.CoachId,
            ActivityId = input.ActivityId, Name = input.Name?.Trim(), Status = SessionStatus.Scheduled
        };
        db.AttendanceSessions.Add(entity);
        await db.SaveChangesAsync();
        return entity.Id;
    }

    public async Task SetSessionStatusAsync(int sessionId, SessionStatus status)
    {
        await currentUser.EnsureAsync(Policies.AttendanceMark);
        await using var db = await dbFactory.CreateAsync();
        var s = await db.AttendanceSessions.FindAsync(sessionId) ?? throw new BusinessRuleException("Session not found.");
        s.Status = status;
        if (status == SessionStatus.Cancelled)
        {
            var absent = await db.StudentAttendances.Where(a => a.AttendanceSessionId == sessionId).Select(a => a.Id).ToListAsync();
            foreach (var id in absent) await notifications.CancelForAttendanceAsync(db, id, "Session cancelled");
        }
        await db.SaveChangesAsync();
    }

    /// <summary>Expected students (active, assigned to the session's coach and activity) plus anyone already marked.</summary>
    public async Task<List<AttendanceSheetRow>> GetSheetAsync(int sessionId)
    {
        await currentUser.EnsureAsync(Policies.AttendanceMark);
        await using var db = await dbFactory.CreateAsync();
        var session = await db.AttendanceSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId)
                      ?? throw new BusinessRuleException("Session not found.");
        var expected = await db.Students.AsNoTracking()
            .Where(s => s.Status == StudentStatus.Active && s.AssignedCoachId == session.CoachId
                        && (session.ActivityId == null || s.ActivityId == session.ActivityId))
            .Select(s => new { s.Id, s.StudentCode, s.StudentName }).ToListAsync();
        var marked = await db.StudentAttendances.AsNoTracking().Where(a => a.AttendanceSessionId == sessionId)
            .Select(a => new
            {
                a.StudentId, a.Student!.StudentCode, a.Student.StudentName, a.Status, a.Remarks, a.MarkedBy, a.MarkedAtUtc,
                Notification = db.NotificationLogs.Where(n => n.StudentAttendanceId == a.Id).OrderByDescending(n => n.Id)
                    .Select(n => n.Status.ToString()).FirstOrDefault()
            }).ToListAsync();

        var rows = expected.Select(e =>
        {
            var m = marked.FirstOrDefault(x => x.StudentId == e.Id);
            return new AttendanceSheetRow(e.Id, e.StudentCode, e.StudentName, true, m?.Status, m?.Remarks, m?.MarkedBy, m?.MarkedAtUtc, m?.Notification);
        }).ToList();
        rows.AddRange(marked.Where(m => expected.All(e => e.Id != m.StudentId)).Select(m =>
            new AttendanceSheetRow(m.StudentId, m.StudentCode, m.StudentName, false, m.Status, m.Remarks, m.MarkedBy, m.MarkedAtUtc, m.Notification)));
        return rows.OrderBy(r => r.StudentName).ToList();
    }

    /// <summary>
    /// Upserts attendance (one record per student per session). Corrections are audited automatically.
    /// Marking Absent queues a notification; correcting away from Absent cancels a pending one.
    /// Rows with a null status are left unmarked (an existing mark is never cleared silently).
    /// </summary>
    public async Task<int> MarkAsync(int sessionId, IEnumerable<AttendanceMark> marks)
    {
        await currentUser.EnsureAsync(Policies.AttendanceMark);
        await using var db = await dbFactory.CreateAsync();
        await using var tx = await db.Database.BeginTransactionAsync();
        var session = await db.AttendanceSessions.FirstOrDefaultAsync(s => s.Id == sessionId) ?? throw new BusinessRuleException("Session not found.");
        if (session.Status == SessionStatus.Cancelled) throw new BusinessRuleException("Attendance cannot be marked for a cancelled session.");
        var existing = await db.StudentAttendances.Where(a => a.AttendanceSessionId == sessionId).ToDictionaryAsync(a => a.StudentId);

        var becameAbsent = new List<StudentAttendance>();
        var leftAbsent = new List<int>();
        var changed = 0;
        foreach (var m in marks.Where(m => m.Status is not null).DistinctBy(m => m.StudentId))
        {
            if (existing.TryGetValue(m.StudentId, out var a))
            {
                if (a.Status == m.Status && a.Remarks == m.Remarks) continue;
                if (a.Status == AttendanceStatus.Absent && m.Status != AttendanceStatus.Absent) leftAbsent.Add(a.Id);
                if (a.Status != AttendanceStatus.Absent && m.Status == AttendanceStatus.Absent) becameAbsent.Add(a);
            }
            else
            {
                a = new StudentAttendance { AttendanceSessionId = sessionId, StudentId = m.StudentId };
                db.StudentAttendances.Add(a);
                existing[m.StudentId] = a;
                if (m.Status == AttendanceStatus.Absent) becameAbsent.Add(a);
            }
            a.Status = m.Status!.Value;
            a.Remarks = string.IsNullOrWhiteSpace(m.Remarks) ? null : m.Remarks.Trim();
            a.MarkedAtUtc = DateTime.UtcNow;
            a.MarkedBy = db.CurrentUserName;
            changed++;
        }
        if (session.Status == SessionStatus.Scheduled && changed > 0) session.Status = SessionStatus.Completed;
        await db.SaveChangesAsync();

        foreach (var id in leftAbsent) await notifications.CancelForAttendanceAsync(db, id, "Attendance corrected");
        foreach (var a in becameAbsent) await notifications.QueueAbsenceAsync(db, a.Id);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return changed;
    }

    // ---------- Reports ----------

    public async Task<List<AttendanceSummaryRow>> GetSummaryAsync(AttendanceReportFilter f)
    {
        await currentUser.EnsureAsync(Policies.StudentsView);
        await using var db = await dbFactory.CreateAsync();
        var q = db.StudentAttendances.AsNoTracking().Where(a => a.Session!.SessionDate >= f.From && a.Session.SessionDate <= f.To
                                                                 && a.Session.Status != SessionStatus.Cancelled);
        if (f.CoachId is { } c) q = q.Where(a => a.Session!.CoachId == c);
        if (f.StudentId is { } s) q = q.Where(a => a.StudentId == s);
        if (f.ActivityId is { } act) q = q.Where(a => a.Session!.ActivityId == act);
        var counts = await q.GroupBy(a => new { a.StudentId, a.Student!.StudentName, Coach = a.Student.AssignedCoach!.CoachName, a.Status })
            .Select(g => new { g.Key.StudentId, g.Key.StudentName, g.Key.Coach, g.Key.Status, Count = g.Count() }).ToListAsync();

        // Unmarked = expected (by current assignment) at a non-cancelled session but no record.
        var sessions = db.AttendanceSessions.AsNoTracking().Where(x => x.SessionDate >= f.From && x.SessionDate <= f.To && x.Status != SessionStatus.Cancelled);
        if (f.CoachId is { } c2) sessions = sessions.Where(x => x.CoachId == c2);
        if (f.ActivityId is { } a2) sessions = sessions.Where(x => x.ActivityId == a2);
        var unmarked = await sessions.SelectMany(x => db.Students.Where(st => st.Status == StudentStatus.Active && st.AssignedCoachId == x.CoachId
                    && (x.ActivityId == null || st.ActivityId == x.ActivityId) && !x.Attendance.Any(at => at.StudentId == st.Id))
                .Select(st => new { st.Id, st.StudentName, Coach = st.AssignedCoach!.CoachName }))
            .Where(x => f.StudentId == null || x.Id == f.StudentId)
            .GroupBy(x => new { x.Id, x.StudentName, x.Coach }).Select(g => new { g.Key.Id, g.Key.StudentName, g.Key.Coach, Count = g.Count() })
            .ToListAsync();

        var students = counts.Select(x => (x.StudentId, x.StudentName, x.Coach))
            .Concat(unmarked.Select(x => (StudentId: x.Id, x.StudentName, x.Coach))).Distinct().ToList();
        return students.GroupBy(s => s.StudentId).Select(g =>
        {
            int C(AttendanceStatus st) => counts.Where(x => x.StudentId == g.Key && x.Status == st).Sum(x => x.Count);
            return new AttendanceSummaryRow(g.Key, g.First().StudentName, g.First().Coach, C(AttendanceStatus.Present),
                C(AttendanceStatus.Absent), C(AttendanceStatus.Late), C(AttendanceStatus.Excused),
                unmarked.Where(u => u.Id == g.Key).Sum(u => u.Count));
        }).OrderBy(r => r.CoachName).ThenBy(r => r.StudentName).ToList();
    }

    public async Task<List<AttendanceRecordRow>> GetRecordsAsync(AttendanceReportFilter f, AttendanceStatus? status = null)
    {
        await currentUser.EnsureAsync(Policies.StudentsView);
        await using var db = await dbFactory.CreateAsync();
        var q = db.StudentAttendances.AsNoTracking().Where(a => a.Session!.SessionDate >= f.From && a.Session.SessionDate <= f.To);
        if (f.CoachId is { } c) q = q.Where(a => a.Session!.CoachId == c);
        if (f.StudentId is { } s) q = q.Where(a => a.StudentId == s);
        if (f.ActivityId is { } act) q = q.Where(a => a.Session!.ActivityId == act);
        if (status is { } st) q = q.Where(a => a.Status == st);
        return await q.OrderByDescending(a => a.Session!.SessionDate).ThenBy(a => a.Session!.StartTime).ThenBy(a => a.Student!.StudentName)
            .Select(a => new AttendanceRecordRow(a.Session!.SessionDate, a.Session.StartTime,
                a.Session.Name ?? (a.Session.Activity != null ? a.Session.Activity.Name : "Session"), a.Session.Coach!.CoachName,
                a.Student!.StudentName, a.Status, a.MarkedBy, a.Remarks,
                db.NotificationLogs.Where(n => n.StudentAttendanceId == a.Id).OrderByDescending(n => n.Id).Select(n => n.Status.ToString()).FirstOrDefault()))
            .ToListAsync();
    }
}
