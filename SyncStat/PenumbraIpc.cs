using System;
using System.Collections.Generic;
using Dalamud.Plugin.Ipc;
using Newtonsoft.Json.Linq;

namespace SyncStat;

/// <summary>
/// The few Penumbra IPC calls the probe uses, by label (no Penumbra.Api package needed).
/// All are read-only queries, except the mod reload and the redraw after textures were
/// compressed. Call on the framework thread.
/// </summary>
public sealed class PenumbraIpc
{
    private readonly ICallGateSubscriber<bool, ushort[], JObject?[]> resourceTrees =
        Plugin.PluginInterface.GetIpcSubscriber<bool, ushort[], JObject?[]>("Penumbra.GetGameObjectResourceTrees.V5");

    private readonly ICallGateSubscriber<int, (bool ObjectValid, bool IndividualSet, (Guid Id, string Name) EffectiveCollection)> collectionForObject =
        Plugin.PluginInterface.GetIpcSubscriber<int, (bool, bool, (Guid, string))>("Penumbra.GetCollectionForObject.V5");

    private readonly ICallGateSubscriber<string> modDirectory =
        Plugin.PluginInterface.GetIpcSubscriber<string>("Penumbra.GetModDirectory");

    private readonly ICallGateSubscriber<Dictionary<string, string>> modList =
        Plugin.PluginInterface.GetIpcSubscriber<Dictionary<string, string>>("Penumbra.GetModList");

    private readonly ICallGateSubscriber<int, object> redrawAll =
        Plugin.PluginInterface.GetIpcSubscriber<int, object>("Penumbra.RedrawAll.V5");

    private readonly ICallGateSubscriber<string, string, int> reloadMod =
        Plugin.PluginInterface.GetIpcSubscriber<string, string, int>("Penumbra.ReloadMod.V5");

    private readonly ICallGateSubscriber<string, object> modAdded =
        Plugin.PluginInterface.GetIpcSubscriber<string, object>("Penumbra.ModAdded");

    public string? LastError { get; private set; }

    /// <summary>Resource trees (with item names) for the given object indices; null entries for invalid objects.</summary>
    public JObject?[]? ResourceTrees(params ushort[] objectIndices)
        => Try(() => resourceTrees.InvokeFunc(true, objectIndices));

    /// <summary>(object valid, has an individual/temporary collection assigned, effective collection name).</summary>
    public (bool Valid, bool IndividualSet, string Collection)? CollectionFor(int objectIndex)
        => Try<(bool, bool, string)?>(() =>
        {
            var r = collectionForObject.InvokeFunc(objectIndex);
            return (r.ObjectValid, r.IndividualSet, r.EffectiveCollection.Name);
        });

    public string? ModDirectory() => Try(() => modDirectory.InvokeFunc());

    /// <summary>Redraw every character, now or once GPose is left. Same as <c>/penumbra redraw</c>.</summary>
    public bool RedrawAll(bool afterGPose = false)
        => Try(() =>
        {
            redrawAll.InvokeAction(afterGPose ? 1 : 0);
            return true;
        });

    /// <summary>
    /// Have Penumbra read one mod's folder again, as its Reload Mod button does. Takes the mod's
    /// folder name. False if Penumbra does not know the mod or could not be asked.
    /// </summary>
    public bool ReloadMod(string modFolder)
        => Try(() => reloadMod.InvokeFunc(modFolder, string.Empty) == 0);

    /// <summary>
    /// Follow (or stop following) Penumbra's notice that a mod was added; it carries the mod's
    /// folder name and may come on any thread.
    /// </summary>
    public void ModAdded(Action<string> handler, bool follow)
    {
        if (follow) modAdded.Subscribe(handler);
        else modAdded.Unsubscribe(handler);
    }

    /// <summary>Mod folder name → display name.</summary>
    public Dictionary<string, string>? ModList() => Try(() => modList.InvokeFunc());

    private T? Try<T>(Func<T> f)
    {
        try
        {
            var r = f();
            LastError = null;
            return r;
        }
        catch (Exception ex)
        {
            LastError = $"{ex.GetType().Name}: {ex.Message}";
            return default;
        }
    }
}
