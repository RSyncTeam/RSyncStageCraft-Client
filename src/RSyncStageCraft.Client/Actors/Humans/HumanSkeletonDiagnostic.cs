#if RSC_DEVELOPMENT
using RSyncStageCraft.Core.Appearance;

namespace RSyncStageCraft.Core.Actors.Humans;

/// <summary>
/// SK-1 (Debug only): what a phase-2 skeleton halt hands its diagnostic, on
/// the game thread, while the actor still exists and before the halt's
/// cleanup. <c>OwnershipLost</c> runs the baseline's ownership checks again
/// (null while the actor is still provably RSC's); the diagnostic calls it
/// around its Penumbra call. <c>UpdatesSinceApply</c> counts the updates since
/// the Glamourer apply.
/// </summary>
public sealed record HumanSkeletonDiagnosticTarget(nint Address, int GlobalIndex, int UpdatesSinceApply, Func<string?> OwnershipLost)
{
    /// <summary>Never the address.</summary>
    public override string ToString() => "SK-1 target";
}

/// <summary>
/// SK-1 (Debug only): pure text for the skeleton diagnostic line. For each
/// partial, by index, it names the resource the actor and the player loaded,
/// as the existing classifier describes the game path(s) the loaded file
/// serves in Penumbra's per-object map, with its kind (vanilla, redirected or
/// swapped); and whether the player's current partial equals the entry's
/// stored one. It names what was loaded, not why two sides differ: equal
/// descriptors do not prove equal contents, and an index is never a role.
/// Unmatched and unread facts stay explicit. Never a file-system path, a mod
/// name or any file's contents.
/// </summary>
public static class HumanSkeletonDiagnostic
{
    /// <summary>The line's lead, after the log prefix.</summary>
    public const string Lead = "skeleton diagnostic (SK-1";

    /// <summary>
    /// The line. <paramref name="actorFiles"/> and <paramref name="playerFiles"/>
    /// are each partial's resource file name in slot order (null for a slot
    /// with no resource), or null when not read; each map is Penumbra's
    /// per-object map for that side, or null with its note.
    /// <paramref name="playerSummary"/> is the player's current summary in the
    /// stored form, or null when not read.
    /// </summary>
    public static string Describe(int updatesSinceApply, IReadOnlyList<string> stored,
        IReadOnlyList<string?>? actorFiles, IReadOnlyList<AppearanceResourceEntry>? actorMap, string actorMapNote,
        IReadOnlyList<string?>? playerFiles, IReadOnlyList<AppearanceResourceEntry>? playerMap, string playerMapNote,
        IReadOnlyList<string>? playerSummary)
    {
        ArgumentNullException.ThrowIfNull(stored);
        ArgumentNullException.ThrowIfNull(actorMapNote);
        ArgumentNullException.ThrowIfNull(playerMapNote);
        var storedCount = stored.Count(line => line.StartsWith("skeleton ", StringComparison.Ordinal) && Index(line) is not null);
        var count = Math.Max(storedCount, Math.Max(actorFiles?.Count ?? 0, playerFiles?.Count ?? 0));
        var parts = new List<string>(count + 2)
        {
            FormattableString.Invariant(
                $"partials: actor {Count(actorFiles)}, player now {Count(playerFiles)}, entry {storedCount}"),
        };
        for (var index = 0; index < count; index++)
        {
            var actor = actorFiles is null ? "not read" : index < actorFiles.Count ? Loaded(actorFiles[index], actorMap) : "no partial";
            var player = playerFiles is null ? "not read" : index < playerFiles.Count ? Loaded(playerFiles[index], playerMap) : "no partial";
            parts.Add(FormattableString.Invariant($"partial {index}: actor {actor}; player now {player}, equal to the entry's {Equal(index, stored, playerSummary)}"));
        }
        parts.Add($"actor map {actorMapNote}; player map {playerMapNote}");
        return FormattableString.Invariant($"{Lead}; updates since the apply {updatesSinceApply}; it names what each side loaded, not why they differ): ") +
            string.Join("; ", parts) + ".";
    }

    /// <summary>
    /// One partial's loaded resource: the descriptors of the game paths its
    /// file serves in the map, each with its kind, sorted and joined with
    /// <c>" / "</c>; or what could not be established. A leading Penumbra
    /// <c>|…|</c> tag is removed before the lookup. A file-system name is never returned.
    /// </summary>
    public static string Loaded(string? fileName, IReadOnlyList<AppearanceResourceEntry>? map)
    {
        if (fileName is null)
            return "no resource";
        var name = WithoutTag(fileName);
        if (name.Length == 0)
            return "unnamed resource";
        if (map is not null)
        {
            var served = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var entry in map)
            {
                if (entry.ActualPath is null || entry.GamePaths is null || !SamePath(WithoutTag(entry.ActualPath), name))
                    continue;
                foreach (var gamePath in entry.GamePaths)
                    if (gamePath is not null && HumanPuppetT3Observations.IsSkeletonResource(gamePath))
                        served.Add($"{HumanPuppetT3Observations.Descriptor(gamePath)}, {HumanPuppetT3Observations.Kind(WithoutTag(entry.ActualPath), gamePath)}");
            }
            if (served.Count > 0)
                return string.Join(" / ", served);
        }
        if (HumanPuppetT3Observations.IsFileSystemPath(name))
            return map is null ? "redirected, map not read" : "redirected, not matched";
        // A game path by its own name: classified, but not confirmed by the map.
        return $"{HumanPuppetT3Observations.Descriptor(name)}, by name only, {(map is null ? "map not read" : "not matched")}";
    }

    /// <summary>The name after a leading <c>|…|</c> tag, when there is one.</summary>
    private static string WithoutTag(string name)
    {
        if (name.Length > 1 && name[0] == '|' && name.IndexOf('|', 1) is var close and > 0)
            return name[(close + 1)..];
        return name;
    }

    /// <summary>Equal ignoring case and the separator.</summary>
    private static bool SamePath(string left, string right) =>
        string.Equals(left.Replace('\\', '/'), right.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);

    /// <summary><c>yes</c> or <c>no</c> for the player's line against the entry's, or why neither.</summary>
    private static string Equal(int index, IReadOnlyList<string> stored, IReadOnlyList<string>? playerSummary)
    {
        var lead = FormattableString.Invariant($"skeleton {index}: ");
        var mine = stored.FirstOrDefault(line => line.StartsWith(lead, StringComparison.Ordinal));
        if (mine is null)
            return "no stored line";
        if (playerSummary is null)
            return "not read";
        var theirs = playerSummary.FirstOrDefault(line => line.StartsWith(lead, StringComparison.Ordinal));
        return theirs is null ? "no current line" : string.Equals(mine, theirs, StringComparison.Ordinal) ? "yes" : "no";
    }

    private static int? Index(string line)
    {
        var colon = line.IndexOf(": ", StringComparison.Ordinal);
        return colon > "skeleton ".Length && int.TryParse(line.AsSpan("skeleton ".Length, colon - "skeleton ".Length), out var index) ? index : null;
    }

    private static string Count(IReadOnlyList<string?>? files) =>
        files is null ? "not read" : files.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
#endif
