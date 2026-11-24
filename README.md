# FastWindows

Makes School of Dragons' windows open fast: Settings in ~2 ms when reusing it (~60 ms when building it) instead of
~1.45 s, and other windows that come from their own asset bundle (the journal, for example) about a second faster.
BepInEx 5 plugin for the SoDOff client; patches only (Harmony).

Found by timing UiOptions' load/Awake/Start and then every component's Awake (`KAUI.Awake` was 1.1 s of it):

- **Atlas texture thrash** (all windows): `KAUI.Awake` registers each widget's atlas with `AtlasManager`. For a
  bundle's own copy of an already-shared atlas (e.g. `PfUiDragonsBaseAtlas`), `AddReference` compares the copy's
  texture with the shared one and `Resources.UnloadAsset`s it; Unity reloads an unloaded asset when it's next
  touched, so the next widget reloads and unloads it again (~5.7 ms x 169 widgets in Settings). We skip that
  compare-and-unload; the duplicate texture is freed with its bundle instead (a few MB held while it's loaded).
- **Settings reloads its bundle every time**: `UiOptions.Destroy` releases `RS_DATA/PfUiOptionsDO.unity3d`. We keep
  it (and preload it when the HUD starts), and once it's in memory the opener gets the prefab in the same frame
  instead of the game's ~6-frame async load. Keeping it only helps together with the atlas fix: reopening from a
  kept bundle whose textures were unloaded reloads them one by one on the main thread (2-4 s).
- **Reusing the window**: when Settings was opened from the HUD (Esc, toolbar, avatar menu), closing hides it
  instead of destroying it, and the next open reactivates it and reruns `UiOptions.Initialize` (re-reads every
  setting, makes it exclusive): ~2 ms. It reopens on the tab it was closed on. Gotcha: `Initialize` calls
  `UiSettingsMenu.Init`, which adds the Gameplay/Account buttons every time, so it's skipped once they exist. A
  scene change destroys the hidden window; the next open builds a new one in ~60 ms. Windows from other openers
  (profile select, dragon taxi) are destroyed as before.
- Implements ModSettings' runtime switch hooks: it can be switched off and on live from the Mods tab (switching
  off also removes a hidden window).

Files: `Plugin.cs`, `Patches.cs` (all of the above, with the measurements in its comments).

## Build and install
Builds inside the SoDOff workspace (`/mnt/shared/SoDOff`): `Directory.Build.props` references the game, Unity and
BepInEx assemblies there. Install with `sod restart` (deploys every changed plugin and relaunches the dev client),
or `/mnt/shared/SoDOff/client-mods/SodDev/deploy.sh FastWindows` while the game is closed. Hot-reloadable:
`sod reload FastWindows`.
