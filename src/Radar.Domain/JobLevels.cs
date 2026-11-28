using System.Text.RegularExpressions;

namespace Radar.Domain;

/// <summary>Seniority from the job title. Gold has no level field, so this is a title rule.</summary>
/// <remarks>
/// First match wins, most specific first: "Senior Engineering Manager" is Lead, "Staff Engineer" is
/// StaffPlus. A title without a seniority word is NotStated, never guessed as mid-level.
/// <para>
/// Lead and StaffPlus words count only in a technical title. Without that gate, every "Product Manager",
/// "Sales Manager" or "Staff Accountant" became Lead or StaffPlus: on 26 Nov 2026, 2,442 of 2,796 Lead
/// postings had no engineering role. Those titles now stay NotStated.
/// </para>
/// </remarks>
public static partial class JobLevels
{
    public static JobLevel FromTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return JobLevel.NotStated;
        if (InternRegex().IsMatch(title)) return JobLevel.Intern;
        var technical = TechnicalRegex().IsMatch(title) && !NonEngineeringRegex().IsMatch(title);
        if (technical && LeadRegex().IsMatch(title)) return JobLevel.Lead;
        if (technical && StaffRegex().IsMatch(title)) return JobLevel.StaffPlus;
        if (SeniorRegex().IsMatch(title)) return JobLevel.Senior;
        if (JuniorRegex().IsMatch(title)) return JobLevel.Junior;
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

    /// <summary>Words that make a title an engineering, data or technical one.</summary>
    [GeneratedRegex(@"\b(?:engineer(?:ing|s)?|developer|software|data|machine learning|ml|ai|platform|" +
                    @"infrastructure|security|devops|sre|reliability|cloud|architect(?:ure)?|scientist|" +
                    @"technical|technology|tech|qa|quality assurance|mobile|ios|android|front[- ]?end|back[- ]?end|" +
                    @"full[- ]?stack|it|systems?|network|database|analytics|programmer)\b", RegexOptions.IgnoreCase)]
    private static partial Regex TechnicalRegex();

    /// <summary>Business functions whose titles borrow technical words ("Sales Director, Data &amp; AI",
    /// "Product Manager, Developer Ecosystem"). Their manager and staff titles are not engineering levels.</summary>
    [GeneratedRegex(@"\b(?:sales|marketing|talent|recruit(?:ing|er)?|people|compensation|finance|legal|accounts?|" +
                    @"events?|communications|market|partner(?:s|ships?)?|revenue|sourcing|customer|business|hr|" +
                    @"product manager|product management|product marketing|leadership development)\b",
                    RegexOptions.IgnoreCase)]
    private static partial Regex NonEngineeringRegex();
}
