using System;
using System.Reflection;
using System.Linq;
using HarmonyLib;
using Unity.Collections;
using UnityEngine;

public sealed class PoncePuck_Keybinds_ClientMod : global::IPuckPlugin
{
    private Harmony _harmony;
    private GameObject _host;
    
    // Track if mod is enabled to prevent UI access when disabled
    public static bool IsModEnabled { get; private set; } = false;

    public bool OnEnable()
    {
        try
        {
            _harmony = new Harmony("net.poncepuck.keybinds");
            _harmony.PatchAll(Assembly.GetExecutingAssembly());

            // Initialize LocalMute config first
            PoncePuck.LocalMute.LocalMuteStore.EnsureLoaded();
            Debug.Log("[PPKB] LocalMute config initialized.");

            // Headless or no TMP? Skip UI.
            // TypeByName only sees assemblies that are already loaded; the game is UI Toolkit based
            // now and may not have touched TextMeshPro yet when mods are enabled, so also try to
            // resolve the type directly before deciding there is no client UI.
            var hasTMP = HarmonyLib.AccessTools.TypeByName("TMPro.TMP_Text") != null || CanLoadTMP();
            var isHeadless = Application.isBatchMode || !hasTMP;

            if (!isHeadless)
            {
                _host = new GameObject("[PPKB Host]");
                UnityEngine.Object.DontDestroyOnLoad(_host);
                // B1572: registers a view with the game's UIManager so mod panels can ask for the
                // mouse / block game input (replaces writing GlobalStateManager.UIState directly).
                _host.AddComponent<PoncePuck.Compat.ModCaptureView>();
                _host.AddComponent<PoncePuck.Keybinds.KeybindRunner>();

                // Add LocalMute runner to the same host GameObject
                _host.AddComponent<PoncePuck.LocalMute.LocalMuteRunner>();
                Debug.Log("[PPKB] LocalMute runner added.");

                // Back / play-pause / next on the game's music toast, plus volume and the
                // player's own music (media keys, Spotify / YouTube Music) while paused.
                PoncePuck.Keybinds.MusicToast.Patch(_harmony);
                _host.AddComponent<PoncePuck.Keybinds.MusicToastRunner>();

                // @mentions in chat, and the lists that open while typing there.
                PoncePuck.Keybinds.Mentions.Patch(_harmony);

                // The player's own page in the game's quick chat box.
                PoncePuck.Keybinds.QuickChats.Patch(_harmony);

                // The game's keys, per position.
                PoncePuck.Keybinds.PositionKeys.Patch(_harmony);

                // The follow-the-puck camera for spectators and goalies.
                PoncePuck.Keybinds.PuckCam.Patch(_harmony);

                // The music player's slide comes from the side of its corner (SETTINGS > SCREEN).
                PoncePuck.Keybinds.HudLayout.Patch(_harmony);

                // The HUD's look from before B323 (SETTINGS > OLD HUD LOOK). After Mentions, whose
                // highlighted chat lines it leaves as they are.
                PoncePuck.Keybinds.RetroHud.Patch(_harmony);

                // (Live-gradient marker rendering moved into TagMod — clients with TagMod
                // installed get the animated [[G|...]] / [[N|...]] effects automatically.)

                // Initialize LocalMute patches
                InitializeLocalMutePatches(_harmony);
            }

            IsModEnabled = true;
            Debug.Log("[PPKB] Enabled.");
            return true;
        }
        catch (Exception e)
        {
            Debug.LogError("[PPKB] Failed to enable: " + e);
            try { _harmony?.UnpatchSelf(); } catch { }
            try { if (_host != null) UnityEngine.Object.Destroy(_host); } catch { }
            _harmony = null; _host = null;
            return false;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static bool CanLoadTMP()
    {
        try { return ProbeTMP() != null; }
        catch { return false; }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static Type ProbeTMP()
    {
        return typeof(TMPro.TMP_Text);
    }

    public bool OnDisable()
    {
        IsModEnabled = false;

        try
        {
            // Track all current players before leaving
            PoncePuck.LocalMute.LocalMuteStore.TrackAllCurrentPlayers();
        }
        catch (Exception e)
        {
            Debug.LogError("[PPKB] Failed to track players on disable: " + e); 
        }

        try { PoncePuck.Keybinds.ChatPicker.Detach(); } catch { }
        try { PoncePuck.Keybinds.QuickChats.Close(); } catch { }
        try { PoncePuck.Keybinds.PuckCam.Stop(); } catch { }
        try { PoncePuck.Keybinds.PositionKeys.Stop(); } catch { }
        try { PoncePuck.Keybinds.HudLayout.Reset(); } catch { }
        try { PoncePuck.Keybinds.RetroHud.Reset(); } catch { }
        try { PoncePuck.Keybinds.ArenaHider.Show(); } catch { }
        
        try { _harmony?.UnpatchSelf(); } catch { }
        try { if (_host != null) UnityEngine.Object.Destroy(_host); } catch { }
        _harmony = null; _host = null;
        Debug.Log("[PPKB] Disabled.");
        return true;
    }

    private void InitializeLocalMutePatches(Harmony harmony)
    {
        try
        {
            // Initialize LocalMute patches using the existing harmony instance
            PoncePuck.LocalMute.LocalMuteClientMod.Patch_Chat_Receive(harmony);
            PoncePuck.LocalMute.LocalMuteClientMod.Patch_Voice_Receive(harmony);
            PoncePuck.LocalMute.LocalMuteClientMod.Patch_Chat_LocalCommands(harmony);
            PoncePuck.LocalMute.LocalMuteClientMod.Patch_Chat_AddMessage(harmony);
            PoncePuck.LocalMute.LocalMuteClientMod.Patch_Scoreboard_UI(harmony);
            Debug.Log("[PPKB] LocalMute patches initialized.");
        }
        catch (Exception e)
        {
            Debug.LogError("[PPKB] LocalMute patch initialization failed: " + e);
        }
    }
}
