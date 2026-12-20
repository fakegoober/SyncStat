using System;

namespace SyncStat;

/// <summary>
/// someone SyncStat paused in Lightless. saved in the config before the pause is sent, and only removed once
/// lightless shows them unpaused, so nobody stays paused for good. holds no names.
/// </summary>
public sealed class LightlessPause
{
    /// <summary>your own lightless uid. other characters can use another account with the same people in it.</summary>
    public string Owner { get; set; } = "";
    public string LlUid { get; set; } = "";
    public string PsUid { get; set; } = "";
    public ulong EntityId { get; set; }
    public DateTime PausedUtc { get; set; }
    public DateTime ExpiresUtc { get; set; }
    public int Renewals { get; set; }
    public bool Confirmed { get; set; }
    public bool Releasing { get; set; }

    // not saved: the config only keeps public properties
    internal string Name { get; set; } = "";   // window only
    internal DateTime ConfirmedUtc { get; set; }
    internal DateTime ReleaseTriedUtc { get; set; }
    internal DateTime? NotSyncedSince { get; set; }
    internal bool ReapplyPending { get; set; }
}
