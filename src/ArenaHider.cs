using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace PoncePuck.Keybinds
{
    /// <summary>
    /// SETTINGS > ARENA > HIDE THE ARENA: only the rink is drawn (ice, boards, glass, nets), nothing
    /// around or above it. It covers the game's own arena and the ones scenery mods load.
    ///
    /// Nothing is destroyed or switched off. Renderer.forceRenderingOff only stops the drawing, so the
    /// lights, the music speakers and the colliders keep working, the arena comes back at once, and it
    /// doesn't fight with mods that switch renderers on and off through Renderer.enabled.
    ///
    /// What stays is decided by place, not by name: everything that fits inside the boards, up to
    /// just over the glass. Players, pucks and props are never looked at.
    /// </summary>
    internal static class ArenaHider
    {
        // Around the rink's own size: board ads and the like sit a little outside the boards.
        private const float SideMargin = 0.5f;
        private const float TopMargin = 1f;

        // Arenas from mods load a while after the level does.
        private const float CheckEvery = 1f;
        private const float CheckEveryWhileLoading = 0.2f;
        private const float LoadingTime = 15f;

        /// <summary>The setting.</summary>
        public static bool On;

        private static Level _level;
        private static float _levelSince, _nextCheck;
        private static Transform _rinkRoot;      // never hidden, whatever its size
        private static Bounds _rink;
        private static CrowdManager _crowd;      // paused: nobody sees its animations
        private static Material _skybox;         // taken off, for when the arena comes back
        private static Behaviour _otherCrowd;    // PonceArenaTweaks draws its crowd without renderers
        private static readonly List<Renderer> _hidden = new List<Renderer>();
        private static readonly Dictionary<Transform, int> _seen = new Dictionary<Transform, int>();

        private static readonly List<Transform> _roots = new List<Transform>();
        private static readonly List<GameObject> _sceneRoots = new List<GameObject>();
        private static readonly List<Renderer> _renderers = new List<Renderer>();

        /// <summary>The setting changed: apply it on the next frame.</summary>
        public static void Changed() { _nextCheck = 0f; }

        /// <summary>Every frame; it only looks around once in a while.</summary>
        public static void Tick(GameObject host)
        {
            if (!On)
            {
                if (_level) Show();
                return;
            }
            float now = Time.unscaledTime;
            if (now < _nextCheck) return;
            _nextCheck = now + (_level && now - _levelSince < LoadingTime ? CheckEveryWhileLoading : CheckEvery);

            try
            {
                if (!_level)
                {
                    Forget();   // the old level took everything in it along
                    _level = UnityEngine.Object.FindAnyObjectByType<Level>();
                    if (!_level) return;
                    _levelSince = now;
                    _rinkRoot = _level.transform.Find("Rink");
                    _rink = RinkBounds(_level, _rinkRoot);
                }
                Hide(host);
            }
            catch (Exception e)
            {
                On = false;
                Debug.LogWarning("[PPKB] Could not hide the arena: " + e);
            }
        }

        /// <summary>The arena back as it was (setting or mod switched off).</summary>
        public static void Show()
        {
            foreach (var r in _hidden) if (r) r.forceRenderingOff = false;
            if (_crowd) _crowd.enabled = true;
            if (_otherCrowd) _otherCrowd.enabled = true;
            if (_skybox && !RenderSettings.skybox) RenderSettings.skybox = _skybox;
            Forget();
        }

        private static void Forget()
        {
            _level = null;
            _rinkRoot = null;
            _crowd = null;
            _otherCrowd = null;
            _skybox = null;
            _hidden.Clear();
            _seen.Clear();
        }

        private static void Hide(GameObject host)
        {
            FindRoots(host);
            foreach (var root in _roots)
            {
                // A look through thousands of objects only when some came or went.
                int now = Fingerprint(root), before;
                if (_seen.TryGetValue(root, out before) && before == now) continue;
                _seen[root] = now;
                HideOutside(root);
            }

            if (_crowd && _crowd.enabled) _crowd.enabled = false;
            if (_otherCrowd && _otherCrowd.enabled) _otherCrowd.enabled = false;
            if (RenderSettings.skybox)
            {
                _skybox = RenderSettings.skybox;
                RenderSettings.skybox = null;
            }
        }

        // The level, the crowd, and the arenas mods put next to them.
        private static void FindRoots(GameObject host)
        {
            _roots.Clear();
            _roots.Add(_level.transform);
            if (!_crowd) _crowd = UnityEngine.Object.FindAnyObjectByType<CrowdManager>();
            if (_crowd) _roots.Add(_crowd.transform);

            for (int i = 0; i < SceneManager.sceneCount; i++) AddSceneryRoots(SceneManager.GetSceneAt(i));
            AddSceneryRoots(host.scene);   // DontDestroyOnLoad, which isn't in that list
        }

        private static void AddSceneryRoots(Scene scene)
        {
            if (!scene.isLoaded) return;
            scene.GetRootGameObjects(_sceneRoots);
            foreach (var go in _sceneRoots)
            {
                if (Has(go.name, "scenery") || Has(go.name, "arena")) _roots.Add(go.transform);
                else if (!_otherCrowd && go.name == "CrowdSystem") _otherCrowd = go.GetComponent("MeshCrowdRenderer") as Behaviour;
            }
            _sceneRoots.Clear();
        }

        private static bool Has(string name, string part)
        {
            return name.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static int Fingerprint(Transform root)
        {
            int children = root.childCount;
            int last = children > 0 ? root.GetChild(children - 1).GetHashCode() : 0;
            return (root.hierarchyCount * 397) ^ last;
        }

        private static void HideOutside(Transform root)
        {
            root.GetComponentsInChildren(true, _renderers);
            foreach (var r in _renderers)
            {
                if (r.forceRenderingOff || IsInRink(r.bounds) || (_rinkRoot && r.transform.IsChildOf(_rinkRoot))) continue;
                r.forceRenderingOff = true;
                _hidden.Add(r);
            }
            _renderers.Clear();
        }

        private static bool IsInRink(Bounds b)
        {
            return _rink.Contains(b.min) && _rink.Contains(b.max);
        }

        // From the rink itself, so a server with a bigger or smaller rink works too. Only the parts you see:
        // its invisible walls stand outside the boards and are 24 m high.
        private static Bounds RinkBounds(Level level, Transform rink)
        {
            Bounds bounds = level.Bounds;
            if (rink)
            {
                bool first = true;
                foreach (var r in rink.GetComponentsInChildren<MeshRenderer>())
                {
                    if (!r.enabled) continue;
                    if (first) bounds = r.bounds;
                    else bounds.Encapsulate(r.bounds);
                    first = false;
                }
            }
            bounds.Expand(new Vector3(SideMargin, TopMargin, SideMargin) * 2f);
            return bounds;
        }
    }
}
