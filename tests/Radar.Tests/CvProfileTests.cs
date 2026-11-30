using System.Globalization;
using Radar.Domain;
using Xunit.Abstractions;

namespace Radar.Tests;

/// <summary>The reader against invented CVs with known answers (Fixtures/cvs.txt, see its first lines).</summary>
public class CvProfileTests(ITestOutputHelper output)
{
    public static readonly DateOnly Today = new(2026, 11, 30);

    public sealed record Labelled(string Id, string Split, double? Years, JobLevel Level, string? Title, string? Country, string Text);

    public static readonly IReadOnlyList<Labelled> All = File
        .ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "cvs.txt")).Replace("\r\n", "\n")
        .Split("\n### ").Skip(1).Where(b => char.IsAsciiDigit(b[0])).Select(block =>
        {
            var end = block.IndexOf('\n');
            var f = block[..end].Split('|', StringSplitOptions.TrimEntries);
            string? Value(int i) => f[i] == "-" ? null : f[i];
            return new Labelled(f[0], f[1], Value(2) is { } y ? double.Parse(y, CultureInfo.InvariantCulture) : null,
                Enum.Parse<JobLevel>(f[3]), Value(4), Value(5), block[(end + 1)..]);
        }).ToList();

    private Dictionary<string, (int Right, int Wrong, int Missed)> Score(string split)
    {
        var score = new Dictionary<string, (int Right, int Wrong, int Missed)>();
        void Add(string field, string id, object? expected, object? actual, bool right, bool missed)
        {
            var s = score.GetValueOrDefault(field);
            score[field] = right ? s with { Right = s.Right + 1 } : missed ? s with { Missed = s.Missed + 1 } : s with { Wrong = s.Wrong + 1 };
            if (!right) output.WriteLine($"{split} {id} {field}: expected {expected ?? "-"}, read {actual ?? "-"}");
        }
        foreach (var cv in All.Where(c => c.Split == split))
        {
            var p = CvProfileReader.Read(cv.Text, Today);
            Add("years", cv.Id, cv.Years, p.Years, cv.Years is null ? p.Years is null
                : p.Years is { } y && Math.Abs(y - cv.Years.Value) <= 0.5, cv.Years is not null && p.Years is null);
            Add("level", cv.Id, cv.Level, p.Level, cv.Level == p.Level, cv.Level != JobLevel.NotStated && p.Level == JobLevel.NotStated);
            Add("title", cv.Id, cv.Title, p.Title, string.Equals(cv.Title, p.Title, StringComparison.OrdinalIgnoreCase),
                cv.Title is not null && p.Title is null);
            Add("country", cv.Id, cv.Country, p.Country, cv.Country == p.Country, cv.Country is not null && p.Country is null);
        }
        foreach (var (field, s) in score)
            output.WriteLine($"{split} {field}: {s.Right} right, {s.Wrong} wrong, {s.Missed} missed of {s.Right + s.Wrong + s.Missed}");
        return score;
    }

    [Fact]
    public void Held_out_cvs() => Assert.All(Score("hold"), s => Assert.Equal((15, 0), (s.Value.Right, s.Value.Wrong)));

    [Fact]
    public void Fields_that_rank_postings_are_never_wrong_on_hard_cvs()
    {
        var score = Score("hard");
        Assert.Equal((0, 0), (score["level"].Wrong, score["country"].Wrong));   // missed is allowed, wrong is not
    }

    [Theory]
    [InlineData("Ho Chi Minh City, Vietnam", "Vietnam", true)]
    [InlineData("Hà Nội", "Vietnam", true)]
    [InlineData("Remote - USA", "United States", true)]
    [InlineData("Ukraine", "United Kingdom", false)]
    [InlineData(null, "Vietnam", false)]
    public void A_posting_is_in_a_country_when_its_location_says_so(string? location, string country, bool expected) =>
        Assert.Equal(expected, CvProfileReader.IsIn(location, country));

    [Fact]
    public void Level_years_and_country_move_postings_and_hide_none()
    {
        static double F(JobLevel cv, JobLevel job, double? years = null, string? country = null, string? at = null) =>
            Api.Services.CvFit.Factor(new Api.Services.CvPreferences(cv, years, country), job, at);
        Assert.Equal(1.2, F(JobLevel.Junior, JobLevel.Junior));
        Assert.Equal(0.6, F(JobLevel.Junior, JobLevel.Senior));
        Assert.Equal(1.0, F(JobLevel.Junior, JobLevel.NotStated));     // most postings: left alone
        Assert.Equal(1.0, F(JobLevel.NotStated, JobLevel.Lead));
        Assert.Equal(0.6, F(JobLevel.NotStated, JobLevel.Lead, years: 1));
        Assert.Equal(1.2, F(JobLevel.Junior, JobLevel.Senior, years: 6));   // typed years win over a title word
        Assert.Equal(1.15, F(JobLevel.NotStated, JobLevel.NotStated, country: "Vietnam", at: "Hanoi"));
    }

    [Fact]
    public void Development_cvs()
    {
        Assert.Equal(15, All.Count(c => c.Split == "dev"));
        Assert.Equal(15, All.Count(c => c.Split == "hold"));
        // Years stay silent for the one CV without a work heading (27).
        Assert.All(Score("dev"), s => Assert.Equal((s.Key == "years" ? 14 : 15, 0), (s.Value.Right, s.Value.Wrong)));
    }
}
