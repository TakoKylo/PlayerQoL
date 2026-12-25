using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Game = PoncePuck.Compat.Game;

namespace PoncePuck.Keybinds
{
    /// <summary>The line the puck has to be past for a goalie to get the puck cam. Saved as a number.</summary>
    public enum PuckCamLine { Off, RedLine, BlueLine }

    /// <summary>
    /// Puck cam: one key swaps a spectator's or goalie's view for a camera that follows the puck,
    /// the shot PonceArenaTweaks puts on the jumbotron during play. A goalie gets it only while the puck
    /// is past the red line or the other team's blue line (SETTINGS > PUCK CAM; OFF is wherever the puck
    /// is), and keeps control of their player.
    ///
    /// It uses the game's own replay camera. CameraManager picks the camera from the player's phase,
    /// so while the puck cam is showing, a request for the player's own camera is turned into one for the
    /// replay camera. The game then does the rest as it does for a goal replay: it moves the sound
    /// over, shows the goalie's own body, and keeps the field of view and the usernames right.
    /// </summary>
    internal static class PuckCam
    {
        // The jumbotron's numbers.
        private const float Distance = 5f;
        private const float Height = 5f;
        private const float Smoothing = 10f;

        // The camera stays on the centre-ice side of the puck, so it has to change sides when the puck
        // crosses the middle. The jumbotron flips over the top there, which is too rough for your own
        // view: inside this radius the camera keeps its side, and past it it swings around the puck.
        private const float CentreRadius = 3f;
        private const float SwingTime = 0.35f;

        // A goalie's view changes and changes back this far apart, so a puck going back and forth over the
        // line doesn't flicker. At the red line it changes back right on the line: from there on the puck is
        // coming at them. At the blue line it changes right on the line, and back a little outside the zone.
        private const float LineGap = 2f;

        /// <summary>The setting.</summary>
        public static PuckCamLine Line = PuckCamLine.RedLine;

        private static readonly MethodInfo _setActiveCamera = AccessTools.Method(typeof(CameraManager), "SetActiveCamera");
        private static readonly MethodInfo _activateForPlayer = AccessTools.Method(typeof(CameraManager), "ActivateCameraForPlayerGameState");

        private static bool _ready;
        private static bool _on;            // switched on with the key
        private static bool _showing;       // on screen now; for a spectator the same thing
        private static bool _asSpectator;   // what it was switched on as; it doesn't carry over to the other
        private static bool _switching;
        private static ReplayCamera _camera;
        private static Puck _puck;          // the puck in the shot; a new one is a cut, not a flight
        private static float _yaw, _wantYaw, _yawSpeed;
        private static Vector3 _home;       // from centre ice towards the goalie's own net
        private static float _puckSeen;

        // How long the picture may be missing before it is put back, and how long to keep looking after
        // the puck cam goes off. A respawn is without a camera for a frame or two; that is normal.
        private const float PictureGrace = 0.25f;
        private const float WatchAfter = 3f;

        private static readonly FieldInfo _overlayMap = AccessTools.Field(typeof(UIOverlays), "identifierOverlaysMap");
        private static readonly MethodInfo _hideOverlay = AccessTools.Method(typeof(UIOverlays), "HideOverlay");
        private static UIOverlays _overlays;
        private static float _watchUntil, _pictureSeen;

        public static void Patch(Harmony h)
        {
            _ready = _activateForPlayer != null
                & TryPatch(h, _setActiveCamera, nameof(SetActiveCamera_Prefix))
                & TryPatch(h, AccessTools.Method(typeof(ReplayCamera), "Update"), nameof(ReplayCameraUpdate_Prefix));
            TryPatch(h, AccessTools.Method(typeof(SpectatorCamera), "Update"), nameof(SpectatorCameraUpdate_Prefix));
            TryPatch(h, AccessTools.Method(typeof(UIOverlays), "OnBaseCameraDisabled"), nameof(CameraFade_Prefix));
        }

        private static bool TryPatch(Harmony h, MethodBase target, string prefix)
        {
            try
            {
                if (target == null) throw new MissingMethodException(prefix);
                h.Patch(target, prefix: new HarmonyMethod(typeof(PuckCam), prefix));
                return true;
            }
            catch (Exception e)
            {
                Debug.LogWarning("[PPKB] Puck cam patch failed: " + e.Message);
                return false;
            }
        }

        /// <summary>The puck cam key.</summary>
        public static void Toggle()
        {
            if (!_ready) return;
            if (_on)
            {
                if (!_showing) Echo("Puck cam off.");
                TurnOff();
                return;
            }

            var player = Game.LocalPlayer;
            if (!player) return;
            bool spectating = player.Phase == PlayerPhase.Spectate;
            if (spectating ? !PuckRegistry.GetPuck() : !IsGoalieInPlay(player)) return;
            _camera = UnityEngine.Object.FindAnyObjectByType<ReplayCamera>();
            if (!_camera) return;

            _on = true;
            _pictureSeen = Time.unscaledTime;
            _asSpectator = spectating;
            Show(spectating || IsPuckPastLine(player));
            if (_on && !_showing)
                Echo(Line == PuckCamLine.Off ? "Puck cam on."
                    : "Puck cam on. It shows while the puck is past the " + (Line == PuckCamLine.BlueLine ? "other team's blue line." : "red line."));
        }

        /// <summary>
        /// Every frame. It stays on through whistles and goal replays, until the key is pressed again or
        /// the player is no longer the spectator or goalie who switched it on. A goalie only gets the
        /// view while the puck is past the line in the settings, and their own back when it returns.
        /// </summary>
        public static void Tick()
        {
            if (!_on && Time.unscaledTime > _watchUntil) return;
            var player = Game.LocalPlayer;
            if (_on)
            {
                if (!StillApplies(player)) TurnOff();
                // Between the old character and the new one there is no view to go back to: stay on the puck.
                else if (!_asSpectator) Show(IsPuckPastLine(player) || (_showing && IsWithoutCamera(player)));
            }
            KeepPicture(player);
        }

        /// <summary>
        /// Being moved to the other net replaces the goalie's character, camera included, at the same moment
        /// the puck cam hands the view back. If that ever leaves no camera on, or the game's black fade over
        /// one that is, put the picture back instead of leaving the player with a black screen. If the new
        /// character never came, there is only the puck cam to show.
        /// </summary>
        private static void KeepPicture(Player player)
        {
            float now = Time.unscaledTime;
            var camera = CameraManager.GetActiveCamera();
            bool on = camera && camera.IsEnabled;
            if (!player || (on && !IsFadeUp())) { _pictureSeen = now; return; }
            if (now - _pictureSeen < PictureGrace) return;

            _pictureSeen = now;   // and if this doesn't do it, try again in a moment
            try
            {
                if (on) _hideOverlay?.Invoke(_overlays, new object[] { "camera" });
                else if (_on && IsWithoutCamera(player)) Show(true);
                else _activateForPlayer.Invoke(null, new object[] { player });
                camera = CameraManager.GetActiveCamera();
                if (camera && camera.IsEnabled)
                    Debug.Log("[PPKB] Puck cam: put the picture back (" + (on ? "black fade was stuck" : "no camera was on") + ").");
            }
            catch (Exception e)
            {
                Debug.LogWarning("[PPKB] Puck cam could not put the picture back: " + (e.InnerException ?? e).Message);
            }
        }

        private static bool IsWithoutCamera(Player player)
        {
            return player.Phase == PlayerPhase.Play && !player.PlayerCamera;
        }

        private static bool IsFadeUp()
        {
            return _overlays && _overlayMap?.GetValue(_overlays) is Dictionary<string, Overlay> map
                && map.TryGetValue("camera", out var fade) && fade.IsShown;
        }

        private static bool StillApplies(Player player)
        {
            if (!player || !_camera) return false;
            if ((player.Team == PlayerTeam.Spectator) != _asSpectator) return false;
            // A goalie has no role for a moment while picking a position, so only judge it in play.
            return _asSpectator || player.Phase != PlayerPhase.Play || player.Role == PlayerRole.Goalie;
        }

        private static bool IsGoalieInPlay(Player player)
        {
            return player.Phase == PlayerPhase.Play && player.Role == PlayerRole.Goalie && player.PlayerPosition;
        }

        /// <summary>No puck on the goalie's side of the line. In warmup there can be many: any of them could be a shot.</summary>
        private static bool IsPuckPastLine(Player goalie)
        {
            var pucks = PuckRegistry.GetPucks();
            // The puck is gone a moment before a goal replay starts: don't flash the goalie's view in between.
            if (pucks.Count == 0) return _showing && Time.unscaledTime - _puckSeen < 0.5f;
            _puckSeen = Time.unscaledTime;
            if (Line == PuckCamLine.Off) return true;

            // Which end is theirs: where their position spawns them.
            if (goalie.PlayerPosition) _home = Flat(goalie.PlayerPosition.transform.position - _camera.CenterPoint).normalized;

            float past = float.MaxValue;   // metres past the centre line, for the puck nearest home
            for (int i = 0; i < pucks.Count; i++)
                if (pucks[i]) past = Mathf.Min(past, -Vector3.Dot(pucks[i].transform.position - _camera.CenterPoint, _home));
            float back = Line == PuckCamLine.BlueLine ? RinkConstants.BLUE_LINE_DISTANCE - LineGap : 0f;
            return past > (_showing ? back : back + LineGap);
        }

        /// <summary>Back to the player's own view (mod switched off).</summary>
        public static void Stop()
        {
            if (_on) TurnOff();
            _ready = false;
        }

        private static void TurnOff()
        {
            _on = false;
            _watchUntil = Time.unscaledTime + WatchAfter;
            Show(false);
        }

        private static void Show(bool show)
        {
            if (show == _showing) return;

            // For a puck near centre ice, where no side is the right one: the side you are looking from.
            var puck = show ? PuckRegistry.GetPuck() : null;
            var view = CameraManager.GetActiveCamera();
            if (puck && view) _wantYaw = YawOf(view.transform.position - puck.transform.position);

            _showing = show;
            _puck = null;
            var player = Game.LocalPlayer;
            if (!player) return;

            _switching = true;
            try
            {
                _activateForPlayer.Invoke(null, new object[] { player });
                if (puck) Follow(_camera.transform, _camera.CenterPoint, puck);
            }
            catch (Exception e)
            {
                _on = _showing = false;
                Debug.LogWarning("[PPKB] Puck cam could not switch cameras: " + (e.InnerException ?? e).Message);
            }
            finally { _switching = false; }
        }

        // For a key press that changes nothing on screen yet.
        private static void Echo(string text)
        {
            var runner = KeybindRunner.Instance;
            if (runner) runner.SafeEcho(text);
        }

        // ------------------------------------------------------------------ patches

        private static void SetActiveCamera_Prefix(ref GameCameraType type, ref ulong? ownerClientId)
        {
            if (!_showing || type != (_asSpectator ? GameCameraType.Spectator : GameCameraType.Player)) return;
            if (!StillApplies(Game.LocalPlayer)) return;   // Tick switches it off
            type = GameCameraType.Replay;
            ownerClientId = null;
        }

        // The spectator's own camera waits where it was left instead of drifting off with the keys.
        private static bool SpectatorCameraUpdate_Prefix()
        {
            return !_showing;
        }

        // The game goes to black and fades in on every camera change. A goalie can't afford that.
        private static bool CameraFade_Prefix(UIOverlays __instance)
        {
            _overlays = __instance;
            return !_switching;
        }

        // Without a live puck (goal replays, breaks) the replay camera does its own thing.
        private static bool ReplayCameraUpdate_Prefix(ReplayCamera __instance)
        {
            if (!_showing || __instance != _camera) return true;
            var puck = PuckRegistry.GetPuck();
            if (!puck) { _puck = null; return true; }
            Follow(__instance.transform, __instance.CenterPoint, puck);
            return false;
        }

        private static void Follow(Transform camera, Vector3 centre, Puck puck)
        {
            bool cut = puck != _puck;
            if (!cut && Time.deltaTime <= 0f) return;   // time stands still: smoothing would divide by it
            _puck = puck;

            Vector3 target = puck.transform.position;
            Vector3 toCentre = Flat(centre - target);
            if (toCentre.magnitude > CentreRadius) _wantYaw = YawOf(toCentre);
            if (cut) { _yaw = _wantYaw; _yawSpeed = 0f; }
            else _yaw = Mathf.SmoothDampAngle(_yaw, _wantYaw, ref _yawSpeed, SwingTime);

            Vector3 position = target + Quaternion.Euler(0f, _yaw, 0f) * Vector3.forward * Distance;
            position.y = Height;
            if (!cut) position = Vector3.Lerp(camera.position, position, Blend(Smoothing));

            Quaternion rotation = camera.rotation;
            Vector3 look = target - position;
            if (look.sqrMagnitude > 0.0001f)
            {
                rotation = Quaternion.LookRotation(look);
                if (!cut) rotation = Quaternion.Slerp(camera.rotation, rotation, Blend(Smoothing));
            }
            camera.SetPositionAndRotation(position, rotation);
        }

        private static Vector3 Flat(Vector3 v)
        {
            return new Vector3(v.x, 0f, v.z);
        }

        private static float YawOf(Vector3 direction)
        {
            return Mathf.Atan2(direction.x, direction.z) * Mathf.Rad2Deg;
        }

        // The same speed at any frame rate.
        private static float Blend(float speed)
        {
            return 1f - Mathf.Exp(-speed * Time.deltaTime);
        }
    }
}
