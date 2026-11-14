#if RSC_DEVELOPMENT
using System.Text;

namespace RSyncStageCraft.Ui;

internal sealed record AppearanceDebugEntry(string Label, int Files, bool HasProfile);
internal sealed record AppearanceDebugLine(DateTimeOffset Time, string Text);
internal sealed record AppearanceDebugSnapshot(
    string LocalStatus, string SharedStatus, string? LocalStop, string? SharedStop,
    bool ActionPending, bool LocalBusy, bool SharedBusy, bool SharedAvailable,
    IReadOnlyList<AppearanceDebugEntry> Entries, IReadOnlyList<AppearanceDebugLine> Lines,
    AppearanceDebugLine? FirstStop, string? LastProblem);

/// <summary>In-memory UI observations only; no file, provider or game reads.</summary>
internal sealed class AppearanceDebugState
{
    internal const int HistoryLimit = 160;
    private readonly object gate = new();
    private readonly Queue<AppearanceDebugLine> lines = new();
    private readonly Func<DateTimeOffset> now;
    private AppearanceDebugLine? firstStop;
    private string? lastProblem;
    private int statusRequested;
    private AppearanceDebugSnapshot state = new("Waiting for a framework update.", "Shared host unavailable.", null, null,
        false, false, false, false, [], [], null, null);

    internal AppearanceDebugState(Func<DateTimeOffset>? now = null) => this.now = now ?? (() => DateTimeOffset.UtcNow);

    // Drawing only requests an observation. The framework thread publishes it;
    // a closed panel does not format or poll runner state every frame.
    internal void RequestStatus() => Interlocked.Exchange(ref statusRequested, 1);
    internal bool TakeStatusRequest() => Interlocked.Exchange(ref statusRequested, 0) != 0;

    internal void Record(string text)
    {
        lock (gate)
        {
            var line = new AppearanceDebugLine(now().ToUniversalTime(), text);
            if (firstStop is null && (text.Contains("STOP at ", StringComparison.Ordinal) ||
                text.Contains("CLEANUP FAILURE", StringComparison.Ordinal)))
                firstStop = line;
            if (text.Contains("STOP at ", StringComparison.Ordinal) || text.Contains("CLEANUP FAILURE", StringComparison.Ordinal) ||
                text.Contains(" refused:", StringComparison.OrdinalIgnoreCase) || text.Contains(" is not drawn:", StringComparison.Ordinal) ||
                text.Contains(" failed (", StringComparison.Ordinal))
                lastProblem = text;
            lines.Enqueue(line);
            while (lines.Count > HistoryLimit)
                lines.Dequeue();
        }
    }

    internal void Publish(string localStatus, string sharedStatus, string? localStop, string? sharedStop,
        bool actionPending, bool localBusy, bool sharedBusy, bool sharedAvailable)
    {
        lock (gate)
            state = state with { LocalStatus = localStatus, SharedStatus = sharedStatus, LocalStop = localStop,
                SharedStop = sharedStop, ActionPending = actionPending, LocalBusy = localBusy,
                SharedBusy = sharedBusy, SharedAvailable = sharedAvailable };
    }

    internal void Catalogue(IEnumerable<AppearanceDebugEntry> entries)
    {
        lock (gate)
            state = state with { Entries = entries.OrderBy(entry => entry.Label, StringComparer.OrdinalIgnoreCase).ToArray() };
    }

    internal AppearanceDebugSnapshot Snapshot()
    {
        lock (gate)
            return state with { Entries = state.Entries.ToArray(), Lines = lines.ToArray(), FirstStop = firstStop, LastProblem = lastProblem };
    }

    internal static string Report(AppearanceDebugSnapshot snapshot, string connectionState)
    {
        var report = new StringBuilder("RSC human appearance test (Debug)\n");
        report.AppendLine("Connection: " + connectionState);
        report.AppendLine("Times below are UTC; no access key or profile contents are included.");
        report.AppendLine("Local: " + snapshot.LocalStatus);
        report.AppendLine("Shared: " + snapshot.SharedStatus);
        report.AppendLine("Local STOP: " + (snapshot.LocalStop ?? "none"));
        report.AppendLine("Shared STOP: " + (snapshot.SharedStop ?? "none"));
        report.AppendLine("Last refusal/failure: " + (snapshot.LastProblem ?? "none"));
        if (snapshot.FirstStop is { } first)
            report.AppendLine($"First STOP: {first.Time:O} {first.Text}");
        report.AppendLine($"Recent events (last {HistoryLimit} at most):");
        foreach (var line in snapshot.Lines)
            report.AppendLine($"{line.Time:O} {line.Text}");
        return report.ToString();
    }
}
#endif
