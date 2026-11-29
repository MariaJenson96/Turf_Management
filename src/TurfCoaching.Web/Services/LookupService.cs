using Microsoft.EntityFrameworkCore;
using TurfCoaching.Web.Domain.Entities;
using TurfCoaching.Web.Domain.Enums;
using TurfCoaching.Web.Domain.Rules;
using TurfCoaching.Web.Infrastructure;

namespace TurfCoaching.Web.Services;

public record LookupItem(int Id, string Text, string? SubText = null);

/// <summary>Lookups shared by all views, plus configuration CRUD (categories, detail fields, activities, fee plans, rules).</summary>
public class LookupService(IAppDbContextFactory dbFactory, ICurrentUser currentUser)
{
    public async Task<List<ActivityCategory>> GetCategoriesAsync(bool includeInactive = false)
    {
        await using var db = await dbFactory.CreateAsync();
        return await db.ActivityCategories.AsNoTracking()
            .Where(c => includeInactive || c.IsActive)
            .Include(c => c.DetailFields.Where(f => includeInactive || f.IsActive).OrderBy(f => f.SortOrder))
            .OrderBy(c => c.SortOrder).ToListAsync();
    }

    public async Task<List<Activity>> GetActivitiesAsync(bool includeInactive = false)
    {
        await using var db = await dbFactory.CreateAsync();
        return await db.Activities.AsNoTracking().Where(a => includeInactive || a.IsActive).OrderBy(a => a.Name).ToListAsync();
    }

    public async Task<List<LookupItem>> GetCoachesAsync(bool activeOnly = true)
    {
        await using var db = await dbFactory.CreateAsync();
        return await db.Coaches.AsNoTracking()
            .Where(c => !activeOnly || c.Status == CoachStatus.Active)
            .OrderBy(c => c.CoachName)
            .Select(c => new LookupItem(c.Id, c.CoachName, c.CoachCode)).ToListAsync();
    }

    /// <summary>Student Master records for searchable selectors.</summary>
    public async Task<List<LookupItem>> GetStudentsAsync(bool activeOnly = true)
    {
        await using var db = await dbFactory.CreateAsync();
        return await db.Students.AsNoTracking()
            .Where(s => !activeOnly || s.Status == StudentStatus.Active)
            .OrderBy(s => s.StudentName)
            .Select(s => new LookupItem(s.Id, s.StudentName, s.StudentCode + " · " + s.MobileNumber)).ToListAsync();
    }

    public async Task<List<FeePlan>> GetFeePlansAsync(bool includeInactive = false)
    {
        await using var db = await dbFactory.CreateAsync();
        return await db.FeePlans.AsNoTracking().Include(p => p.Activity)
            .Where(p => includeInactive || p.IsActive).OrderBy(p => p.Name).ToListAsync();
    }

    // ---- Configuration (Owner) ----

    public async Task SaveActivityAsync(Activity model)
    {
        await currentUser.EnsureAsync(Policies.SettingsManage);
        if (string.IsNullOrWhiteSpace(model.Name)) throw new BusinessRuleException("Activity name is required.");
        await using var db = await dbFactory.CreateAsync();
        if (model.Id == 0) db.Activities.Add(model); else db.Activities.Update(model);
        await db.SaveChangesAsync();
    }

    public async Task SaveCategoryAsync(ActivityCategory model)
    {
        await currentUser.EnsureAsync(Policies.SettingsManage);
        if (string.IsNullOrWhiteSpace(model.Name)) throw new BusinessRuleException("Category name is required.");
        await using var db = await dbFactory.CreateAsync();
        var entity = model.Id == 0 ? db.ActivityCategories.Add(new ActivityCategory()).Entity
            : await db.ActivityCategories.FindAsync(model.Id) ?? throw new BusinessRuleException("Category not found.");
        entity.Name = model.Name.Trim();
        entity.RequiresStudent = model.RequiresStudent;
        entity.SortOrder = model.SortOrder;
        entity.IsActive = model.IsActive;
        await db.SaveChangesAsync();
    }

    public async Task SaveDetailFieldAsync(CategoryDetailField model)
    {
        await currentUser.EnsureAsync(Policies.SettingsManage);
        if (string.IsNullOrWhiteSpace(model.Label)) throw new BusinessRuleException("Label is required.");
        await using var db = await dbFactory.CreateAsync();
        var entity = model.Id == 0 ? db.CategoryDetailFields.Add(new CategoryDetailField()).Entity
            : await db.CategoryDetailFields.FindAsync(model.Id) ?? throw new BusinessRuleException("Field not found.");
        entity.ActivityCategoryId = model.ActivityCategoryId;
        entity.Label = model.Label.Trim();
        entity.FieldKey = string.IsNullOrWhiteSpace(model.FieldKey)
            ? new string(model.Label.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant()
            : model.FieldKey.Trim();
        entity.FieldType = model.FieldType;
        entity.IsRequired = model.IsRequired;
        entity.SortOrder = model.SortOrder;
        entity.IsActive = model.IsActive;
        await db.SaveChangesAsync();
    }

    public async Task SaveFeePlanAsync(FeePlan model)
    {
        await currentUser.EnsureAsync(Policies.SettingsManage);
        if (string.IsNullOrWhiteSpace(model.Name)) throw new BusinessRuleException("Plan name is required.");
        if (model.ActivityId is null) throw new BusinessRuleException("Select an activity for the fee plan.");
        if (model.Amount <= 0) throw new BusinessRuleException("Fee amount must be greater than zero.");
        if (model.ValidTo is { } to && to < model.ValidFrom) throw new BusinessRuleException("Valid-to must be after valid-from.");
        await using var db = await dbFactory.CreateAsync();
        var entity = model.Id == 0 ? db.FeePlans.Add(new FeePlan()).Entity
            : await db.FeePlans.FindAsync(model.Id) ?? throw new BusinessRuleException("Fee plan not found.");
        entity.Name = model.Name.Trim();
        entity.ActivityId = model.ActivityId;
        entity.Amount = Money.Round(model.Amount);
        entity.Frequency = model.Frequency;
        entity.DueDays = model.DueDays;
        entity.ValidFrom = model.ValidFrom;
        entity.ValidTo = model.ValidTo;
        entity.IsActive = model.IsActive;
        await db.SaveChangesAsync();
    }

    public async Task<List<RevenueAllocationRule>> GetAllocationRulesAsync()
    {
        await currentUser.EnsureAsync(Policies.SettingsManage);
        await using var db = await dbFactory.CreateAsync();
        return await db.RevenueAllocationRules.AsNoTracking().OrderByDescending(r => r.EffectiveFrom).ToListAsync();
    }

    /// <summary>
    /// Adds a new effective-dated rule. Existing rules are never edited, so allocations already generated keep
    /// the percentages that applied at the time (they are also snapshotted on each allocation line).
    /// </summary>
    public async Task AddAllocationRuleAsync(DateOnly effectiveFrom, decimal coachPct, decimal adminPct, string? notes)
    {
        await currentUser.EnsureAsync(Policies.SettingsManage);
        if (coachPct < 0 || adminPct < 0 || coachPct + adminPct > 100)
            throw new BusinessRuleException("Coach and admin percentages must total 100 or less.");
        if (string.IsNullOrWhiteSpace(notes)) throw new BusinessRuleException("Notes / approval is required.");
        await using var db = await dbFactory.CreateAsync();
        var latest = await db.RevenueAllocationRules.OrderByDescending(r => r.EffectiveFrom).FirstOrDefaultAsync();
        if (latest is not null && effectiveFrom <= latest.EffectiveFrom)
            throw new BusinessRuleException($"New rule must start after {latest.EffectiveFrom:dd-MMM-yyyy}.");
        if (latest is not null) latest.EffectiveTo = effectiveFrom.AddDays(-1);
        db.RevenueAllocationRules.Add(new RevenueAllocationRule
        {
            EffectiveFrom = effectiveFrom, CoachPercentage = coachPct, AdminPercentage = adminPct, Notes = notes
        });
        await db.SaveChangesAsync();
    }
}
