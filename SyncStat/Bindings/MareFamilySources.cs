using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;

namespace SyncStat.Bindings;

// Binding maps. Every member named here is listed in README.md ("Binding map"); when a
// sync plugin updates and Status says "binding broken: ...", fix the name here and in
// the README, then bump TestedVersion.

/// <summary>
/// PlayerSync (InternalName MareSempiterne), verified on 1.15.6.4:
/// MareSynchronos.Plugin._host (IHost) → Services → MareSynchronos.PlayerData.Pairs.PairManager
/// → _allClientPairs (ConcurrentDictionary&lt;UserData, Pair&gt;) → Pair { LastAppliedApproximateVRAMBytes,
/// LastAppliedDataTris, LastAppliedDataBytes, IsVisible, IsPaused, IsDirectlyPaired, PlayerName, UserData.UID,
/// Address (game object address, used only to match characters paired in both plugins) }.
/// The VRAM/tris values live on Pair itself, so they survive an auto-pause.
/// </summary>
public sealed class PlayerSyncSource : SyncSource
{
    public override string Key => "playersync";
    public override string InternalName => "MareSempiterne";
    public override string TestedVersion => "1.15.6.4";

    private Getters? g;

    protected override object? Bind(object pluginInstance)
    {
        var host = Reflect.Read(pluginInstance, "_host");
        if (host == null) return null;
        var asm = pluginInstance.GetType().Assembly;
        var pmType = Reflect.TypeIn(asm, "MareSynchronos.PlayerData.Pairs.PairManager");
        var services = PluginLocator.Services(host);
        var pm = services.GetService(pmType);
        if (pm == null) return null;
        Reflect.Field(pmType, "_allClientPairs"); // validate now so a rename is reported at bind time
        Services = services;
        return pm;
    }

    protected override IEnumerable EnumeratePairs(object pairManager)
    {
        var dict = Reflect.Read(pairManager, "_allClientPairs") as IDictionary
                   ?? throw new BindingException("PairManager._allClientPairs is not a dictionary");
        return dict.Values;
    }

    protected override PairReading ReadPair(object pair)
    {
        g ??= new Getters(pair.GetType());
        var user = g.UserData(pair);
        g.Uid ??= user != null ? Reflect.Getter(user.GetType(), "UID") : null;
        return new PairReading(
            Uid: (user != null ? g.Uid!(user) as string : null) ?? "",
            Name: g.Name(pair) as string ?? "",
            Visible: g.Visible(pair) is true,
            Paused: g.Paused(pair) is true,
            Direct: g.Direct(pair) is true,
            VramBytes: Reflect.AsLong(g.Vram(pair)),
            EffectiveVramBytes: -1,
            Tris: Reflect.AsLong(g.Tris(pair)),
            TrisBeforeDecimation: -1,
            DataBytes: Reflect.AsLong(g.Bytes(pair)),
            Address: Reflect.AsLong(g.Address(pair))) { Raw = pair, User = user, PausedByThem = PausedByThem(g, pair) };
    }

    protected override void ResetGetters()
    {
        g = null;
        reapply = null;
    }

    private MethodInfo? reapply;

    /// <summary>
    /// ask PlayerSync to apply what it already has for this pair again (DuplicateGuard only, after Lightless let go).
    /// </summary>
    public void Reapply(object pair)
    {
        reapply ??= Reflect.Method(pair.GetType(), "ReapplyCachedData", typeof(bool));
        reapply.Invoke(pair, [true]);
    }

    /// <summary>did the other person pause you? PlayerSync can keep showing their old look then.</summary>
    private static bool PausedByThem(Getters g, object pair)
    {
        if (g.UserPair(pair) is not { } userPair) return false;
        g.OtherPermissions ??= Reflect.Getter(userPair.GetType(), "OtherPermissions");
        if (g.OtherPermissions(userPair) is not Enum permissions) return false;
        g.PausedFlag ??= (Enum)Enum.Parse(permissions.GetType(), "Paused");
        return permissions.HasFlag(g.PausedFlag);
    }

    private sealed class Getters(Type t)
    {
        public readonly Func<object, object?> UserData = Reflect.Getter(t, "UserData");
        public readonly Func<object, object?> Name = Reflect.Getter(t, "PlayerName");
        public readonly Func<object, object?> Visible = Reflect.Getter(t, "IsVisible");
        public readonly Func<object, object?> Paused = Reflect.Getter(t, "IsPaused");
        public readonly Func<object, object?> Direct = Reflect.Getter(t, "IsDirectlyPaired");
        public readonly Func<object, object?> Vram = Reflect.Getter(t, "LastAppliedApproximateVRAMBytes");
        public readonly Func<object, object?> Tris = Reflect.Getter(t, "LastAppliedDataTris");
        public readonly Func<object, object?> Bytes = Reflect.Getter(t, "LastAppliedDataBytes");
        public readonly Func<object, object?> Address = Reflect.Getter(t, "Address");
        public readonly Func<object, object?> UserPair = Reflect.Getter(t, "UserPair");
        public Func<object, object?>? Uid, OtherPermissions;
        public Enum? PausedFlag;
    }
}

/// <summary>
/// Lightless Sync (InternalName LightlessSync), verified on 3.3.3.0:
/// LightlessSync.Plugin._lifecycle (PluginLifecycle) → _host (IHost?) → Services
/// → LightlessSync.PlayerData.Pairs.PairManager.EnumeratePairs() (internal, lock-free snapshot)
/// → Pair { LastAppliedApproximateVRAMBytes, LastAppliedApproximateEffectiveVRAMBytes,
/// Triangles (PairTriangleMetrics { Active, BeforeDecimation }), LastAppliedDataBytes, IsVisible,
/// IsPaused, IsDirectlyPaired, PlayerName, UserData.UID, PlayerCharacter (game object address) }.
/// The values come from the pair's live handler, so they read -1 once a pair is paused.
/// </summary>
public sealed class LightlessSource : SyncSource
{
    public override string Key => "lightless";
    public override string InternalName => "LightlessSync";
    public override string TestedVersion => "3.3.3.0";

    private Getters? g;
    private System.Reflection.MethodInfo? enumerate;

    protected override object? Bind(object pluginInstance)
    {
        var lifecycle = Reflect.Read(pluginInstance, "_lifecycle")
                        ?? throw new BindingException("LightlessSync.Plugin._lifecycle is null");
        var host = Reflect.Read(lifecycle, "_host");
        if (host == null) return null;
        var asm = pluginInstance.GetType().Assembly;
        var pmType = Reflect.TypeIn(asm, "LightlessSync.PlayerData.Pairs.PairManager");
        var services = PluginLocator.Services(host);
        var pm = services.GetService(pmType);
        if (pm == null) return null;
        enumerate = Reflect.Method(pmType, "EnumeratePairs");
        assembly = asm;
        Services = services;
        return pm;
    }

    protected override IEnumerable EnumeratePairs(object pairManager)
        => enumerate!.Invoke(pairManager, null) as IEnumerable
           ?? throw new BindingException("PairManager.EnumeratePairs() returned null");

    protected override PairReading ReadPair(object pair)
    {
        g ??= new Getters(pair.GetType());
        var user = g.UserData(pair);
        g.Uid ??= user != null ? Reflect.Getter(user.GetType(), "UID") : null;
        var tri = g.Triangles(pair);
        if (tri != null && g.TriActive == null)
        {
            g.TriActive = Reflect.Getter(tri.GetType(), "Active");
            g.TriBefore = Reflect.Getter(tri.GetType(), "BeforeDecimation");
        }
        return new PairReading(
            Uid: (user != null ? g.Uid!(user) as string : null) ?? "",
            Name: g.Name(pair) as string ?? "",
            Visible: g.Visible(pair) is true,
            Paused: g.Paused(pair) is true,
            Direct: g.Direct(pair) is true,
            VramBytes: Reflect.AsLong(g.Vram(pair)),
            EffectiveVramBytes: Reflect.AsLong(g.VramEff(pair)),
            Tris: tri != null ? Reflect.AsLong(g.TriActive!(tri)) : -1,
            TrisBeforeDecimation: tri != null ? Reflect.AsLong(g.TriBefore!(tri)) : -1,
            DataBytes: Reflect.AsLong(g.Bytes(pair)),
            Address: Reflect.AsLong(g.Address(pair))) { Raw = pair, User = user };
    }

    protected override void ResetGetters()
    {
        g = null;
        enumerate = null;
        act = null;
        actFailed = false;
    }

    // ---- actions (DuplicateGuard only). same messages as Lightless's own pause button, plus an entry in
    // its list of timed auto-pauses so it resumes them by itself.

    private Assembly? assembly;
    private Actions? act;

    public void Pause(object userData)
    {
        var a = Act();
        a.PublishPause.Invoke(a.Mediator, [a.PauseCtor.Invoke([userData])]);
    }

    /// <summary>resume this pair. Lightless drops its timer for them too.</summary>
    public void Unpause(object userData)
    {
        var a = Act();
        a.PublishUnpause.Invoke(a.Mediator, [a.UnpauseCtor.Invoke([userData])]);
    }

    /// <summary>have Lightless resume this pair at that time. does nothing if it's set already.</summary>
    public void SetTimer(string uid, DateTime expiresUtc)
    {
        var a = Act();
        // read Current every time: Lightless swaps it when its file changes
        var current = a.Current(a.PerformanceConfig) ?? throw new BindingException("PlayerPerformanceConfigService.Current is null");
        var timers = Reflect.Prop(current.GetType(), "AutoPausedPlayers").GetValue(current) as ConcurrentDictionary<string, DateTime>
                     ?? throw new BindingException("PlayerPerformanceConfig.AutoPausedPlayers is not a ConcurrentDictionary<string, DateTime>");
        if (timers.TryGetValue(uid, out var set) && (set - expiresUtc).Duration() < TimeSpan.FromSeconds(1)) return;
        timers[uid] = expiresUtc;
        a.Save.Invoke(a.PerformanceConfig, null);
    }

    /// <summary>your own Lightless uid, or empty while it isn't connected.</summary>
    public string OwnUid()
    {
        try
        {
            var a = Act();
            return a.IsConnected(a.Api) is true ? a.Uid(a.Api) as string ?? "" : "";
        }
        catch (Exception ex)
        {
            if (!actFailed) Plugin.Log.Warning($"[lightless] pausing is not available: {ex.Message}");
            actFailed = true;
            return "";
        }
    }

    private bool actFailed;

    private Actions Act()
    {
        if (!Bound || Services == null || assembly == null) throw new BindingException("Lightless not bound");
        return act ??= new Actions(assembly, Services);
    }

    private sealed class Actions
    {
        public readonly object Mediator, PerformanceConfig, Api;
        public readonly ConstructorInfo PauseCtor, UnpauseCtor;
        public readonly MethodInfo PublishPause, PublishUnpause, Save;
        public readonly Func<object, object?> Current, IsConnected, Uid;

        public Actions(Assembly asm, IServiceProvider services)
        {
            object Service(string name) => services.GetService(Reflect.TypeIn(asm, name)) ?? throw new BindingException($"{name} not in services");
            Mediator = Service("LightlessSync.Services.Mediator.LightlessMediator");
            PerformanceConfig = Service("LightlessSync.LightlessConfiguration.PlayerPerformanceConfigService");
            Api = Service("LightlessSync.WebAPI.ApiController");

            var pauseType = Reflect.TypeIn(asm, "LightlessSync.Services.Mediator.PauseMessage");
            var unpauseType = Reflect.TypeIn(asm, "LightlessSync.Services.Mediator.UnpauseMessage");
            PauseCtor = UserDataCtor(pauseType);
            UnpauseCtor = UserDataCtor(unpauseType);
            var publish = Reflect.Method(Mediator.GetType(), "Publish", Type.MakeGenericMethodParameter(0));
            PublishPause = publish.MakeGenericMethod(pauseType);
            PublishUnpause = publish.MakeGenericMethod(unpauseType);
            Save = Reflect.Method(PerformanceConfig.GetType(), "Save");
            Current = Reflect.Getter(PerformanceConfig.GetType(), "Current");
            IsConnected = Reflect.Getter(Api.GetType(), "IsConnected");
            Uid = Reflect.Getter(Api.GetType(), "UID");
        }

        private static ConstructorInfo UserDataCtor(Type message)
            => Array.Find(message.GetConstructors(), c => c.GetParameters() is [{ ParameterType.Name: "UserData" }])
               ?? throw new BindingException($"{message.Name}(UserData) not found");
    }

    private sealed class Getters(Type t)
    {
        public readonly Func<object, object?> UserData = Reflect.Getter(t, "UserData");
        public readonly Func<object, object?> Name = Reflect.Getter(t, "PlayerName");
        public readonly Func<object, object?> Visible = Reflect.Getter(t, "IsVisible");
        public readonly Func<object, object?> Paused = Reflect.Getter(t, "IsPaused");
        public readonly Func<object, object?> Direct = Reflect.Getter(t, "IsDirectlyPaired");
        public readonly Func<object, object?> Vram = Reflect.Getter(t, "LastAppliedApproximateVRAMBytes");
        public readonly Func<object, object?> VramEff = Reflect.Getter(t, "LastAppliedApproximateEffectiveVRAMBytes");
        public readonly Func<object, object?> Triangles = Reflect.Getter(t, "Triangles");
        public readonly Func<object, object?> Bytes = Reflect.Getter(t, "LastAppliedDataBytes");
        public readonly Func<object, object?> Address = Reflect.Getter(t, "PlayerCharacter");
        public Func<object, object?>? Uid, TriActive, TriBefore;
    }
}
