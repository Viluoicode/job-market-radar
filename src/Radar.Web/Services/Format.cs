using System.Globalization;

namespace Radar.Web.Services;

/// <summary>Number and date formats used across the site. Invariant culture: the build ships no
/// globalization data, and the audience reads English digit grouping.</summary>
public static class Format
{
    private static readonly CultureInfo C = CultureInfo.InvariantCulture;

    public static string Count(int value) => value.ToString("N0", C);

    public static string Pct(decimal value) => value.ToString(value >= 10 ? "0" : "0.#", C) + "%";

    public static string Date(DateOnly value) => value.ToString("d MMM yyyy", C);

    public static string Date(DateTimeOffset value) => value.UtcDateTime.ToString("d MMM yyyy", C);

    public static string ShortDate(DateOnly value) => value.ToString("d MMM", C);

    public static string Money(decimal value, string currency = "USD") =>
        (currency == "USD" ? "$" : currency + " ") + value.ToString("N0", C);

    /// <summary>$165K, for axis ticks and ranges where space is short.</summary>
    public static string MoneyShort(decimal value) =>
        value >= 1000 ? "$" + (value / 1000m).ToString("0.#", C) + "K" : "$" + value.ToString("0", C);

    public static string Salary(JobItem job)
    {
        if (job.SalaryMin is null && job.SalaryMax is null) return "";
        var currency = job.SalaryCurrency ?? "";
        var range = job.SalaryMin == job.SalaryMax || job.SalaryMax is null
            ? Money(job.SalaryMin ?? job.SalaryMax!.Value, currency)
            : $"{Money(job.SalaryMin!.Value, currency)}–{Money(job.SalaryMax.Value, currency)}";
        return job.SalaryInterval switch
        {
            "year" => range + " a year",
            "month" => range + " a month",
            "hour" => range + " an hour",
            _ => range,
        };
    }

    /// <summary>Level names as people say them.</summary>
    public static string Level(string level) => level switch
    {
        "Intern" => "Intern",
        "Junior" => "Junior",
        "Senior" => "Senior",
        "StaffPlus" => "Staff and above",
        "Lead" => "Lead or manager",
        _ => "Level not stated",
    };

    public static string RoleLower(string? role) => role is null ? "" : role.ToLowerInvariant();
}
