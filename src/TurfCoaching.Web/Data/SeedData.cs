using Microsoft.EntityFrameworkCore;
using TurfCoaching.Web.Domain.Entities;
using TurfCoaching.Web.Domain.Enums;

namespace TurfCoaching.Web.Data;

/// <summary>Lookup/configuration seed only (no transactional or personal data).</summary>
public static class SeedData
{
    public const int CoachCategoryId = 1;
    public const int TurfCategoryId = 2;
    public const int SwimmingPoolCategoryId = 3;

    private static readonly DateTime SeedTime = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public static void Apply(ModelBuilder b)
    {
        b.Entity<ActivityCategory>().HasData(
            new ActivityCategory { Id = CoachCategoryId, Name = "Coach", RequiresStudent = true, SortOrder = 1 },
            new ActivityCategory { Id = TurfCategoryId, Name = "Turf", SortOrder = 2 },
            new ActivityCategory { Id = SwimmingPoolCategoryId, Name = "Swimming Pool", SortOrder = 3 });

        b.Entity<CategoryDetailField>().HasData(
            new CategoryDetailField { Id = 1, ActivityCategoryId = TurfCategoryId, FieldKey = "slot", Label = "Time Slot", FieldType = DetailFieldType.TimeRange, SortOrder = 1 },
            new CategoryDetailField { Id = 2, ActivityCategoryId = TurfCategoryId, FieldKey = "hours", Label = "Hours", FieldType = DetailFieldType.Number, SortOrder = 2, IsActive = false },
            new CategoryDetailField { Id = 3, ActivityCategoryId = TurfCategoryId, FieldKey = "bookedBy", Label = "Booked By", FieldType = DetailFieldType.Text, SortOrder = 3, IsActive = false },
            new CategoryDetailField { Id = 4, ActivityCategoryId = SwimmingPoolCategoryId, FieldKey = "sessionType", Label = "Session Type", FieldType = DetailFieldType.Text, SortOrder = 1, IsActive = false },
            new CategoryDetailField { Id = 5, ActivityCategoryId = SwimmingPoolCategoryId, FieldKey = "persons", Label = "No. of Persons", FieldType = DetailFieldType.Number, SortOrder = 2 },
            new CategoryDetailField { Id = 6, ActivityCategoryId = SwimmingPoolCategoryId, FieldKey = "lane", Label = "Lane", FieldType = DetailFieldType.Text, SortOrder = 3, IsActive = false },
            new CategoryDetailField { Id = 7, ActivityCategoryId = TurfCategoryId, FieldKey = "persons", Label = "No. of Persons", FieldType = DetailFieldType.Number, SortOrder = 4 },
            new CategoryDetailField { Id = 8, ActivityCategoryId = SwimmingPoolCategoryId, FieldKey = "slot", Label = "Time Slot", FieldType = DetailFieldType.TimeRange, SortOrder = 0 });

        b.Entity<Activity>().HasData(
            new Activity { Id = 1, Name = "Cricket" },
            new Activity { Id = 2, Name = "Football" },
            new Activity { Id = 3, Name = "Swimming" },
            new Activity { Id = 4, Name = "Badminton" },
            new Activity { Id = 5, Name = "Tennis" },
            new Activity { Id = 6, Name = "Fitness" });

        // Confirmed rule: 34% coach, 6% admin of fees actually collected.
        b.Entity<RevenueAllocationRule>().HasData(new RevenueAllocationRule
        {
            Id = 1, EffectiveFrom = new DateOnly(2000, 1, 1), CoachPercentage = 34m, AdminPercentage = 6m,
            Basis = AllocationBasis.FeesCollected, Notes = "Confirmed baseline rule", CreatedAtUtc = SeedTime, CreatedBy = "seed"
        });

        b.Entity<NotificationSetting>().HasData(new NotificationSetting
        {
            Id = 1,
            AutomationEnabled = false,
            SendDelayMinutes = 30,
            MaxAttempts = 5,
            Language = "en",
            EmailSubjectTemplate = "Absence notice: {StudentName} – {SessionDate}",
            EmailBodyTemplate = "Dear {RecipientName},\n\n{StudentName} was marked absent for the {Activity} session with coach {CoachName} on {SessionDate} at {SessionTime}.\n\nPlease contact us if this is unexpected.\n\nRegards,\nTurf & Coaching Centre",
            WhatsAppTemplateName = "student_absence_notice",
            WhatsAppTemplateLanguage = "en"
        });
    }
}
