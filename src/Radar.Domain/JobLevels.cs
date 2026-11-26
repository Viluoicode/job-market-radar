using System.Text.RegularExpressions;

namespace Radar.Domain;

/// <summary>Seniority from the job title. Gold has no level field, so this is a title rule.</summary>
/// <remarks>
/// First match wins, most specific first: "Senior Engineering Manager" is Lead, "Staff Engineer" is
/// StaffPlus. A title without a seniority word is NotStated, never guessed as mid-level.
/// </remarks>
public static partial class JobLevels
{
    private static readonly (JobLevel Level, Regex Pattern)[] Rules =
    [
        (JobLevel.Intern, InternRegex()),
        (JobLevel.Lead, LeadRegex()),
        (JobLevel.StaffPlus, StaffRegex()),
        (JobLevel.Senior, SeniorRegex()),
        (JobLevel.Junior, JuniorRegex()),
    ];

    public static JobLevel FromTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return JobLevel.NotStated;
        foreach (var (level, pattern) in Rules)
            if (pattern.IsMatch(title)) return level;
        return JobLevel.NotStated;
    }

    [GeneratedRegex(@"\b(?:intern(?:ship)?|praktikum|werkstudent|working student|apprentice)\b", RegexOptions.IgnoreCase)]
    private static partial Regex InternRegex();

    [GeneratedRegex(@"\b(?:lead|manager|head of|director|vp|vice president|chief)\b", RegexOptions.IgnoreCase)]
    private static partial Regex LeadRegex();

    [GeneratedRegex(@"\b(?:staff|principal|distinguished|fellow)\b", RegexOptions.IgnoreCase)]
    private static partial Regex StaffRegex();

    [GeneratedRegex(@"\b(?:senior|sr\.?|iii|level 3)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SeniorRegex();

    [GeneratedRegex(@"\b(?:junior|jr\.?|entry[- ]level|graduate|new grad|associate|i)\b(?! ?/)", RegexOptions.IgnoreCase)]
    private static partial Regex JuniorRegex();
}
