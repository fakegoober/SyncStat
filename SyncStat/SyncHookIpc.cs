using System;
using Dalamud.Plugin.Ipc;

namespace SyncStat;

/// <summary>SyncHook can pause people synced by both plugins too. while it does, SyncStat leaves it to SyncHook</summary>
public sealed class SyncHookIpc
{
    private readonly ICallGateSubscriber<bool> handles = Plugin.PluginInterface.GetIpcSubscriber<bool>("SyncHook.HandlesDuplicates");
    private readonly ICallGateSubscriber<string, string, string, DateTime, bool> takeOver =
        Plugin.PluginInterface.GetIpcSubscriber<string, string, string, DateTime, bool>("SyncHook.TakeOverPause");

    /// <summary>false if SyncHook isn't there, is too old or has it turned off</summary>
    public bool Handles() => Try(() => handles.InvokeFunc());

    /// <summary>true if SyncHook looks after this pause from now on</summary>
    public bool TakeOver(LightlessPause m) => Try(() => takeOver.InvokeFunc(m.Owner, m.LlUid, m.PsUid, m.ExpiresUtc));

    private static bool Try(Func<bool> ask)
    {
        try
        {
            return ask();
        }
        catch (Exception)
        {
            return false;
        }
    }
}
