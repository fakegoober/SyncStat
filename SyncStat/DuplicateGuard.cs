using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Interface.ImGuiNotification;
using SyncStat.Bindings;

namespace SyncStat;

/// <summary>
/// opt-in: when a character on screen is synced by both PlayerSync and Lightless, pause them in
/// Lightless for 30 minutes so only PlayerSync syncs them.
///
/// - any pair type counts. PlayerSync has to be showing them already.
/// - the pause is renewed while PlayerSync keeps syncing them.
/// - if they're still around but PlayerSync stops syncing them, Lightless is resumed and they're left
///   alone for 30 minutes. otherwise two tools could keep pausing each other.
/// - if they leave, the pause runs out. Lightless's own timer does that even without SyncStat, but it
///   tries only once, so SyncStat retries until Lightless shows them unpaused.
/// - if you resume someone yourself, they're left alone for the session.
/// - while SyncHook does the same, SyncStat hands its pauses over and does nothing.
///
/// runs on the framework thread. writes "dedupe" records (hashed keys only).
/// </summary>
public sealed class DuplicateGuard
{
    public static readonly TimeSpan PauseLength = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RenewWhenLeft = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan ConfirmWithin = TimeSpan.FromSeconds(30);
    // lightless drops a request it got no answer to after 20 s
    private static readonly TimeSpan RetryRelease = TimeSpan.FromSeconds(25);
    // lightless looks at its timers once a minute
    private static readonly TimeSpan TimerGrace = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan LostAfter = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LoadingLimit = TimeSpan.FromMinutes(2);
    // PlayerSync needs a moment after login before "not synced" means anything
    private static readonly TimeSpan SettleTime = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ForgetAfter = TimeSpan.FromDays(30);
    private const int MaxPausesPerCheck = 3;

    /// <summary>a character both plugins hold right now (window only).</summary>
    public sealed record Duplicate(string Name, string State);

    private readonly Configuration config;
    private readonly PlayerSyncSource ps;
    private readonly LightlessSource ll;
    private readonly SampleWriter writer;
    private readonly Func<string, string> key;

    private readonly SyncHookIpc syncHook = new();
    private bool told;

    /// <summary>SyncHook does this right now, so SyncStat doesn't.</summary>
    public bool LeftToSyncHook { get; private set; }
    public const string LeftText = "SyncHook handles this already.";

    private readonly List<LightlessPause> pauses;
    private readonly HashSet<string> userResumed = new();
    private readonly Dictionary<string, DateTime> leaveAloneUntil = new();
    private readonly Dictionary<string, int> sightings = new();
    private DateTime nextCheck = DateTime.MinValue;
    private DateTime? settledAt;
    private string owner = "";

    /// <summary>who is paused on the account in use, by Lightless uid.</summary>
    public IEnumerable<LightlessPause> ManagedPairs => pauses.Where(m => m.Owner == owner && !m.Releasing);
    public IReadOnlyList<Duplicate> Duplicates { get; private set; } = [];
    public IReadOnlyCollection<string> UserResumed => userResumed;
    public string Status { get; private set; } = "Starting…";
    public int PausedThisSession { get; private set; }

    public DuplicateGuard(Configuration config, PlayerSyncSource ps, LightlessSource ll, SampleWriter writer, Func<string, string> key)
    {
        this.config = config;
        this.ps = ps;
        this.ll = ll;
        this.writer = writer;
        this.key = key;
        pauses = config.LightlessPauses;
    }

    /// <summary>resume someone in Lightless now and leave them alone for the session.</summary>
    public void ResumeNow(string llUid)
    {
        if (ManagedPairs.FirstOrDefault(m => m.LlUid == llUid) is not { } m) return;
        userResumed.Add(llUid);
        Release(m, ll.Read()?.FirstOrDefault(r => r.Uid == llUid), DateTime.UtcNow, "resume-manual");
    }

    public void Tick(DateTime now)
    {
        if (now < nextCheck) return;
        nextCheck = now + CheckEvery;

        LeftToSyncHook = syncHook.Handles();
        if (!LeftToSyncHook) told = false;
        else if (config.PauseDuplicatesInLightless && !told)
        {
            told = true;
            Plugin.Notifications.AddNotification(new Notification
            {
                Title = "SyncStat", Type = NotificationType.Info,
                Content = "SyncHook already pauses players synced by both plugins, so SyncStat leaves it to SyncHook.",
            });
        }

        if (!Plugin.ClientState.IsLoggedIn)
        {
            settledAt = null;
            Wait("Waiting for you to log in.");
            return;
        }
        settledAt ??= now + SettleTime;

        var psList = ps.Read();
        var llList = ll.Read();
        // empty while lightless isn't connected. its pair states can't be trusted then
        owner = llList != null ? ll.OwnUid() : "";
        if (llList == null || owner.Length == 0)
        {
            Wait(psList == null ? "Waiting for PlayerSync and Lightless." : "Waiting for Lightless.");
            return;
        }

        var players = new Dictionary<long, IPlayerCharacter>();
        var entities = new HashSet<ulong>();
        foreach (var o in Plugin.ObjectTable)
        {
            if (o is IPlayerCharacter pc && o.ObjectIndex != 0)
            {
                players[(long)pc.Address] = pc;
                entities.Add(pc.EntityId);
            }
        }

        var llByUid = llList.Where(r => r.Uid.Length > 0).GroupBy(r => r.Uid).ToDictionary(g => g.Key, g => g.First());
        var llByAddr = llList.Where(r => r.Visible && r.Address != 0).GroupBy(r => r.Address).ToDictionary(g => g.Key, g => g.First());
        var psByUid = (psList ?? []).Where(r => r.Uid.Length > 0).GroupBy(r => r.Uid).ToDictionary(g => g.Key, g => g.First());

        // the ones being resumed stay here until that's done
        if (LeftToSyncHook)
            foreach (var m in pauses.Where(m => m.Owner == owner && !m.Releasing).ToList())
                if (syncHook.TakeOver(m))
                {
                    Log("left-to-synchook", m.PsUid);
                    Forget(m);
                }
        var on = config.PauseDuplicatesInLightless && !LeftToSyncHook;

        // this runs with the option off too, so turning it off never strands anyone
        foreach (var m in pauses.Where(m => m.Owner == owner).ToList())
            LookAfter(m, llByUid.GetValueOrDefault(m.LlUid), psByUid.GetValueOrDefault(m.PsUid), players, entities, now);

        var dups = new List<Duplicate>();
        var seen = new HashSet<string>();
        var pausedNow = 0;
        foreach (var p in psByUid.Values)
        {
            if (!p.Visible || p.Address == 0 || !players.TryGetValue(p.Address, out var pc) || !llByAddr.TryGetValue(p.Address, out var l)) continue;
            var name = p.Name.Length > 0 ? p.Name : l.Name;
            var mine = pauses.FirstOrDefault(m => m.Owner == owner && m.LlUid == l.Uid);
            var blocked = mine != null ? (mine.Releasing ? "Resuming in Lightless" : "Paused by SyncStat")
                : userResumed.Contains(l.Uid) ? "Resumed by you; left alone"
                : l.Paused ? "Already paused in Lightless"
                : LeftToSyncHook ? "Left to SyncHook"
                : p.Paused ? "Paused in PlayerSync"
                : p.PausedByThem ? "They paused you in PlayerSync"
                : !Synced(p) ? "PlayerSync still applying"
                : leaveAloneUntil.TryGetValue(l.Uid, out var until) && now < until ? "Left alone after PlayerSync stopped"
                : null;
            dups.Add(new Duplicate(name, blocked ?? (on ? "Pausing shortly" : "Would be paused (option is off)")));
            if (blocked != null || !on || l.User == null || l.Uid.Length == 0) continue;

            // seen on two checks in a row, to stay out of the way while people load in
            seen.Add(l.Uid);
            sightings[l.Uid] = sightings.GetValueOrDefault(l.Uid) + 1;
            if (sightings[l.Uid] < 2 || pausedNow >= MaxPausesPerCheck) continue;

            var pause = new LightlessPause
            {
                Owner = owner, LlUid = l.Uid, PsUid = p.Uid, EntityId = pc.EntityId, Name = name,
                PausedUtc = now, ExpiresUtc = now + PauseLength, ReapplyPending = true,
            };
            pauses.Add(pause);
            config.Save();
            if (!TryAct(() => ll.Pause(l.User), "pause a player"))
            {
                Forget(pause);
                break;
            }
            pausedNow++;
            PausedThisSession++;
            Log("pause", p.Uid);
        }
        Duplicates = dups;
        foreach (var k in sightings.Keys.Where(k => !seen.Contains(k)).ToList()) sightings.Remove(k);

        if (actError != null) Status = actError;
        else if (LeftToSyncHook) Status = LeftText;
        else if (psList == null) Status = "Waiting for PlayerSync.";
        else if (config.PauseDuplicatesInLightless) Status = $"On. {ManagedPairs.Count()} paused by SyncStat, {dups.Count} nearby synced by both.";
        else Status = pauses.Any(m => m.Owner == owner) ? $"Off. Still looking after {pauses.Count(m => m.Owner == owner)} paused earlier." : "Off.";
        actError = null;
    }

    private static bool Synced(PairReading p) => p.Visible && !p.Paused && !p.PausedByThem && p.DataBytes > 0;

    private void LookAfter(LightlessPause m, PairReading? l, PairReading? p, Dictionary<long, IPlayerCharacter> players, HashSet<ulong> entities, DateTime now)
    {
        // not in lightless's list. that can also mean it's still loading, so keep the record
        if (l == null)
        {
            if (now - m.ExpiresUtc > ForgetAfter)
            {
                Log("forget-unpaired", m.PsUid);
                Forget(m);
            }
            return;
        }
        if (m.Name.Length == 0) m.Name = p is { Name.Length: > 0 } ? p.Name : l.Name;

        if (!l.Paused)
        {
            var answerDue = now - m.PausedUtc > ConfirmWithin;
            if (m.Releasing)
            {
                if (!m.Confirmed && !answerDue) return;
                Log("released", m.PsUid);
            }
            else if (!m.Confirmed)
            {
                if (!answerDue) return;
                // in case the pause still arrives late
                if (l.User != null) TryAct(() => ll.Unpause(l.User), "resume a player");
                leaveAloneUntil[m.LlUid] = now + Cooldown;
                Log("pause-not-applied", m.PsUid);
            }
            else if (now < m.ExpiresUtc - TimeSpan.FromMinutes(1))
            {
                // the timer never fires early, so this was you
                userResumed.Add(m.LlUid);
                Log("user-resumed", m.PsUid);
            }
            else Log("expired", m.PsUid);
            Forget(m);
            return;
        }

        if (!m.Confirmed)
        {
            m.Confirmed = true;
            m.ConfirmedUtc = now;
            config.Save();
        }

        if (m.Releasing)
        {
            if (now - m.ReleaseTriedUtc > RetryRelease) Release(m, l, now, "release-retry");
            return;
        }

        if (now > m.ExpiresUtc + TimerGrace)
        {
            Release(m, l, now, "release-timer-missed");
            return;
        }

        var synced = p != null && Synced(p);
        if (synced && config.PauseDuplicatesInLightless && !LeftToSyncHook && m.ExpiresUtc - now < RenewWhenLeft)
        {
            m.ExpiresUtc = now + PauseLength;
            m.Renewals++;
            config.Save();
            Log("renew", m.PsUid);
        }
        // sets it after the pause or a renewal, and again if lightless lost it. once it's due it's lightless's turn
        if (now < m.ExpiresUtc) TryAct(() => ll.SetTimer(m.LlUid, m.ExpiresUtc), "set a pause timer");

        // lightless puts the character back to normal when it lets go, so PlayerSync has to apply again
        if (m.ReapplyPending && p?.Raw != null && now - m.ConfirmedUtc > TimeSpan.FromSeconds(3)
            && (!l.Visible || now - m.ConfirmedUtc > TimeSpan.FromSeconds(20)))
        {
            m.ReapplyPending = false;
            if (TryAct(() => ps.Reapply(p.Raw), "reapply a player", "PlayerSync")) Log("playersync-reapply", m.PsUid);
        }

        var present = entities.Contains(m.EntityId) || (p != null && players.ContainsKey(p.Address));
        if (synced || !present || now < settledAt)
        {
            m.NotSyncedSince = null;
            return;
        }
        m.NotSyncedSince ??= now;
        var loading = p is { Visible: true, Paused: false, PausedByThem: false };
        if (now - m.NotSyncedSince < (loading ? LoadingLimit : LostAfter)) return;
        leaveAloneUntil[m.LlUid] = now + Cooldown;
        Release(m, l, now, "release-playersync-lost");
    }

    /// <summary>ask Lightless to resume them. the record stays until Lightless shows them unpaused.</summary>
    private void Release(LightlessPause m, PairReading? l, DateTime now, string act)
    {
        m.Releasing = true;
        m.ReleaseTriedUtc = now;
        config.Save();
        if (l?.User != null) TryAct(() => ll.Unpause(l.User), "resume a player");
        Log(act, m.PsUid);
    }

    private void Forget(LightlessPause m)
    {
        pauses.Remove(m);
        config.Save();
    }

    private void Wait(string status)
    {
        Status = LeftToSyncHook ? LeftText : status;
        Duplicates = [];
        sightings.Clear();
        foreach (var m in pauses) m.NotSyncedSince = null;
    }

    private string? actError;

    private bool TryAct(Action a, string what, string where = "Lightless")
    {
        try
        {
            a();
            return true;
        }
        catch (Exception ex)
        {
            var inner = ex is System.Reflection.TargetInvocationException { InnerException: { } ie } ? ie : ex;
            actError = $"Unable to {what} in {where}. See the log with /xllog.";
            Plugin.Log.Warning($"[dedupe] Unable to {what} in {where} ({inner.GetType().Name}: {inner.Message}).");
            return false;
        }
    }

    private void Log(string act, string uid)
    {
        Plugin.Log.Info($"[dedupe] {act} {key(uid)}");
        if (config.Enabled) writer.Write(new { t = "dedupe", ts = DateTime.UtcNow, act, pk = key(uid) });
    }
}
