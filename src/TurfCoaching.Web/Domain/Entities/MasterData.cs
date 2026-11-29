using System.ComponentModel.DataAnnotations;
using TurfCoaching.Web.Domain.Enums;

namespace TurfCoaching.Web.Domain.Entities;

/// <summary>Financial category used in the main grid: Coach, Turf, Swimming Pool (configurable).</summary>
public class ActivityCategory
{
    public int Id { get; set; }
    [Required, StringLength(60)] public string Name { get; set; } = "";
    /// <summary>When true, the grid shows a searchable Student selector (Student Master) for the entry.</summary>
    public bool RequiresStudent { get; set; }
    public int SortOrder { get; set; }
    public bool IsActive { get; set; } = true;
    public List<CategoryDetailField> DetailFields { get; set; } = [];
}

/// <summary>Configurable second-level detail field definitions (e.g. Turf: Slot, Hours; Pool: Lane).</summary>
public class CategoryDetailField
{
    public int Id { get; set; }
    public int ActivityCategoryId { get; set; }
    public ActivityCategory? ActivityCategory { get; set; }
    [Required, StringLength(40)] public string FieldKey { get; set; } = "";
    [Required, StringLength(80)] public string Label { get; set; } = "";
    public DetailFieldType FieldType { get; set; } = DetailFieldType.Text;
    public bool IsRequired { get; set; }
    public int SortOrder { get; set; }
    public bool IsActive { get; set; } = true;
}

/// <summary>Sport / activity coached or played (Cricket, Football, Swimming, ...).</summary>
public class Activity
{
    public int Id { get; set; }
    [Required, StringLength(60)] public string Name { get; set; } = "";
    public bool IsActive { get; set; } = true;
}

public class Coach : AuditableEntity
{
    [StringLength(20)] public string CoachCode { get; set; } = "";
    [Required, StringLength(120)] public string CoachName { get; set; } = "";
    [Required, StringLength(15)] public string MobileNumber { get; set; } = "";
    [EmailAddress, StringLength(200)] public string? Email { get; set; }
    public int? SpecializationActivityId { get; set; }
    public Activity? SpecializationActivity { get; set; }
    public DateOnly JoiningDate { get; set; }
    public CompensationType CompensationType { get; set; } = CompensationType.RevenueShare;
    [Range(0, 99999999)] public decimal? BaseSalary { get; set; }
    /// <summary>Informational per-coach value; settlement calculation uses the effective-dated RevenueAllocationRule.</summary>
    [Range(0, 100)] public decimal? RevenueSharePercentage { get; set; }
    public CoachStatus Status { get; set; } = CoachStatus.Active;
    [StringLength(500)] public string? Remarks { get; set; }
}

public class Student : AuditableEntity
{
    [StringLength(20)] public string StudentCode { get; set; } = "";
    [Required, StringLength(120)] public string StudentName { get; set; } = "";
    [Required, StringLength(15)] public string MobileNumber { get; set; } = "";
    [EmailAddress, StringLength(200)] public string? Email { get; set; }
    public DateOnly? DateOfBirth { get; set; }
    public Gender Gender { get; set; }
    public int? ActivityId { get; set; }
    public Activity? Activity { get; set; }
    /// <summary>Current primary coach. History is kept in StudentCoachAssignment.</summary>
    public int? AssignedCoachId { get; set; }
    public Coach? AssignedCoach { get; set; }
    public DateOnly JoiningDate { get; set; }
    public int? FeePlanId { get; set; }
    public FeePlan? FeePlan { get; set; }
    /// <summary>Optional student-specific fee overriding the plan amount.</summary>
    [Range(0, 99999999)] public decimal? FeeAmountOverride { get; set; }
    public StudentStatus Status { get; set; } = StudentStatus.Active;
    [StringLength(500)] public string? Remarks { get; set; }

    // Guardian & notification preferences
    [StringLength(120)] public string? GuardianName { get; set; }
    [StringLength(15)] public string? GuardianMobile { get; set; }
    [EmailAddress, StringLength(200)] public string? GuardianEmail { get; set; }
    public NotificationRecipient NotificationRecipient { get; set; } = NotificationRecipient.Student;
    public ChannelPreference ChannelPreference { get; set; } = ChannelPreference.None;

    public List<StudentCoachAssignment> CoachAssignments { get; set; } = [];
    public List<ContactConsent> Consents { get; set; } = [];

    public int? AgeOn(DateOnly date)
    {
        if (DateOfBirth is not { } dob) return null;
        var age = date.Year - dob.Year;
        if (dob > date.AddYears(-age)) age--;
        return age;
    }
}

/// <summary>Effective-dated coach assignment history (used to attribute coach allocation by payment date).</summary>
public class StudentCoachAssignment : AuditableEntity
{
    public int StudentId { get; set; }
    public Student? Student { get; set; }
    public int CoachId { get; set; }
    public Coach? Coach { get; set; }
    public bool IsPrimary { get; set; } = true;
    public DateOnly EffectiveFrom { get; set; }
    public DateOnly? EffectiveTo { get; set; }
}

public class ContactConsent : AuditableEntity
{
    public int StudentId { get; set; }
    public Student? Student { get; set; }
    public NotificationChannel Channel { get; set; }
    [Required, StringLength(200)] public string ContactValue { get; set; } = "";
    public bool IsOptedIn { get; set; }
    public DateTime? OptedInAtUtc { get; set; }
    public DateTime? OptedOutAtUtc { get; set; }
    [StringLength(100)] public string? Source { get; set; }
}
