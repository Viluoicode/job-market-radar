using Radar.Domain;

namespace Radar.Loader;

public sealed record SkillParityResult(int Checked, int Mismatched, IReadOnlyList<string> Examples)
{
    public double MismatchShare => Checked == 0 ? 0 : (double)Mismatched / Checked;
}

/// <summary>
/// Runs Radar's .NET matcher over Gold postings and compares with the skills the pipeline found in Python. The
/// published regexes are the contract: if the two engines read one differently, CV skills and posting skills
/// stop meaning the same thing. A sample keeps it to a few seconds; the employer rule is applied as the
/// pipeline applies it.
/// </summary>
public static class SkillParity
{
    public const int Sample = 1000;

    public static SkillParityResult Check(GoldSnapshot snapshot)
    {
        if (snapshot.Dictionary.Count == 0) return new SkillParityResult(0, 0, []);
        var matcher = new SkillMatcher(snapshot.Dictionary.Select(d => d.ToDefinition()), compiled: true);
        var sample = snapshot.Jobs.OrderBy(j => j.GoldJobId, StringComparer.Ordinal).Take(Sample).ToList();
        var examples = new List<string>();
        var mismatched = 0;
        foreach (var job in sample)
        {
            var found = matcher.Find(job.Title, job.Description)
                .Where(s => !SkillMatcher.IsEmployerName(s, job.Company));
            var gold = job.Skills.Order(StringComparer.Ordinal);
            if (found.SequenceEqual(gold)) continue;
            mismatched++;
            if (examples.Count < 5)
                examples.Add($"{job.GoldJobId}: .NET [{string.Join(", ", found)}] vs Gold [{string.Join(", ", gold)}]");
        }
        return new SkillParityResult(sample.Count, mismatched, examples);
    }
}
