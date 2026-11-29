using Microsoft.EntityFrameworkCore;
using TurfCoaching.Web.Domain.Entities;
using TurfCoaching.Web.Domain.Enums;
using TurfCoaching.Web.Domain.Rules;
using TurfCoaching.Web.Infrastructure;

namespace TurfCoaching.Web.Services;

public class StudentFilter
{
    public string? Search { get; set; }
    public int? CoachId { get; set; }
    public int? ActivityId { get; set; }
    public StudentStatus? Status { get; set; }
    public DateOnly? JoinedFrom { get; set; }
    public DateOnly? JoinedTo { get; set; }
}

public record StudentRow(
    int Id, string StudentCode, string StudentName, string MobileNumber, int? Age, string? Activity, string? CoachName,
    DateOnly JoiningDate, StudentStatus Status, string? FeePlan, decimal FeeAmount, decimal AmountPaid, decimal Outstanding,
    int Present, int Absent, int Late, int Excused);

public class StudentService(IAppDbContextFactory dbFactory, ICurrentUser currentUser, TimeProvider clock)
{
    private DateOnly Today => DateOnly.FromDateTime(clock.GetLocalNow().DateTime);

    public async Task<List<StudentRow>> SearchAsync(StudentFilter f)
    {
        await currentUser.EnsureAsync(Policies.StudentsView);
        await using var db = await dbFactory.CreateAsync();
        var q = db.Students.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(f.Search))
        {
            var term = f.Search.Trim();
            q = q.Where(s => s.StudentName.Contains(term) || s.MobileNumber.Contains(term) || s.StudentCode.Contains(term));
        }
        if (f.CoachId is { } c) q = q.Where(s => s.AssignedCoachId == c);
        if (f.ActivityId is { } a) q = q.Where(s => s.ActivityId == a);
        if (f.Status is { } st) q = q.Where(s => s.Status == st);
        if (f.JoinedFrom is { } from) q = q.Where(s => s.JoiningDate >= from);
        if (f.JoinedTo is { } to) q = q.Where(s => s.JoiningDate <= to);

        var students = await q.OrderBy(s => s.StudentName).Select(s => new
        {
            s.Id, s.StudentCode, s.StudentName, s.MobileNumber, s.DateOfBirth, Activity = s.Activity!.Name,
            Coach = s.AssignedCoach!.CoachName, s.JoiningDate, s.Status, Plan = s.FeePlan!.Name,
            FeeAmount = s.FeeAmountOverride ?? (s.FeePlan != null ? s.FeePlan.Amount : 0m)
        }).ToListAsync();
        var ids = students.Select(s => s.Id).ToList();

        var dues = (await db.StudentFeeInvoices.Where(i => ids.Contains(i.StudentId) && !i.IsCancelled)
                .Select(i => new { i.StudentId, Due = i.Amount - (i.Adjustments.Sum(a => (decimal?)a.Amount) ?? 0m) })
                .ToListAsync())
            .GroupBy(i => i.StudentId).ToDictionary(g => g.Key, g => g.Sum(i => i.Due));
        var paid = await db.StudentFeePayments.Where(p => ids.Contains(p.StudentId) && p.Status == FeePaymentStatus.Posted)
            .GroupBy(p => p.StudentId).Select(g => new { g.Key, Paid = g.Sum(p => p.Amount) })
            .ToDictionaryAsync(x => x.Key, x => x.Paid);
        var attendance = await db.StudentAttendances.Where(a => ids.Contains(a.StudentId))
            .GroupBy(a => new { a.StudentId, a.Status }).Select(g => new { g.Key.StudentId, g.Key.Status, Count = g.Count() })
            .ToListAsync();

        return students.Select(s =>
        {
            var due = dues.GetValueOrDefault(s.Id);
            var p = paid.GetValueOrDefault(s.Id);
            int Count(AttendanceStatus status) => attendance.Where(x => x.StudentId == s.Id && x.Status == status).Sum(x => x.Count);
            var age = s.DateOfBirth is null ? (int?)null : new Student { DateOfBirth = s.DateOfBirth }.AgeOn(Today);
            return new StudentRow(s.Id, s.StudentCode, s.StudentName, s.MobileNumber, age, s.Activity, s.Coach, s.JoiningDate,
                s.Status, s.Plan, s.FeeAmount, p, Math.Max(0, due - p), Count(AttendanceStatus.Present),
                Count(AttendanceStatus.Absent), Count(AttendanceStatus.Late), Count(AttendanceStatus.Excused));
        }).ToList();
    }

    public async Task<Student?> GetAsync(int id)
    {
        await currentUser.EnsureAsync(Policies.StudentsView);
        await using var db = await dbFactory.CreateAsync();
        return await db.Students.AsNoTracking().Include(s => s.Consents).FirstOrDefaultAsync(s => s.Id == id);
    }

    public async Task<List<StudentCoachAssignment>> GetAssignmentHistoryAsync(int studentId)
    {
        await using var db = await dbFactory.CreateAsync();
        return await db.StudentCoachAssignments.AsNoTracking().Include(a => a.Coach)
            .Where(a => a.StudentId == studentId).OrderByDescending(a => a.EffectiveFrom).ToListAsync();
    }

    public static IEnumerable<string> Validate(Student s)
    {
        if (string.IsNullOrWhiteSpace(s.StudentName)) yield return "Student name is required.";
        if (!ContactRules.IsValidIndianMobile(s.MobileNumber)) yield return ContactRules.MobileError(s.MobileNumber) ?? "Mobile number is required.";
        if (string.IsNullOrWhiteSpace(s.Email)) yield return "Email is required.";
        else if (ContactRules.EmailError(s.Email) is { } emailError) yield return emailError;
        if (s.Gender == Gender.NotSpecified) yield return "Select a gender.";
        if (s.ActivityId is null) yield return "Select a sport / activity.";
        if (s.AssignedCoachId is null) yield return "Select an assigned coach.";
        if (s.FeePlanId is null) yield return "Select a fee plan.";
        if (ContactRules.EmailError(s.GuardianEmail) is not null) yield return "Guardian email is not a valid email address.";
        if (!string.IsNullOrWhiteSpace(s.GuardianMobile) && !ContactRules.IsValidIndianMobile(s.GuardianMobile))
            yield return "Guardian mobile number is not valid.";
        if (s.DateOfBirth is { } dob && dob > DateOnly.FromDateTime(AppTime.TodayDateTime)) yield return "Date of birth cannot be in the future.";
        if (s.FeeAmountOverride is < 0) yield return "Fee amount cannot be negative.";
        if (s.JoiningDate == default) yield return "Joining date is required.";
        if (s.Status is not (StudentStatus.Active or StudentStatus.Inactive)) yield return "Status must be Active or Inactive.";
    }

    public async Task<int> SaveAsync(Student model)
    {
        await currentUser.EnsureAsync(Policies.StudentsManage);
        var errors = Validate(model).ToList();
        if (errors.Count > 0) throw new BusinessRuleException(string.Join(" ", errors));

        await using var db = await dbFactory.CreateAsync();
        await using var tx = await db.Database.BeginTransactionAsync();
        Student entity;
        int? previousCoach = null;
        if (model.Id == 0)
        {
            entity = new Student();
            db.Students.Add(entity);
            model.Status = StudentStatus.Active; // new students always start Active
            // The form has no notification section: absence notices go by email to the student's own (required) address.
            if (model.ChannelPreference == ChannelPreference.None && !string.IsNullOrWhiteSpace(model.Email))
            {
                model.ChannelPreference = ChannelPreference.Email;
                model.NotificationRecipient = NotificationRecipient.Student;
            }
        }
        else
        {
            entity = await db.Students.FirstOrDefaultAsync(s => s.Id == model.Id) ?? throw new BusinessRuleException("Student not found.");
            previousCoach = entity.AssignedCoachId;
        }

        if (model.AssignedCoachId is { } coachId && !await db.Coaches.AnyAsync(c => c.Id == coachId))
            throw new BusinessRuleException("Selected coach does not exist.");

        entity.StudentName = model.StudentName.Trim();
        entity.MobileNumber = model.MobileNumber.Trim();
        entity.Email = string.IsNullOrWhiteSpace(model.Email) ? null : model.Email.Trim();
        entity.DateOfBirth = model.DateOfBirth;
        entity.Gender = model.Gender;
        entity.ActivityId = model.ActivityId;
        entity.AssignedCoachId = model.AssignedCoachId;
        entity.JoiningDate = model.JoiningDate;
        entity.FeePlanId = model.FeePlanId;
        entity.FeeAmountOverride = model.FeeAmountOverride is { } fee ? Money.Round(fee) : null;
        entity.Status = model.Status;
        entity.Remarks = model.Remarks;
        entity.GuardianName = model.GuardianName;
        entity.GuardianMobile = string.IsNullOrWhiteSpace(model.GuardianMobile) ? null : model.GuardianMobile.Trim();
        entity.GuardianEmail = string.IsNullOrWhiteSpace(model.GuardianEmail) ? null : model.GuardianEmail.Trim();
        entity.NotificationRecipient = model.NotificationRecipient;
        entity.ChannelPreference = model.ChannelPreference;
        await db.SaveChangesAsync();

        // Maintain effective-dated coach assignment history.
        if (previousCoach != entity.AssignedCoachId)
        {
            var effective = model.Id == 0 ? entity.JoiningDate : Today;
            var open = await db.StudentCoachAssignments.Where(a => a.StudentId == entity.Id && a.EffectiveTo == null).ToListAsync();
            foreach (var a in open) a.EffectiveTo = effective.AddDays(-1) < a.EffectiveFrom ? a.EffectiveFrom : effective.AddDays(-1);
            if (entity.AssignedCoachId is { } newCoach)
                db.StudentCoachAssignments.Add(new StudentCoachAssignment
                {
                    StudentId = entity.Id, CoachId = newCoach, IsPrimary = true, EffectiveFrom = effective
                });
            await db.SaveChangesAsync();
        }
        await tx.CommitAsync();
        return entity.Id;
    }

    /// <summary>Records WhatsApp/email opt-in or opt-out for a contact.</summary>
    public async Task SetConsentAsync(int studentId, NotificationChannel channel, string contact, bool optedIn, string source)
    {
        await currentUser.EnsureAsync(Policies.StudentsManage);
        if (string.IsNullOrWhiteSpace(contact)) throw new BusinessRuleException("Contact value is required.");
        if (channel == NotificationChannel.WhatsApp)
        {
            if (!ContactRules.IsValidIndianMobile(contact)) throw new BusinessRuleException("Enter a valid mobile number for WhatsApp.");
            contact = ContactRules.ToE164(contact);
        }
        await using var db = await dbFactory.CreateAsync();
        var consent = await db.ContactConsents.FirstOrDefaultAsync(c => c.StudentId == studentId && c.Channel == channel && c.ContactValue == contact);
        if (consent is null)
        {
            consent = new ContactConsent { StudentId = studentId, Channel = channel, ContactValue = contact };
            db.ContactConsents.Add(consent);
        }
        consent.IsOptedIn = optedIn;
        consent.Source = source;
        if (optedIn) consent.OptedInAtUtc = DateTime.UtcNow; else consent.OptedOutAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync();
    }

    public async Task SetStatusAsync(int id, StudentStatus status)
    {
        await currentUser.EnsureAsync(Policies.StudentsManage);
        if (status is not (StudentStatus.Active or StudentStatus.Inactive)) throw new BusinessRuleException("Status must be Active or Inactive.");
        await using var db = await dbFactory.CreateAsync();
        var s = await db.Students.FindAsync(id) ?? throw new BusinessRuleException("Student not found.");
        s.Status = status;
        await db.SaveChangesAsync();
    }

    /// <summary>Hard delete is allowed only for students without any financial or attendance history.</summary>
    public async Task DeleteAsync(int id)
    {
        await currentUser.EnsureAsync(Policies.StudentsManage);
        await using var db = await dbFactory.CreateAsync();
        var hasHistory = await db.StudentFeeInvoices.AnyAsync(x => x.StudentId == id)
                         || await db.StudentFeePayments.AnyAsync(x => x.StudentId == id)
                         || await db.StudentAttendances.AnyAsync(x => x.StudentId == id)
                         || await db.FinancialEntries.IgnoreQueryFilters().AnyAsync(x => x.StudentId == id);
        if (hasHistory)
            throw new BusinessRuleException("This student has financial or attendance history and cannot be deleted. Set the status to Inactive or Left instead.");
        var s = await db.Students.Include(x => x.CoachAssignments).Include(x => x.Consents).FirstOrDefaultAsync(x => x.Id == id)
                ?? throw new BusinessRuleException("Student not found.");
        db.StudentCoachAssignments.RemoveRange(s.CoachAssignments);
        db.ContactConsents.RemoveRange(s.Consents);
        db.Students.Remove(s);
        await db.SaveChangesAsync();
    }
}
