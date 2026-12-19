using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.ClientState.Objects.SubKinds;
using SyncStat.Bindings;

namespace SyncStat;

/// <summary>
/// Opt-in: when a character on screen is synced by both PlayerSync and Lightless, pause them in
/// PlayerSync for 30 minutes (PlayerSync's own timed pause) so only Lightless syncs them.
///
/// - Any pair type counts (direct, syncshell, Lightless zone sync): what matters is that both
///   plugins hold the same character and Lightless has actually applied their data.
/// - While Lightless keeps syncing them, the pause is renewed shortly before it runs out.
/// - If they are still around but Lightless stops syncing them (unpaired, paused, left the zone
///   sync), PlayerSync is resumed straight away, so you keep seeing them through PlayerSync.
/// - If they leave, PlayerSync's own timer resumes them within 30 minutes.
/// - If you resume someone yourself in PlayerSync, the guard leaves that person alone for the session.
///
/// Runs on the framework thread. Writes "dedupe" records (hashed keys only).
/// </summary>
public sealed class DuplicateGuard
{
    public static readonly TimeSpan PauseLength = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RenewWhenLeft = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan TimerGrace = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan ReapplyCheckAfter = TimeSpan.FromSeconds(8);
    private const int MaxPausesPerCheck = 3;

    public sealed class Managed
    {
        public required string PsUid { get; init; }
        public required string LlUid { get; init; }
        public required ulong EntityId { get; init; }
        public required string Name { get; init; }   // window only
        public DateTime PausedUtc { get; set; }
        public DateTime ExpiresUtc { get; set; }
        public int Renewals { get; set; }
        public int MissingStrikes { get; set; }
        public bool ConfirmedPaused { get; set; }
    }

    /// <summary>A character both plugins hold right now (shown in the window, acted on only when enabled).</summary>
    public sealed record Duplicate(string Name, string PsUid, string LlUid, bool PsPaused, bool LlApplied, string State);

    private readonly Configuration config;
    private readonly PlayerSyncSource ps;
    private readonly LightlessSource ll;
    private readonly PenumbraIpc penumbra;
    private readonly SampleWriter writer;
    private readonly Func<string, string> key;

    private readonly Dictionary<string, Managed> managed = new();
    private readonly HashSet<string> userResumed = new();
    private readonly Dictionary<string, int> sightings = new();
    private readonly List<(DateTime Due, string LlUid, ulong EntityId)> reapplyChecks = new();
    private DateTime nextCheck = DateTime.MinValue;

    public IReadOnlyCollection<Managed> ManagedPairs => managed.Values;
    public IReadOnlyList<Duplicate> Duplicates { get; private set; } = [];
    public IReadOnlyCollection<string> UserResumed => userResumed;
    public string Status { get; private set; } = "Starting…";
    public int PausedThisSession { get; private set; }

    public DuplicateGuard(Configuration config, PlayerSyncSource ps, LightlessSource ll, PenumbraIpc penumbra, SampleWriter writer, Func<string, string> key)
    {
        this.config = config;
        this.ps = ps;
        this.ll = ll;
        this.penumbra = penumbra;
        this.writer = writer;
        this.key = key;
    }

    /// <summary>Resume one managed pair in PlayerSync now and stop managing them this session.</summary>
    public void ResumeNow(string psUid)
    {
        if (!managed.TryGetValue(psUid, out var m)) return;
        var p = ps.Read()?.FirstOrDefault(r => r.Uid == psUid);
        if (p?.User != null) TryAct(() => ps.Unpause(p.User), "resume");
        managed.Remove(psUid);
        userResumed.Add(psUid);
        Log("resume-manual", m.PsUid);
    }

    public void Tick(DateTime now)
    {
        if (now < nextCheck) return;
        nextCheck = now + CheckEvery;

        if (!Plugin.ClientState.IsLoggedIn)
        {
            Status = "Waiting for you to log in.";
            return;
        }

        var psList = ps.Read();
        var llList = ll.Read();
        if (psList == null || llList == null)
        {
            // The Overview says why, for each plugin.
            Status = $"Waiting for {(psList != null ? "Lightless" : llList != null ? "PlayerSync" : "PlayerSync and Lightless")}.";
            sightings.Clear();
            return;
        }

        // Players on screen by address, to validate addresses and to find people again later.
        var players = new Dictionary<long, IPlayerCharacter>();
        var byEntity = new Dictionary<ulong, IPlayerCharacter>();
        foreach (var o in Plugin.ObjectTable)
        {
            if (o is IPlayerCharacter pc && o.ObjectIndex != 0)
            {
                players[(long)pc.Address] = pc;
                byEntity[pc.EntityId] = pc;
            }
        }

        static bool Applied(PairReading r) => r.VramBytes >= 0 || r.Tris >= 0 || r.DataBytes > 0;
        var llByUid = llList.Where(r => r.Uid.Length > 0).GroupBy(r => r.Uid).ToDictionary(g => g.Key, g => g.First());
        var llByAddr = llList.Where(r => r.Visible && r.Address != 0).GroupBy(r => r.Address).ToDictionary(g => g.Key, g => g.First());
        var psByUid = psList.Where(r => r.Uid.Length > 0).GroupBy(r => r.Uid).ToDictionary(g => g.Key, g => g.First());

        // What both hold right now (for the window).
        var dups = new List<Duplicate>();
        foreach (var p in psList)
        {
            if (!p.Visible || p.Address == 0 || !llByAddr.TryGetValue(p.Address, out var l)) continue;
            var state = managed.ContainsKey(p.Uid) ? "Paused by SyncStat"
                : userResumed.Contains(p.Uid) ? "Resumed by you; left alone"
                : p.Paused ? "Already paused in PlayerSync"
                : l.Paused ? "Paused in Lightless"
                : !Applied(l) ? "Lightless still applying"
                : config.PauseDuplicatesInPlayerSync ? "Pausing shortly" : "Would be paused (option is off)";
            dups.Add(new Duplicate(p.Name.Length > 0 ? p.Name : l.Name, p.Uid, l.Uid, p.Paused, Applied(l), state));
        }
        Duplicates = dups;

        // 1. Look after the pairs we paused. This runs even with the toggle off, so turning it off
        //    never strands anyone: we stop renewing and resume people Lightless no longer syncs.
        foreach (var m in managed.Values.ToList())
        {
            if (!psByUid.TryGetValue(m.PsUid, out var p))
            {
                managed.Remove(m.PsUid); // no longer paired in PlayerSync
                Log("forget-unpaired", m.PsUid);
                continue;
            }

            if (!p.Paused && !m.ConfirmedPaused)
            {
                // PlayerSync reports the pause after a server round trip; give it a moment.
                if (now - m.PausedUtc > TimeSpan.FromSeconds(30))
                {
                    managed.Remove(m.PsUid);
                    Log("pause-not-applied", m.PsUid);
                }
                continue;
            }
            m.ConfirmedPaused = true;

            if (!p.Paused)
            {
                // Resumed. Before the timer was due: that was you (or PlayerSync's UI) → leave them alone.
                if (now < m.ExpiresUtc - TimeSpan.FromMinutes(1))
                {
                    userResumed.Add(m.PsUid);
                    Log("user-resumed", m.PsUid);
                }
                else Log("expired", m.PsUid);
                managed.Remove(m.PsUid);
                continue;
            }

            var llOk = llByUid.TryGetValue(m.LlUid, out var l) && l.Visible && !l.Paused && Applied(l);
            var present = byEntity.ContainsKey(m.EntityId);

            if (llOk)
            {
                m.MissingStrikes = 0;
                if (config.PauseDuplicatesInPlayerSync && m.ExpiresUtc - now < RenewWhenLeft && p.User != null
                    && TryAct(() => ps.PauseThirtyMinutes(p.User), "renew"))
                {
                    m.ExpiresUtc = now + PauseLength;
                    m.Renewals++;
                    Log("renew", m.PsUid);
                }
            }
            else if (present)
            {
                // Still here, but Lightless is not syncing them any more: give PlayerSync back.
                if (++m.MissingStrikes >= 2 && p.User != null && TryAct(() => ps.Unpause(p.User), "release"))
                {
                    managed.Remove(m.PsUid);
                    Log("release-lightless-lost", m.PsUid);
                }
            }
            else if (now > m.ExpiresUtc + TimerGrace)
            {
                // Gone from the area and PlayerSync's timer should have fired by now. If PlayerSync
                // has no timer for them any more, resume them ourselves so nobody stays paused.
                var pending = Try(() => ps.PendingTimedPauses()?.ToDictionary(kv => kv.Key, kv => kv.Value));
                if (pending != null && !pending.ContainsKey(m.PsUid) && p.User != null && TryAct(() => ps.Unpause(p.User), "timer-fallback"))
                {
                    managed.Remove(m.PsUid);
                    Log("release-timer-missing", m.PsUid);
                }
            }
        }

        // 2. Re-apply check: once PlayerSync has let go, the character should carry Lightless's
        //    collection. If Penumbra shows none, ask Lightless to apply again.
        for (var i = reapplyChecks.Count - 1; i >= 0; i--)
        {
            var (due, llUid, entityId) = reapplyChecks[i];
            if (now < due) continue;
            reapplyChecks.RemoveAt(i);
            if (!byEntity.TryGetValue(entityId, out var pc) || !llByUid.TryGetValue(llUid, out var l) || l.Raw == null) continue;
            var coll = penumbra.CollectionFor(pc.ObjectIndex);
            if (coll is { Valid: true, IndividualSet: false } && TryAct(() => ll.Reapply(l.Raw), "reapply"))
                Log("lightless-reapply", llUid);
        }

        if (!config.PauseDuplicatesInPlayerSync)
        {
            sightings.Clear();
            Status = managed.Count > 0 ? $"Off. Still looking after {managed.Count} paused earlier." : "Off.";
            return;
        }

        // 3. New duplicates: seen in both on two checks in a row (avoids load-in races).
        var seen = new HashSet<string>();
        var pausedNow = 0;
        foreach (var p in psList)
        {
            if (!p.Visible || p.Paused || p.Address == 0 || p.User == null) continue;
            if (managed.ContainsKey(p.Uid) || userResumed.Contains(p.Uid)) continue;
            if (!llByAddr.TryGetValue(p.Address, out var l) || l.Paused || !Applied(l)) continue;
            if (!players.TryGetValue(p.Address, out var pc)) continue; // address must be a real player on screen

            seen.Add(p.Uid);
            sightings[p.Uid] = sightings.GetValueOrDefault(p.Uid) + 1;
            if (sightings[p.Uid] < 2 || pausedNow >= MaxPausesPerCheck) continue;

            if (!TryAct(() => ps.PauseThirtyMinutes(p.User), "pause")) continue;
            pausedNow++;
            PausedThisSession++;
            managed[p.Uid] = new Managed
            {
                PsUid = p.Uid,
                LlUid = l.Uid,
                EntityId = pc.EntityId,
                Name = p.Name.Length > 0 ? p.Name : l.Name,
                PausedUtc = now,
                ExpiresUtc = now + PauseLength,
            };
            reapplyChecks.Add((now + ReapplyCheckAfter, l.Uid, pc.EntityId));
            Log("pause", p.Uid);
        }
        foreach (var k in sightings.Keys.Where(k => !seen.Contains(k)).ToList()) sightings.Remove(k);

        Status = $"On. {managed.Count} paused by SyncStat, {dups.Count} nearby synced by both.";
    }

    private bool TryAct(Action a, string what)
    {
        try
        {
            a();
            return true;
        }
        catch (Exception ex)
        {
            var inner = ex is System.Reflection.TargetInvocationException { InnerException: { } ie } ? ie : ex;
            var action = what switch
            {
                "pause" => "pause a player in PlayerSync",
                "renew" => "renew a pause in PlayerSync",
                "reapply" => "reapply a player in Lightless",
                _ => "resume a player in PlayerSync",
            };
            Status = $"Unable to {action} ({inner.GetType().Name}: {inner.Message}).";
            Plugin.Log.Warning($"[dedupe] {Status}");
            return false;
        }
    }

    private static T? Try<T>(Func<T?> f) where T : class
    {
        try { return f(); }
        catch { return null; }
    }

    private void Log(string act, string uid)
    {
        Plugin.Log.Info($"[dedupe] {act} {key(uid)}");
        if (config.Enabled) writer.Write(new { t = "dedupe", ts = DateTime.UtcNow, act, pk = key(uid) });
    }
}
