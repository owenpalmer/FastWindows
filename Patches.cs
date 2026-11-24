using System;
using HarmonyLib;

namespace SoDMods.FastWindows;

/// <summary>
/// Measured on Settings: ~1.45 s from click to window, of which ~0.96 s is (1) and ~0.25-0.3 s is (2).
///
/// 1. Atlas texture thrash (every window built from its own asset bundle). KAUI.Awake registers each widget's atlas
///    with AtlasManager, which swaps it for a shared copy. When the widget still points at the bundle's own copy of an
///    atlas that's already shared (e.g. PfUiDragonsBaseAtlas, also used by the HUD), AddReference compares that
///    copy's texture with the shared one and Resources.UnloadAsset's it. Unity reloads an unloaded asset from disk the
///    next time it's touched, so the next widget's comparison reloads it and unloads it again: ~5.7 ms per widget,
///    169 widgets in Settings. We skip the compare-and-unload: the duplicate texture stays in memory while its bundle
///    is loaded (it's freed with the bundle), and the window is built in ~60 ms instead of ~1 s.
///
/// 2. Settings releases its asset bundle when it closes (UiOptions.Destroy), so every open loads it from disk again
///    (~250-300 ms). We keep it loaded (its ref count then never reaches 0, so scene changes keep it too), preload it
///    when the HUD (UiToolbar) starts, and once it's in memory hand the prefab to the opener in the same frame
///    instead of the game's async load (~6 frames). This needs (1): reopening from a kept bundle whose textures the
///    game unloaded reloads them one by one on the main thread, which was slower than loading the bundle fresh.
///
/// Result: ~1450 ms -> ~150 ms (one frame: instantiating the window and its Initialize).
/// </summary>
internal static class Patches
{
    private static readonly Harmony harmony = new(Plugin.Guid);
    private static readonly Func<string, ImageReferenceData> FindAtlasData =
        AccessTools.MethodDelegate<Func<string, ImageReferenceData>>(AccessTools.Method(typeof(AtlasManager), "FindAtlasData"));

    public static string Install()
    {
        harmony.UnpatchSelf();
        harmony.Patch(AccessTools.Method(typeof(AtlasManager), nameof(AtlasManager.AddReference), new[] { typeof(UIAtlas) }),
                      prefix: new HarmonyMethod(typeof(Patches), nameof(AddReferencePrefix)));
        harmony.Patch(AccessTools.Method(typeof(UiOptions), nameof(UiOptions.Destroy)), prefix: new HarmonyMethod(typeof(Patches), nameof(KeepSettingsBundle)));
        harmony.Patch(AccessTools.Method(typeof(RsResourceManager), nameof(RsResourceManager.LoadAssetFromBundle),
                                         new[] { typeof(string), typeof(string), typeof(RsResourceEventHandler), typeof(Type), typeof(bool), typeof(object) }),
                      prefix: new HarmonyMethod(typeof(Patches), nameof(LoadNowPrefix)));
        harmony.Patch(AccessTools.Method(typeof(UiToolbar), "Start"), postfix: new HarmonyMethod(typeof(Patches), nameof(PreloadSettings)));
        return "Fast Windows installed";
    }

    public static void Uninstall() => harmony.UnpatchSelf();

    private static bool AddReferencePrefix(UIAtlas atlas, ref UIAtlas __result)
    {
        if (atlas == null || !atlas.name.Contains("Atlas") || atlas.name.EndsWith("--Ref"))
            return true; // not swapped, or already the shared copy: the game's path is cheap
        ImageReferenceData data = FindAtlasData(atlas.name);
        if (data?.pAtlas == null || data.pAtlas.spriteMaterial == null || data.pAtlas.spriteMaterial.mainTexture == null)
            return true; // first reference or a broken copy: the game builds/repairs the shared copy
        // What AddReference ends with, minus comparing and unloading the bundle copy's texture.
        data.pRefCount++;
        __result = data.pAtlas;
        return false;
    }

    // The window would release the bundle (RsResourceManager.Unload(_BundlePath)) right after destroying itself.
    private static void KeepSettingsBundle(UiOptions __instance) => __instance._BundlePath = string.Empty;

    // ------------------------------------------------------------------ the Settings bundle

    private static string settingsBundle, settingsAsset; // e.g. "RS_DATA/PfUiOptionsDO.unity3d", "PfUiOptionsDO"

    private static bool KnowSettings()
    {
        if (settingsAsset != null)
            return true;
        string[] parts = GameConfig.GetKeyData("OptionsAsset")?.Split('/'); // every opener uses this key
        if (parts == null || parts.Length != 3)
            return false;
        settingsBundle = RsResourceManager.FormatBundleURL(parts[0] + "/" + parts[1]);
        settingsAsset = parts[2];
        return true;
    }

    /// <summary>True once the Settings bundle is in memory (registered and not still loading).</summary>
    private static bool SettingsBundleReady()
    {
        object node = Traverse.Create(typeof(RsResourceManager)).Field("mLoadedResources").Method("FindNode", settingsBundle).GetValue();
        return node != null && !Traverse.Create(node).Property("Value").Property("pIsLoading").GetValue<bool>();
    }

    // Every opener calls LoadAssetFromBundle(bundle, asset, callback, ...) and instantiates in the callback. With the
    // bundle in memory, load the prefab synchronously (it counts a reference, like the async path) and call back now.
    private static bool LoadNowPrefix(string inBundleURL, string inAssetName, RsResourceEventHandler inCallback, Type inType, object inUserData)
    {
        if (inCallback == null || !KnowSettings() || inAssetName != settingsAsset ||
            RsResourceManager.FormatBundleURL(inBundleURL) != settingsBundle || !SettingsBundleReady())
            return true;
        object prefab = RsResourceManager.LoadAssetFromBundle(inBundleURL, inAssetName, inType);
        if (prefab == null)
            return true;
        inCallback(inBundleURL + "/" + inAssetName, RsResourceLoadEvent.COMPLETE, 1f, prefab, inUserData);
        return false;
    }

    // The HUD appears after each level load: load the Settings bundle in the background if it isn't in memory yet
    // (first open after launch). Kept across scene changes (inDontDestroy) and never released.
    private static void PreloadSettings()
    {
        if (!KnowSettings() || RsResourceManager.IsResourceAvailable(settingsBundle))
            return;
        RsResourceManager.LoadAssetFromBundle(settingsBundle, settingsAsset, (_, _, _, _, _) => { }, typeof(UnityEngine.GameObject), inDontDestroy: true);
    }
}
