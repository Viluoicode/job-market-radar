using System.Globalization;
using System.Text.RegularExpressions;

namespace Radar.Domain;

/// <summary>What a CV says about the person's work, as far as rules can read it. Null (or NotStated) means the CV
/// does not say, never a guess. No name, contact detail or employer is kept.</summary>
/// <param name="Years">Years of work; <paramref name="YearsFrom"/> is "stated" (the CV names a number) or "dates"
/// (the months covered by its jobs, overlaps counted once).</param>
public sealed record CvProfile(double? Years, string? YearsFrom, JobLevel Level, string? Title, string? Country);

/// <summary>
/// Reads <see cref="CvProfile"/> from a CV's text, in English or Vietnamese, with rules. Measured on invented CVs with
/// known answers (tests/Radar.Tests/Fixtures/cvs.txt); see docs/cv-reading.md for the accuracy of each field.
/// </summary>
public static partial class CvProfileReader
{
    public static CvProfile Read(string text, DateOnly today)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => new Line(l, Fold(l))).ToList();
        var section = Section.Header;
        foreach (var line in lines)
        {
            if (Heading(line.Folded) is { } heading)
            {
                section = heading;
                line.Section = Section.Heading;
            }
            else
            {
                line.Section = section;
            }
        }
        // A CV without a work heading: everything outside the named other sections may be work.
        var hasWork = lines.Any(l => l.Section == Section.Work);
        bool IsWork(Line l) => l.Section == Section.Work || (!hasWork && l.Section == Section.Header);

        var jobs = new List<(int Line, int Start, int End)>();
        for (var i = 0; i < lines.Count; i++)
        {
            if (!IsWork(lines[i]) || LeaveRegex().IsMatch(lines[i].Folded) ||
                (i > 0 && LeaveRegex().IsMatch(lines[i - 1].Folded) && lines[i - 1].Folded.Length < 30)) continue;
            foreach (Match m in RangeRegex().Matches(lines[i].Folded))
                if (Months(m, today) is { } range)
                    jobs.Add((i, range.Start, range.End));
        }

        // A number in the opening lines is about the person; further down it is as often about a product or a team.
        // Dates count only under a work heading: without one, study and projects were added (hard set, docs).
        double? years = null;
        string? from = null;
        if (lines.Where(l => l.Section == Section.Header).Take(12).Select(l => Stated(l.Folded)).FirstOrDefault(y => y is not null) is { } stated)
            (years, from) = (stated, "stated");
        else if (hasWork && jobs.Count > 0)
            (years, from) = (Math.Round(Union(jobs) / 12.0, 1), "dates");

        string? title = null;
        if (jobs.Count > 0)
        {
            var latest = jobs.OrderByDescending(j => j.End).ThenByDescending(j => j.Start).First();
            title = TitleNear(lines, latest.Line);
        }
        title ??= lines.Take(4).Where(l => l.Section == Section.Header).Select(l => TitleIn(l, headline: true))
            .FirstOrDefault(t => t is not null);

        return new CvProfile(years, from, Level(title), title, Country(lines));
    }

    private sealed class Line(string text, string folded)
    {
        public string Text => text;
        public string Folded => folded;
        public Section Section { get; set; }
    }

    private enum Section { Header, Work, Other, Heading }

    private static readonly HashSet<string> WorkHeadings =
    [
        "experience", "work experience", "professional experience", "working experience", "relevant experience",
        "employment", "employment history", "work history", "career history", "career", "experiencia",
        "experience professionnelle", "berufserfahrung", "kinh nghiem", "kinh nghiem lam viec", "qua trinh lam viec",
        "kinh nghiem chuyen mon",
    ];

    private static readonly HashSet<string> OtherHeadings =
    [
        "education", "academic background", "education and training", "qualifications", "hoc van", "trinh do hoc van",
        "qua trinh hoc tap", "projects", "personal projects", "side projects", "du an", "du an ca nhan", "skills",
        "technical skills", "ky nang", "certificates", "certifications", "chung chi", "languages", "ngoai ngu", "awards",
        "publications", "interests", "so thich", "volunteering", "references", "hoat dong", "courses",
    ];

    private static readonly HashSet<string> HeaderHeadings =
        ["summary", "profile", "objective", "about me", "about", "muc tieu", "muc tieu nghe nghiep", "tom tat", "gioi thieu"];

    private static Section? Heading(string folded)
    {
        var name = folded.Trim(' ', ':', '-', '.', '_', '|');
        if (WorkHeadings.Contains(name)) return Section.Work;
        if (OtherHeadings.Contains(name)) return Section.Other;
        return HeaderHeadings.Contains(name) ? Section.Header : null;
    }

    // ---- years

    private static readonly string[] Numbers =
        ["zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve"];

    /// <summary>"6 years of experience", "12+ years", "three years of experience", "1,5 nam kinh nghiem".</summary>
    private static double? Stated(string folded)
    {
        if (StatedRegex().Match(folded) is not { Success: true } m) return null;
        var value = m.Groups["n"].Value.Replace(',', '.');
        var word = Array.IndexOf(Numbers, value);
        var years = word >= 0 ? word : double.Parse(value, CultureInfo.InvariantCulture);
        return years <= 50 ? years : null;
    }

    private static (int Start, int End)? Months(Match m, DateOnly today)
    {
        var now = today.Year * 12 + today.Month;   // one past the current month: ranges include their last month
        var start = Point(m.Groups["a"].Value, end: false);
        var end = m.Groups["now"].Success ? now : Point(m.Groups["b"].Value, end: true);
        if (start is null || end is null) return null;
        if (end > now) end = now;
        return end > start && end - start <= 50 * 12 ? (start.Value, end.Value) : null;
    }

    /// <summary>Months since year 0. A year alone is its middle, so a range of two years is not a year too long.</summary>
    private static int? Point(string text, bool end)
    {
        var year = YearRegex().Match(text);
        if (!year.Success) return null;
        var y = int.Parse(year.Value, CultureInfo.InvariantCulture);
        var rest = text.Remove(year.Index, 4);
        var name = MonthNameRegex().Match(rest);
        var month = name.Success ? Array.IndexOf(MonthNames, name.Value[..3]) + 1
            : Regex.Match(rest, @"\d{1,2}") is { Success: true } d ? int.Parse(d.Value, CultureInfo.InvariantCulture) : 0;
        if (month is < 0 or > 12) return null;
        if (month == 0) return y * 12 + 6;
        return y * 12 + month - 1 + (end ? 1 : 0);
    }

    private static int Union(List<(int Line, int Start, int End)> ranges)
    {
        int total = 0, reached = 0;
        foreach (var (_, start, end) in ranges.OrderBy(r => r.Start))
        {
            total += Math.Max(0, end - Math.Max(start, reached));
            reached = Math.Max(reached, end);
        }
        return total;
    }

    // ---- title and level

    private static string? TitleNear(List<Line> lines, int at)
    {
        foreach (var i in new[] { at, at - 1, at - 2, at + 1 })
            if (i >= 0 && i < lines.Count && lines[i].Section is not (Section.Heading or Section.Other) &&
                TitleIn(lines[i], headline: false) is { } title)
                return title;
        return null;
    }

    private static string? TitleIn(Line line, bool headline)
    {
        // Folding keeps every position, so the pieces can be cut from the original text.
        var pieces = new List<(int Start, int Length)>();
        var at = 0;
        foreach (Match cut in CutRegex().Matches(line.Folded))
        {
            pieces.Add((at, cut.Index - at));
            at = cut.Index + cut.Length;
        }
        pieces.Add((at, line.Folded.Length - at));
        foreach (var (start, length) in pieces)
        {
            var folded = line.Folded.Substring(start, length);
            if (!TitleWordRegex().IsMatch(folded) || Regex.IsMatch(folded, @"\d") || folded.Contains('@')) continue;
            var title = line.Text.Substring(start, length).Trim(' ', '.', '•', '*', '\t');
            if (title.Length == 0 || !(char.IsUpper(title[0]) || char.IsLower(title[0]) && char.IsUpper(title.ElementAtOrDefault(1)))) continue;
            if (title.Split(' ').Length > 6) continue;
            if (headline && title.EndsWith('.')) continue;
            return title;
        }
        return null;
    }

    private static JobLevel Level(string? title)
    {
        if (title is null) return JobLevel.NotStated;
        var level = JobLevels.FromTitle(title);
        if (level != JobLevel.NotStated) return level;
        var folded = Fold(title);
        if (Regex.IsMatch(folded, @"\bthuc tap\b")) return JobLevel.Intern;
        if (Regex.IsMatch(folded, @"\btruong (?:nhom|phong)\b")) return JobLevel.Lead;
        return Regex.IsMatch(folded, @"\bcao cap\b") ? JobLevel.Senior : JobLevel.NotStated;
    }

    // ---- country

    private static readonly (string Country, string[] Names)[] Places =
    [
        ("Vietnam", ["vietnam", "viet nam", "ho chi minh", "hcm", "tp.hcm", "tphcm", "hcmc", "saigon", "ha noi", "hanoi", "da nang",
                     "danang", "can tho", "hai phong", "dong nai", "binh duong", "hue"]),
        ("United States", ["united states", "usa", "u.s.a", "u.s.", "new york", "san francisco", "seattle", "austin", "boston", "chicago"]),
        ("United Kingdom", ["united kingdom", "uk", "england", "scotland", "london", "manchester", "edinburgh"]),
        ("Germany", ["germany", "deutschland", "berlin", "munich", "hamburg", "frankfurt", "cologne"]),
        ("France", ["france", "paris", "lyon"]), ("Spain", ["spain", "madrid", "barcelona"]),
        ("Portugal", ["portugal", "lisbon", "porto"]), ("Italy", ["italy", "milan", "rome"]),
        ("Netherlands", ["netherlands", "amsterdam", "utrecht", "rotterdam"]), ("Belgium", ["belgium", "brussels"]),
        ("Ireland", ["ireland", "dublin"]), ("Switzerland", ["switzerland", "zurich", "geneva"]),
        ("Austria", ["austria", "vienna"]), ("Poland", ["poland", "warsaw", "krakow", "wroclaw"]),
        ("Sweden", ["sweden", "stockholm"]), ("Norway", ["norway", "oslo"]), ("Denmark", ["denmark", "copenhagen"]),
        ("Finland", ["finland", "helsinki"]), ("Romania", ["romania", "bucharest"]), ("Ukraine", ["ukraine", "kyiv"]),
        ("India", ["india", "bengaluru", "bangalore", "hyderabad", "pune", "mumbai", "delhi"]),
        ("Singapore", ["singapore"]), ("Japan", ["japan", "tokyo", "osaka"]), ("South Korea", ["south korea", "seoul"]),
        ("Thailand", ["thailand", "bangkok"]), ("Malaysia", ["malaysia", "kuala lumpur"]), ("Indonesia", ["indonesia", "jakarta"]),
        ("Philippines", ["philippines", "manila"]), ("Australia", ["australia", "sydney", "melbourne"]),
        ("New Zealand", ["new zealand", "auckland"]), ("Canada", ["canada", "toronto", "vancouver", "montreal"]),
        ("Brazil", ["brazil", "sao paulo"]), ("Mexico", ["mexico"]), ("Israel", ["israel", "tel aviv"]),
        ("United Arab Emirates", ["united arab emirates", "uae", "dubai"]),
    ];

    public static IReadOnlyList<string> Countries { get; } = Places.Select(p => p.Country).Order(StringComparer.Ordinal).ToList();

    /// <summary>Whether a posting's location names the country or one of its known cities.</summary>
    public static bool IsIn(string? location, string country) => location is not null &&
        Places.FirstOrDefault(p => p.Country == country).Names is { } names && names.Any(n => Names(Fold(location), n));

    private static bool Names(string folded, string place) =>
        Regex.IsMatch(folded, $@"(?<![a-z0-9]){Regex.Escape(place)}(?![a-z0-9])");

    /// <summary>The first place named in the first lines: where the person is, not where an employer was.</summary>
    private static string? Country(List<Line> lines)
    {
        foreach (var line in lines.TakeWhile(l => l.Section == Section.Header).Take(6))
            foreach (var (country, names) in Places)
                if (names.Any(n => Names(line.Folded, n)))
                    return country;
        return null;
    }

    // ---- text

    private const string Accents = "àáảãạăằắẳẵặâầấẩẫậ|a;èéẻẽẹêềếểễệë|e;ìíỉĩịîï|i;òóỏõọôồốổỗộơờớởỡợö|o;ùúủũụưừứửữựûü|u;ỳýỷỹỵ|y;đ|d;ç|c;ñ|n;–—−|-;’‘|'";
    private static readonly Dictionary<char, char> Folds = Accents.Split(';')
        .SelectMany(g => g.Split('|') is [var from, var to] ? from.Select(c => (c, to[0])) : []).ToDictionary(x => x.c, x => x.Item2);

    /// <summary>Lower case without accents, every character in its place.</summary>
    public static string Fold(string text) => string.Create(text.Length, text, (span, source) =>
    {
        for (var i = 0; i < source.Length; i++)
        {
            var c = char.ToLowerInvariant(source[i]);
            span[i] = Folds.GetValueOrDefault(c, c);
        }
    });

    private static readonly string[] MonthNames = ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"];

    private const string MonthName = @"(?:jan|feb|mar|apr|may|jun|jul|aug|sep|oct|nov|dec)[a-z]*\.?";
    private const string DatePoint = @"(?:" + MonthName + @"\s+(?:\d{1,2},\s*)?|(?:thang\s*|t)?\d{1,2}\s*[/.]\s*)?(?:19|20)\d\d(?:\s*[-/]\s*(?:0[1-9]|1[0-2])(?!\d))?";

    [GeneratedRegex(@"(?<![\d/.])(?<a>" + DatePoint + @")\s*(?:-|to|until|den|~)\s*(?:(?<now>present|now|current|today|nay|hien tai|hien nay|heute)|(?<b>" + DatePoint + @"))(?![\d/])")]
    private static partial Regex RangeRegex();

    [GeneratedRegex(@"(?:19|20)\d\d")]
    private static partial Regex YearRegex();

    [GeneratedRegex(MonthName)]
    private static partial Regex MonthNameRegex();

    [GeneratedRegex(@"(?<![\w.,])(?<n>\d{1,2}(?:[.,]\d)?|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve)\s*\+?\s*(?:years?|yrs?|nam)'?\s+(?:of\s+)?(?:[a-z-]+\s+){0,3}?(?:experience|kinh nghiem)")]
    private static partial Regex StatedRegex();

    [GeneratedRegex(@"\b(?:parental leave|maternity|paternity|career break|sabbatical|nghi thai san)\b")]
    private static partial Regex LeaveRegex();

    /// <summary>Where one piece of a line ends: separators, brackets, dates, "at".</summary>
    [GeneratedRegex(@"\s*(?:" + DatePoint + @"\s*(?:-|to|until|den|~)\s*(?:present|now|current|today|nay|hien tai|hien nay|heute|" + DatePoint + @")|\||,|;|:|\(|\)|\s-\s|\sat\s|\stai\s|\t)\s*")]
    private static partial Regex CutRegex();

    [GeneratedRegex(@"\b(?:engineer|developer|analyst|scientist|manager|lead|architect|designer|tester|intern|administrator|consultant|specialist|director|head of|programmer|researcher|officer|devops|sre|ky su|lap trinh vien|chuyen vien|nhan vien|truong nhom|truong phong|thuc tap sinh|kiem thu vien)\b")]
    private static partial Regex TitleWordRegex();
}
