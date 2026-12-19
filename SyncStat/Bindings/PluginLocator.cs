using System;
using System.Collections;
using System.Reflection;
using Dalamud.Plugin;

namespace SyncStat.Bindings;

/// <summary>
/// Finds another loaded plugin's instance through Dalamud's internal plugin manager:
/// Service&lt;PluginManager&gt;.Get().InstalledPlugins → LocalPlugin { InternalName, IsLoaded, EffectiveVersion, private instance }.
/// Read-only: nothing here loads, unloads or calls into the other plugin.
/// </summary>
internal static class PluginLocator
{
    public sealed record Found(object Instance, Version? Version);

    public static Found? Find(string internalName)
    {
        var dalamud = typeof(IDalamudPluginInterface).Assembly;
        var pmType = Reflect.TypeIn(dalamud, "Dalamud.Plugin.Internal.PluginManager");
        var serviceType = Reflect.TypeIn(dalamud, "Dalamud.Service`1").MakeGenericType(pmType);
        var get = serviceType.GetMethod("Get", BindingFlags.Public | BindingFlags.Static, Type.EmptyTypes)
                  ?? throw new BindingException("Dalamud.Service<PluginManager>.Get() not found");
        var pm = get.Invoke(null, null) ?? throw new BindingException("PluginManager not available");

        var list = Reflect.Prop(pmType, "InstalledPlugins").GetValue(pm) as IEnumerable
                   ?? throw new BindingException("PluginManager.InstalledPlugins returned null");

        foreach (var lp in list)
        {
            if (lp == null) continue;
            var t = lp.GetType();
            if (!string.Equals(Reflect.Prop(t, "InternalName").GetValue(lp) as string, internalName, StringComparison.Ordinal))
                continue;
            if (Reflect.Prop(t, "IsLoaded").GetValue(lp) is not true)
                return null;
            var instance = Reflect.Field(t, "instance").GetValue(lp);
            if (instance == null) return null;
            var version = Reflect.Prop(t, "EffectiveVersion").GetValue(lp) as Version;
            return new Found(instance, version);
        }
        return null;
    }

    /// <summary>Microsoft.Extensions.Hosting IHost → IServiceProvider (shared framework type, safe across load contexts).</summary>
    public static IServiceProvider Services(object host)
    {
        var t = host.GetType();
        var p = t.GetProperty("Services", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (p == null)
        {
            // Explicit interface implementation: look it up on IHost itself.
            foreach (var i in t.GetInterfaces())
            {
                p = i.GetProperty("Services");
                if (p != null) break;
            }
        }
        return p?.GetValue(host) as IServiceProvider
               ?? throw new BindingException($"{t.FullName}.Services (IHost.Services) not found");
    }
}
