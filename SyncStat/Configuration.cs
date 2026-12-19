using System;
using System.Security.Cryptography;
using Dalamud.Configuration;

namespace SyncStat;

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    /// <summary>Write samples at all.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Seconds between samples.</summary>
    public int IntervalSeconds { get; set; } = 5;

    /// <summary>Stop sampling while bound by duty (instances, raids).</summary>
    public bool SkipInDuty { get; set; } = true;

    /// <summary>Show the game-style window (true) or the ImGui window (false).</summary>
    public bool UseGameUi { get; set; } = true;

    /// <summary>
    /// When a character on screen is synced by both PlayerSync and Lightless, pause them in
    /// PlayerSync for 30 minutes (renewed while Lightless keeps syncing them). Off by default:
    /// this is the one feature that changes another plugin's state.
    /// </summary>
    public bool PauseDuplicatesInPlayerSync { get; set; }

    /// <summary>Texture compression: backup folder, automatic runs, redraw afterwards.</summary>
    public CompressSettings Compress { get; set; } = new();

    /// <summary>
    /// Local secret used to HMAC sync UIDs into anonymous player keys. It never leaves
    /// this machine; regenerating it breaks the link to older samples.
    /// </summary>
    public string Salt { get; set; } = string.Empty;

    public void EnsureSalt()
    {
        if (string.IsNullOrEmpty(Salt))
        {
            Salt = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            Save();
        }
    }

    public void Save() => Plugin.PluginInterface.SavePluginConfig(this);
}
