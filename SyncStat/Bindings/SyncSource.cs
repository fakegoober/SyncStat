using System;
using System.Collections;
using System.Collections.Generic;

namespace SyncStat.Bindings;

/// <summary>One pair as the sync plugin sees it. -1 = not known / not applied yet.</summary>
public sealed record PairReading(
    string Uid,
    string Name,
    bool Visible,
    bool Paused,
    bool Direct,
    long VramBytes,
    long EffectiveVramBytes,
    long Tris,
    long TrisBeforeDecimation,
    long DataBytes,
    long Address)
{
    /// <summary>The plugin's own Pair object. Only the action helpers use it; never written out.</summary>
    public object? Raw { get; init; }

    /// <summary>The plugin's UserData object for this pair (needed to build pause messages).</summary>
    public object? User { get; init; }

    /// <summary>the other person paused you (PlayerSync only).</summary>
    public bool PausedByThem { get; init; }
}

/// <summary>
/// A binding to a Mare-family sync plugin's in-memory pair list. Reading is passive; the
/// only actions are the explicit helpers on the subclasses (used by DuplicateGuard). Rebinds
/// automatically when the other plugin reloads; on any missing member it records the
/// reason in <see cref="Status"/> and stops reading until the next rebind attempt.
/// </summary>
public abstract class SyncSource
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);

    public abstract string Key { get; }            // "playersync" / "lightless"
    public abstract string InternalName { get; }   // Dalamud InternalName
    public abstract string TestedVersion { get; }  // version the binding map was verified on

    public bool Bound { get; private set; }
    public string Status { get; private set; } = "Not connected yet.";
    public string? LoadedVersion { get; private set; }

    /// <summary>The plugin's service container while bound.</summary>
    public IServiceProvider? Services { get; protected set; }

    /// <summary>Increments on every successful bind; action helpers re-resolve when it changes.</summary>
    public int Generation { get; private set; }

    private object? boundInstance;
    private object? pairManager;
    private DateTime nextAttempt = DateTime.MinValue;

    /// <summary>Called on the framework thread. Returns null when unavailable.</summary>
    public IReadOnlyList<PairReading>? Read()
    {
        try
        {
            var found = PluginLocator.Find(InternalName);
            if (found == null)
            {
                Unbind("Not installed or not loaded.");
                return null;
            }

            if (!ReferenceEquals(found.Instance, boundInstance))
            {
                // First bind, or the plugin was reloaded/updated. While a retry is pending
                // keep the last status (e.g. the "binding broken" reason) visible.
                if (DateTime.UtcNow < nextAttempt) return null;
                if (boundInstance != null) Unbind("Reconnecting after the plugin reloaded.");
                LoadedVersion = found.Version?.ToString();
                pairManager = Bind(found.Instance);
                if (pairManager == null)
                {
                    Status = "Waiting for the plugin to finish starting.";
                    nextAttempt = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                    return null;
                }
                boundInstance = found.Instance;
                Bound = true;
                Generation++;
                Status = LoadedVersion == TestedVersion
                    ? "Connected."
                    : $"Connected. Version {LoadedVersion} is newer than the tested version {TestedVersion}; numbers may be off.";
            }

            var result = new List<PairReading>();
            foreach (var pair in EnumeratePairs(pairManager!))
            {
                if (pair != null) result.Add(ReadPair(pair));
            }
            return result;
        }
        catch (Exception ex)
        {
            var inner = ex is System.Reflection.TargetInvocationException { InnerException: { } ie } ? ie : ex;
            Unbind(inner is BindingException ? $"Not compatible with this version (binding broken: {inner.Message})." : $"Unable to read it ({inner.GetType().Name}: {inner.Message}).");
            nextAttempt = DateTime.UtcNow + RetryDelay;
            Plugin.Log.Warning($"[{Key}] {Status}");
            return null;
        }
    }

    public void Unbind(string why)
    {
        boundInstance = null;
        pairManager = null;
        Bound = false;
        Services = null;
        Status = why;
        ResetGetters();
    }

    /// <summary>Resolve and return the plugin's PairManager, or null if its host is not up yet.</summary>
    protected abstract object? Bind(object pluginInstance);

    protected abstract IEnumerable EnumeratePairs(object pairManager);

    protected abstract PairReading ReadPair(object pair);

    protected abstract void ResetGetters();
}
