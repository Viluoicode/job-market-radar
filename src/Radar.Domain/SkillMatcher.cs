using System.Text.RegularExpressions;

namespace Radar.Domain;

/// <summary>A skill as the pipeline publishes it in Gold <c>skill_dictionary</c>.</summary>
public sealed record SkillDefinition(string Name, string Category, string Pattern);

/// <summary>
/// Finds the pipeline's canonical skills in a text with the pipeline's own regexes, so a CV and a posting
/// agree on what "Kafka" means. Mirrors <c>extract_skills</c> in the pipeline: case-insensitive, the title
/// plus the first <see cref="TextLimit"/> characters of the text. The employer rule (a company's own product
/// is not a skill of its postings) needs a company and applies to postings only, see <see cref="IsEmployerName"/>.
/// </summary>
public sealed class SkillMatcher
{
    public const int TextLimit = 20_000;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);

    private readonly (string Name, Regex Regex)[] _skills;

    public SkillMatcher(IEnumerable<SkillDefinition> skills, bool compiled = false)
    {
        var options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | (compiled ? RegexOptions.Compiled : 0);
        _skills = skills.Select(s => (s.Name, new Regex(s.Pattern, options, Timeout))).ToArray();
    }

    public int Count => _skills.Length;

    /// <summary>Distinct canonical names in the title or the (truncated) text, ordered ordinally as the
    /// pipeline sorts them.</summary>
    public IReadOnlyList<string> Find(string? title, string? text)
    {
        var body = text is { Length: > TextLimit } ? text[..TextLimit] : text ?? "";
        var input = $"{title}\n{body}";
        return _skills.Where(s => s.Regex.IsMatch(input)).Select(s => s.Name).Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>The pipeline's <c>is_employer_name</c>: the skill is the hiring company's product (Databricks at
    /// Databricks, Elasticsearch at Elastic).</summary>
    public static bool IsEmployerName(string skill, string? company)
    {
        static string Key(string? value) => new((value ?? "").ToLowerInvariant().Where(char.IsAsciiLetterOrDigit).ToArray());
        var (s, c) = (Key(skill), Key(company));
        if (Math.Min(s.Length, c.Length) < 4) return false;
        return s.StartsWith(c, StringComparison.Ordinal) || c.StartsWith(s, StringComparison.Ordinal);
    }
}
