namespace IndustrialMonitoring.Api.Processing;

public enum SequenceKind
{
    /// <summary>First message of a device, or of a gateway session newer than the active one.</summary>
    NewSession,
    InOrder,
    /// <summary>One or more sequence numbers were skipped.</summary>
    Gap,
    /// <summary>Same session, but not newer than its last message: a duplicate, or a sample that arrived out of order.</summary>
    NotNewer,
    /// <summary>Another session, measured before the newest known sample: a delayed packet from before a gateway restart.</summary>
    OlderSession,
}

/// <summary>
/// Position in the message stream of one device: the active gateway session, its last sequence number and
/// the source time of the newest sample. Null session: nothing was received yet.
/// </summary>
public readonly record struct SequenceCursor(string? Session, long Sequence, DateTime? NewestSample);

/// <summary>
/// Classifies a message by gateway session and sequence number. A gap is an observation at the moment of
/// arrival, not proof of permanent loss: the sample may still arrive late, or the gateway may have
/// skipped it, or the backend rejected it.
///
/// Session IDs are random and say nothing about their order, so an unfamiliar ID alone never replaces the
/// active session. The source time decides: a restarted gateway measures later than its predecessor, a
/// delayed packet of any earlier session does not. No list of former sessions is needed. If a
/// gateway clock ran ahead, a decision can be wrong, but only until real time has caught up: the accepted
/// clock skew limits that to seconds, and the running session then takes over by itself.
/// </summary>
public static class SequenceTracker
{
    /// <summary>Upper bound for one gap, so a corrupt sequence number cannot distort the counters.</summary>
    public const long MaxGap = 100_000;

    public static (SequenceKind Kind, long Skipped) Observe(SequenceCursor active, string session, long sequence, DateTime timestamp)
    {
        if (session != active.Session)
            return (active.Session is null || active.NewestSample is null || timestamp > active.NewestSample ? SequenceKind.NewSession : SequenceKind.OlderSession, 0);
        if (sequence <= active.Sequence) return (SequenceKind.NotNewer, 0);
        var skipped = sequence - active.Sequence - 1;
        return skipped == 0 ? (SequenceKind.InOrder, 0) : (SequenceKind.Gap, Math.Min(skipped, MaxGap));
    }

    /// <summary>True when the message moves the cursor forward; false for everything that is history.</summary>
    public static bool Advances(this SequenceKind kind) => kind is not (SequenceKind.NotNewer or SequenceKind.OlderSession);
}
