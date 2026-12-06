using System.Text.RegularExpressions;
using RSyncStageCraft.Core.Appearance;

namespace RSyncStageCraft.Core.Actors.Humans;

/// <summary>
/// BC7 brief r4, decision E1 (owner, 2026-12-06 07:29:01Z): the narrow
/// game-path list. Only gear and accessory diffuse or base-colour maps:
/// <c>chara/equipment/e####/texture/…_base.tex</c> or <c>…_d.tex</c>, and the
/// same under <c>chara/accessory/a####/texture/</c>. Never <c>chara/human/</c>,
/// and never an ID, normal, mask or specular map (their names end otherwise).
/// Lowercase only, as the game's paths are.
/// </summary>
public static class HumanBc7Eligibility
{
    private static readonly Regex GamePathPattern = new(
        @"\Achara/(?:equipment/e[0-9]{4}|accessory/a[0-9]{4})/texture/[a-z0-9_]+_(?:base|d)\.tex\z",
        RegexOptions.CultureInvariant | RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    /// <summary>True when <paramref name="gamePath"/> is on E1's list.</summary>
    public static bool IsEligibleGamePath(string? gamePath) => gamePath is not null && GamePathPattern.IsMatch(gamePath);

    /// <summary>
    /// The stored files a BC7 save may convert: each file whose
    /// <b>every</b> game path in <paramref name="paths"/> is eligible. A file
    /// also stored under any other game path (a mixed mapping) is not. The
    /// format and size are decided later, from the file's own header.
    /// </summary>
    public static IReadOnlySet<ContentHash> PathEligibleFiles(IReadOnlyList<HumanCataloguePath> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var eligible = new HashSet<ContentHash>();
        var mixed = new HashSet<ContentHash>();
        foreach (var path in paths)
        {
            if (path.Blob is not { } text || !ContentHash.TryParse(text, out var hash))
                continue;
            if (IsEligibleGamePath(path.GamePath))
                eligible.Add(hash);
            else
                mixed.Add(hash);
        }
        eligible.ExceptWith(mixed);
        return eligible;
    }
}
