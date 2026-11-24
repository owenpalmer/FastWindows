using BepInEx;

namespace SoDMods.FastWindows;

/// <summary>Makes game windows (Settings above all) open fast. See <see cref="Patches"/>.</summary>
[BepInPlugin(Guid, Name, Version)]
public class Plugin : BaseUnityPlugin
{
    public const string Guid = "sodmods.fastwindows";
    public const string Name = "Fast Windows";
    public const string Version = "0.1.0";

    private void Awake() => Patches.Install();

    // Runtime switch hooks for the Mods tab (ModSettings): the patches are the whole mod.
    private void OnModDisable() => Patches.Uninstall();

    private void OnModEnable() => Patches.Install();
}

/// <summary>Entry point for DevBridge hot reload (`sod reload FastWindows`).</summary>
public static class HotReload
{
    public static string Run() => Patches.Install();
}
