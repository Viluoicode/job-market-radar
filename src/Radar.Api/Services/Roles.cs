using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Radar.Infrastructure;

namespace Radar.Api.Services;

/// <summary>Accepts a role family as written ("Data Engineer"), as a slug ("data-engineer") or as an
/// unambiguous prefix ("backend"). Names come from the loaded <c>role_demands</c>.</summary>
public sealed partial class Roles(RadarDbContext db)
{
    public async Task<IReadOnlyList<string>> AllAsync(CancellationToken ct) =>
        await db.RoleDemands.Select(r => r.Role).Distinct().OrderBy(r => r).ToListAsync(ct);

    public async Task<RoleMatch> ResolveAsync(string? input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input)) return RoleMatch.All;
        var roles = await AllAsync(ct);
        var wanted = Slug(input);
        var exact = roles.Where(r => Slug(r) == wanted).ToList();
        var matches = exact.Count > 0 ? exact : roles.Where(r => Slug(r).StartsWith(wanted, StringComparison.Ordinal)).ToList();
        return matches.Count == 1 ? RoleMatch.Of(matches[0]) : RoleMatch.Unknown(input, roles);
    }

    public static string Slug(string value) => NonAlnum().Replace(value.ToLowerInvariant(), "-").Trim('-');

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NonAlnum();
}

public sealed record RoleMatch(bool Valid, string? Role, string? Error)
{
    public static readonly RoleMatch All = new(true, null, null);
    public static RoleMatch Of(string role) => new(true, role, null);

    public static RoleMatch Unknown(string input, IReadOnlyList<string> roles) =>
        new(false, null, $"Unknown or ambiguous role '{input}'. Known roles: {string.Join(", ", roles)}");
}
