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
/// 3. Reusing the window (Settings opened from the HUD: Esc, toolbar button, avatar menu): closing hides it instead
///    of destroying it, and the next open shows it again and reruns UiOptions.Initialize, which re-reads every
///    setting into it and makes it exclusive (its menus' Init, which adds their buttons, only runs once). It also
///    shows the Audio/Visual page, so we reselect the tab that's still highlighted. Opening is then as cheap as
///    closing. A scene change destroys the hidden window; the next open then builds one as in (2).
///
/// Result: ~1450 ms -> ~60 ms building a window in one frame, and close to nothing when reusing one.
/// </summary>
internal static class Patches
{
    private static readonly Harmony harmony = new(Plugin.Guid);
    private static readonly Func<string, ImageReferenceData> FindAtlasData =
        AccessTools.MethodDelegate<Func<string, ImageReferenceData>>(AccessTools.Method(typeof(AtlasManager), "FindAtlasData"));

    public static string Install()
    {
        harmony.UnpatchSelf();
        DestroyHiddenWindows(); // e.g. kept by a previous version (hot reload)
        harmony.Patch(AccessTools.Method(typeof(AtlasManager), nameof(AtlasManager.AddReference), new[] { typeof(UIAtlas) }),
                      prefix: new HarmonyMethod(typeof(Patches), nameof(AddReferencePrefix)));
        harmony.Patch(AccessTools.Method(typeof(UiOptions), nameof(UiOptions.Destroy)), prefix: new HarmonyMethod(typeof(Patches), nameof(DestroyPrefix)));
        harmony.Patch(AccessTools.Method(typeof(UiToolbar), nameof(UiToolbar.OptionsBundleReady)), postfix: new HarmonyMethod(typeof(Patches), nameof(RememberHudWindow)));
        harmony.Patch(AccessTools.Method(typeof(UiSettingsMenu), nameof(UiSettingsMenu.Init)), prefix: new HarmonyMethod(typeof(Patches), nameof(InitMenuOnce)));
        harmony.Patch(AccessTools.Method(typeof(RsResourceManager), nameof(RsResourceManager.LoadAssetFromBundle),
                                         new[] { typeof(string), typeof(string), typeof(RsResourceEventHandler), typeof(Type), typeof(bool), typeof(object) }),
                      prefix: new HarmonyMethod(typeof(Patches), nameof(LoadNowPrefix)));
        harmony.Patch(AccessTools.Method(typeof(UiToolbar), "Start"), postfix: new HarmonyMethod(typeof(Patches), nameof(PreloadSettings)));
        return "Fast Windows installed";
    }

    public static void Uninstall()
    {
        harmony.UnpatchSelf();
        DestroyHiddenWindows();
    }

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

    // ------------------------------------------------------------------ reusing the Settings window

    private static UiOptions hudWindow; // the Settings window the HUD opened (UiToolbar.OptionsBundleReady)
    private static UiOptions hidden;    // ... once closed: inactive, waiting for the next open
    private static readonly System.Reflection.MethodInfo Initialize = AccessTools.Method(typeof(UiOptions), "Initialize");

    // The HUD's callback just instantiated and named the window.
    private static void RememberHudWindow(RsResourceLoadEvent inEvent)
    {
        if (inEvent == RsResourceLoadEvent.COMPLETE)
            hudWindow = UnityEngine.GameObject.Find("PfUiOptions")?.GetComponent<UiOptions>();
    }

    // UiOptions.Destroy (back button / Esc and the other exits). Other openers' windows (profile select, dragon taxi)
    // are destroyed as usual, but keep the bundle loaded: the window would release it right after destroying itself.
    private static bool DestroyPrefix(UiOptions __instance)
    {
        __instance._BundlePath = string.Empty;
        if (__instance != hudWindow)
            return true;
        if (hidden != null && hidden != __instance)
            UnityEngine.Object.Destroy(hidden.gameObject);
        foreach (KAUI ui in __instance.GetComponentsInChildren<KAUI>(true))
            KAUI.RemoveExclusive(ui); // destroying it would have dropped it from the exclusive list
        __instance.gameObject.SetActive(false);
        hidden = __instance;
        return false;
    }

    /// <summary>Shows the hidden window again, as the HUD's callback plus UiOptions.Start would set up a new one.</summary>
    private static bool ShowHidden()
    {
        if (hidden == null) // also after a scene change destroyed it
            return false;
        UiOptions ui = hidden;
        hidden = null;
        ui.gameObject.SetActive(true);
        Initialize.Invoke(ui, null);
        // Initialize shows the Audio/Visual page, but the tab buttons keep the last selection: click that tab again
        // so the page matches (ModSettings' Mods tab included: it's shown from UiOptions.OnClick too).
        UnityEngine.Transform tabs = ui.transform.Find("Anchor-Center/Tabs");
        KAToggleButton selected = tabs == null ? null : System.Linq.Enumerable.FirstOrDefault(tabs.GetComponentsInChildren<KAToggleButton>(true), t => t.IsChecked());
        if (selected != null)
            ui.OnClick(selected);
        KAUICursorManager.SetDefaultCursor("Arrow");
        return true;
    }

    // UiOptions.Initialize fills its Gameplay and Account menus with UiSettingsMenu.Init, which adds the buttons
    // every time; a reused window already has them.
    private static bool InitMenuOnce(UiSettingsMenu __instance) => __instance.GetNumItems() == 0;

    private static void DestroyHiddenWindows()
    {
        foreach (UiOptions ui in UnityEngine.Resources.FindObjectsOfTypeAll<UiOptions>())
            if (ui.gameObject.scene.IsValid() && !ui.gameObject.activeSelf)
                UnityEngine.Object.Destroy(ui.gameObject);
        hidden = null;
    }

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
        if (inCallback == null || !KnowSettings() || inAssetName != settingsAsset || RsResourceManager.FormatBundleURL(inBundleURL) != settingsBundle)
            return true;
        if (inCallback.Target is UiToolbar && ShowHidden())
            return false;
        if (!SettingsBundleReady())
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
