using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Game = PoncePuck.Compat.Game;

namespace PoncePuck.Keybinds
{
    /// <summary>
    /// Puck cam: one key swaps a spectator's or goalie's view for a camera that follows the puck,
    /// the shot PonceArenaTweaks puts on the jumbotron during play. A goalie gets it only while the puck
    /// is in the other team's half, and keeps control of their player.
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

        // How far into the other half the puck has to be before a goalie's view changes. It changes back
        // right at the centre line, so a puck going back and forth over the line doesn't flicker.
        private const float ShowPastCentre = 2f;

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
            _asSpectator = spectating;
            Show(spectating || IsPuckInTheirHalf(player));
            if (_on && !_showing) Echo("Puck cam on. It shows while the puck is in the other team's half.");
        }

        /// <summary>
        /// Every frame. It stays on through whistles and goal replays, until the key is pressed again or
        /// the player is no longer the spectator or goalie who switched it on. A goalie only gets the
        /// view while the puck is in the other team's half, and their own back when it returns.
        /// </summary>
        public static void Tick()
        {
            if (!_on) return;
            var player = Game.LocalPlayer;
            if (!StillApplies(player)) TurnOff();
            else if (!_asSpectator) Show(IsPuckInTheirHalf(player));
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

        /// <summary>No puck in the goalie's own half. In warmup there can be many: any of them could be a shot.</summary>
        private static bool IsPuckInTheirHalf(Player goalie)
        {
            var pucks = PuckRegistry.GetPucks();
            // The puck is gone a moment before a goal replay starts: don't flash the goalie's view in between.
            if (pucks.Count == 0) return _showing && Time.unscaledTime - _puckSeen < 0.5f;
            _puckSeen = Time.unscaledTime;

            // Which end is theirs: where their position spawns them.
            if (goalie.PlayerPosition) _home = Flat(goalie.PlayerPosition.transform.position - _camera.CenterPoint).normalized;

            float past = float.MaxValue;   // metres past the centre line, for the puck nearest home
            for (int i = 0; i < pucks.Count; i++)
                if (pucks[i]) past = Mathf.Min(past, -Vector3.Dot(pucks[i].transform.position - _camera.CenterPoint, _home));
            return past > (_showing ? 0f : ShowPastCentre);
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
        private static bool CameraFade_Prefix()
        {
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
