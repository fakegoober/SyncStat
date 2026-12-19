using System;
using System.Collections;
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
        assembly = asm;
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
            Address: Reflect.AsLong(g.Address(pair))) { Raw = pair, User = user };
    }

    protected override void ResetGetters()
    {
        g = null;
        act = null;
    }

    // ---- Actions (DuplicateGuard only). They go through PlayerSync's own mediator, exactly
    // like its "Pause Pair → Pause for 30 minutes" menu, so PlayerSync keeps its own timer
    // (stored in its config) and unpauses by itself when it runs out.

    private Assembly? assembly;
    private Actions? act;

    /// <summary>Pause this pair in PlayerSync for 30 minutes (re-sending extends the timer).</summary>
    public void PauseThirtyMinutes(object userData)
    {
        var a = Act();
        var msg = a.PauseCtor.Invoke([userData, a.ReasonManual, a.Duration30]);
        a.PublishPause.Invoke(a.Mediator, [msg]);
    }

    /// <summary>Resume this pair in PlayerSync now.</summary>
    public void Unpause(object userData)
    {
        var a = Act();
        var msg = a.UnpauseCtor.Invoke([userData, false]);
        a.PublishUnpause.Invoke(a.Mediator, [msg]);
    }

    /// <summary>PlayerSync's own pending timed pauses: UID → when it will unpause.</summary>
    public IReadOnlyDictionary<string, DateTimeOffset>? PendingTimedPauses()
    {
        var a = Act();
        return a.GetPending.Invoke(a.ServerConfig, null) as IReadOnlyDictionary<string, DateTimeOffset>;
    }

    private Actions Act()
    {
        if (!Bound || Services == null || assembly == null) throw new BindingException("PlayerSync not bound");
        return act ??= new Actions(assembly, Services);
    }

    private sealed class Actions
    {
        public readonly object Mediator;
        public readonly object ServerConfig;
        public readonly ConstructorInfo PauseCtor;
        public readonly ConstructorInfo UnpauseCtor;
        public readonly MethodInfo PublishPause;
        public readonly MethodInfo PublishUnpause;
        public readonly MethodInfo GetPending;
        public readonly object ReasonManual;
        public readonly object Duration30;

        public Actions(Assembly asm, IServiceProvider services)
        {
            var mediatorType = Reflect.TypeIn(asm, "MareSynchronos.Services.Mediator.MareMediator");
            var serverType = Reflect.TypeIn(asm, "MareSynchronos.Services.ServerConfiguration.ServerConfigurationManager");
            var pauseType = Reflect.TypeIn(asm, "MareSynchronos.Services.Mediator.PauseMessage");
            var unpauseType = Reflect.TypeIn(asm, "MareSynchronos.Services.Mediator.UnPauseMessage");
            var reasonType = Reflect.TypeIn(asm, "MareSynchronos.MareConfiguration.Models.PauseReason");
            var durationType = Reflect.TypeIn(asm, "MareSynchronos.MareConfiguration.Models.PauseDuration");

            Mediator = services.GetService(mediatorType) ?? throw new BindingException("MareMediator not in services");
            ServerConfig = services.GetService(serverType) ?? throw new BindingException("ServerConfigurationManager not in services");
            var nullableDuration = typeof(Nullable<>).MakeGenericType(durationType);
            PauseCtor = Array.Find(pauseType.GetConstructors(), c =>
                        {
                            var p = c.GetParameters();
                            return p.Length == 3 && p[0].ParameterType.Name == "UserData" && p[1].ParameterType == reasonType && p[2].ParameterType == nullableDuration;
                        }) ?? throw new BindingException("PauseMessage(UserData, PauseReason, PauseDuration?) not found");
            var userType = PauseCtor.GetParameters()[0].ParameterType;
            UnpauseCtor = unpauseType.GetConstructor([userType, typeof(bool)])
                          ?? throw new BindingException("UnPauseMessage(UserData, bool) not found");
            var publish = Reflect.Method(mediatorType, "Publish", Type.MakeGenericMethodParameter(0));
            PublishPause = publish.MakeGenericMethod(pauseType);
            PublishUnpause = publish.MakeGenericMethod(unpauseType);
            GetPending = Reflect.Method(serverType, "GetPendingPausedPairUIDs");
            ReasonManual = Enum.Parse(reasonType, "Manual");
            Duration30 = Enum.Parse(durationType, "ThirtyMinutes");
        }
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
        public Func<object, object?>? Uid;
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
        reapply = null;
    }

    private MethodInfo? reapply;

    /// <summary>
    /// Ask Lightless to re-apply what it already has for this pair (Pair.ApplyLastReceivedData(forced)).
    /// Used only after PlayerSync let go of a character and Penumbra shows no collection on it.
    /// </summary>
    public void Reapply(object pair)
    {
        reapply ??= Reflect.Method(pair.GetType(), "ApplyLastReceivedData", typeof(bool));
        reapply.Invoke(pair, [true]);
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
