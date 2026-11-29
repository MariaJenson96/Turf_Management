using Microsoft.EntityFrameworkCore;
using TurfCoaching.Web.Domain.Entities;
using TurfCoaching.Web.Domain.Enums;
using TurfCoaching.Web.Domain.Rules;
using TurfCoaching.Web.Infrastructure;

namespace TurfCoaching.Web.Services;

public class CoachFilter
{
    public string? Search { get; set; }
    public int? ActivityId { get; set; }
    public CoachStatus? Status { get; set; }
    public CompensationType? CompensationType { get; set; }
}

public record CoachRow(int Id, string CoachCode, string CoachName, string MobileNumber, string? Specialization,
    DateOnly JoiningDate, CompensationType CompensationType, decimal? BaseSalary, decimal? RevenueSharePercentage,
    CoachStatus Status, int ActiveStudents, string? Remarks);

public class CoachService(IAppDbContextFactory dbFactory, ICurrentUser currentUser)
{
    public async Task<List<CoachRow>> SearchAsync(CoachFilter f)
    {
        await currentUser.EnsureAsync(Policies.StudentsView);
        var showPay = await currentUser.IsAuthorizedAsync(Policies.AllocationView);
        await using var db = await dbFactory.CreateAsync();
        var q = db.Coaches.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(f.Search))
            q = q.Where(c => c.CoachName.Contains(f.Search) || c.MobileNumber.Contains(f.Search) || c.CoachCode.Contains(f.Search));
        if (f.ActivityId is { } a) q = q.Where(c => c.SpecializationActivityId == a);
        if (f.Status is { } s) q = q.Where(c => c.Status == s);
        if (f.CompensationType is { } ct) q = q.Where(c => c.CompensationType == ct);

        return await q.OrderBy(c => c.CoachName).Select(c => new CoachRow(c.Id, c.CoachCode, c.CoachName, c.MobileNumber,
                c.SpecializationActivity!.Name, c.JoiningDate, c.CompensationType,
                showPay ? c.BaseSalary : null, showPay ? c.RevenueSharePercentage : null, c.Status,
                db.Students.Count(st => st.AssignedCoachId == c.Id && st.Status == StudentStatus.Active), c.Remarks))
            .ToListAsync();
    }

    public async Task<Coach?> GetAsync(int id)
    {
        await currentUser.EnsureAsync(Policies.StudentsView);
        await using var db = await dbFactory.CreateAsync();
        var coach = await db.Coaches.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id);
        if (coach is not null && !await currentUser.IsAuthorizedAsync(Policies.AllocationView))
        {
            coach.BaseSalary = null;
            coach.RevenueSharePercentage = null;
        }
        return coach;
    }

    public static IEnumerable<string> Validate(Coach c)
    {
        if (string.IsNullOrWhiteSpace(c.CoachName)) yield return "Coach name is required.";
        if (!ContactRules.IsValidIndianMobile(c.MobileNumber)) yield return ContactRules.MobileError(c.MobileNumber) ?? "Mobile number is required.";
        if (string.IsNullOrWhiteSpace(c.Email)) yield return "Email is required.";
        else if (ContactRules.EmailError(c.Email) is { } emailError) yield return emailError;
        if (c.SpecializationActivityId is null) yield return "Select a specialization.";
        if (c.JoiningDate == default) yield return "Joining date is required.";
        if (c.BaseSalary is < 0) yield return "Base salary cannot be negative.";
        if (c.CompensationType != CompensationType.RevenueShare && c.BaseSalary is null or 0)
            yield return "Monthly salary is required.";
        if (c.RevenueSharePercentage is < 0 or > 100) yield return "Revenue share must be between 0 and 100.";
    }

    public async Task<int> SaveAsync(Coach model)
    {
        await currentUser.EnsureAsync(Policies.CoachesManage);
        var canPay = await currentUser.IsAuthorizedAsync(Policies.AllocationView);
        await using var db = await dbFactory.CreateAsync();
        var entity = model.Id == 0 ? db.Coaches.Add(new Coach()).Entity
            : await db.Coaches.FindAsync(model.Id) ?? throw new BusinessRuleException("Coach not found.");

        if (model.Id == 0) model.Status = CoachStatus.Active; // new coaches always start Active
        if (!canPay && model.Id != 0)
        {
            // Users without pay access cannot see or change compensation values.
            model.BaseSalary = entity.BaseSalary;
            model.RevenueSharePercentage = entity.RevenueSharePercentage;
        }
        var errors = Validate(model).ToList();
        if (errors.Count > 0) throw new BusinessRuleException(string.Join(" ", errors));

        entity.CoachName = model.CoachName.Trim();
        entity.MobileNumber = model.MobileNumber.Trim();
        entity.Email = string.IsNullOrWhiteSpace(model.Email) ? null : model.Email.Trim();
        entity.SpecializationActivityId = model.SpecializationActivityId;
        entity.JoiningDate = model.JoiningDate;
        entity.CompensationType = model.CompensationType;
        entity.BaseSalary = model.BaseSalary is { } b ? Money.Round(b) : null;
        entity.RevenueSharePercentage = model.RevenueSharePercentage;
        entity.Status = model.Status;
        entity.Remarks = model.Remarks;
        await db.SaveChangesAsync();
        return entity.Id;
    }

    public async Task SetStatusAsync(int id, CoachStatus status)
    {
        await currentUser.EnsureAsync(Policies.CoachesManage);
        await using var db = await dbFactory.CreateAsync();
        var c = await db.Coaches.FindAsync(id) ?? throw new BusinessRuleException("Coach not found.");
        c.Status = status;
        await db.SaveChangesAsync();
    }

    public async Task DeleteAsync(int id)
    {
        await currentUser.EnsureAsync(Policies.CoachesManage);
        await using var db = await dbFactory.CreateAsync();
        var linked = await db.Students.AnyAsync(s => s.AssignedCoachId == id)
                     || await db.StudentCoachAssignments.AnyAsync(a => a.CoachId == id)
                     || await db.AttendanceSessions.AnyAsync(s => s.CoachId == id)
                     || await db.RevenueAllocationLines.AnyAsync(l => l.CoachId == id)
                     || await db.Settlements.AnyAsync(s => s.CoachId == id);
        if (linked)
            throw new BusinessRuleException("This coach has linked students, attendance or settlement history and cannot be deleted. Deactivate the coach instead.");
        var c = await db.Coaches.FindAsync(id) ?? throw new BusinessRuleException("Coach not found.");
        db.Coaches.Remove(c);
        await db.SaveChangesAsync();
    }
}
