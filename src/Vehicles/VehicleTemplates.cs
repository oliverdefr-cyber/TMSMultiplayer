using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace TMSMultiplayer.Vehicles
{
    internal sealed class VehicleTemplate
    {
        public string Key;
        public GameObject Root;        // stripped, lives under an inactive holder
        public string[] PartPaths;     // aligned with VehicleRig.CollectParts
        public string DriverPath;      // CharacterParent
        public string AnimatorPath;    // CharacterAnimator
        public int DriverTrigger;      // animator trigger hash the game uses for jeep/quad seating
    }

    /// <summary>
    /// Visual-only copies of jeep/quad prefabs, cloned from vehicles found in the local scenes and kept
    /// across scene loads. Cloned under an inactive parent so no game script ever wakes up, then stripped
    /// down to meshes, so a ghost can never drive, collide, make noise or touch game state.
    /// </summary>
    internal static class VehicleTemplates
    {
        private static readonly Dictionary<string, VehicleTemplate> Cache = new Dictionary<string, VehicleTemplate>();
        private static Transform _holder;
        private static float _nextScan;

        public static VehicleTemplate Get(string key)
        {
            if (Cache.TryGetValue(key, out var t) && t.Root != null) return t;
            if (Time.unscaledTime >= _nextScan)
            {
                _nextScan = Time.unscaledTime + 2f;
                Scan();
                if (Cache.TryGetValue(key, out t) && t.Root != null) return t;
            }
            return null;
        }

        /// <summary>Clones any jeep/quad prefab not cached yet. Called on scene load and on demand.</summary>
        public static void Scan()
        {
            var pm = Com.DeGenerals.TankMechanicSimulator.PlayerManager.Instance;
            foreach (var vc in Object.FindObjectsOfType<global::VehicleController>())
            {
                if (vc == null) continue;
                var key = VehicleRig.KeyOf(vc);
                if (Cache.TryGetValue(key, out var existing) && existing.Root != null) continue;
                // Never clone a vehicle the local player is sitting in: the clone would copy the player.
                if (vc.PlayerInside || (pm != null && pm.transform.IsChildOf(vc.transform))) continue;

                try
                {
                    Cache[key] = Build(vc, key);
                    Plugin.Log.LogInfo($"Vehicle template ready: {key} ({Cache[key].PartPaths.Length} animated parts)");
                }
                catch (System.Exception e)
                {
                    Plugin.Log.LogWarning($"Could not build vehicle template {key}: {e.Message}");
                }
            }
        }

        private static VehicleTemplate Build(global::VehicleController vc, string key)
        {
            if (_holder == null)
            {
                var h = new GameObject("TMSMP_VehicleTemplates");
                h.SetActive(false);
                Object.DontDestroyOnLoad(h);
                _holder = h.transform;
            }

            var root = vc.transform;
            var parts = VehicleRig.CollectParts(vc);
            var paths = new string[parts.Count];
            for (int i = 0; i < parts.Count; i++) paths[i] = VehicleRig.PathOf(parts[i], root);

            var t = new VehicleTemplate
            {
                Key = key,
                PartPaths = paths,
                DriverPath = vc.CharacterParent != null ? VehicleRig.PathOf(vc.CharacterParent.transform, root) : null,
                AnimatorPath = vc.CharacterAnimator != null ? VehicleRig.PathOf(vc.CharacterAnimator.transform, root) : null,
                DriverTrigger = ReadTriggerHash(vc),
            };

            // Instantiate under the inactive holder: Awake/OnEnable of the copied game scripts never run.
            var clone = Object.Instantiate(vc.gameObject, _holder, false);
            clone.name = "Template " + key;
            clone.transform.localPosition = Vector3.zero;
            clone.transform.localRotation = Quaternion.identity;
            Strip(clone);
            t.Root = clone;
            return t;
        }

        private static int ReadTriggerHash(global::VehicleController vc)
        {
            // The game seats its driver model with a jeep- or quad-specific trigger; the hash lives in a private field.
            var name = vc.IsJeep ? "_CharacterAnimatorIsJeepHash" : "_CharacterAnimatorIsQuadHash";
            var f = typeof(global::VehicleController).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            return f != null && f.FieldType == typeof(int) ? (int)f.GetValue(vc) : 0;
        }

        private static void Strip(GameObject go)
        {
            // Scripts first: they are what [RequireComponent]s the physics parts.
            foreach (var c in go.GetComponentsInChildren<MonoBehaviour>(true)) Object.DestroyImmediate(c);
            foreach (var c in go.GetComponentsInChildren<Joint>(true)) Object.DestroyImmediate(c);
            foreach (var c in go.GetComponentsInChildren<Collider>(true)) Object.DestroyImmediate(c); // incl. WheelCollider
            foreach (var c in go.GetComponentsInChildren<Rigidbody>(true)) Object.DestroyImmediate(c);
            foreach (var c in go.GetComponentsInChildren<Camera>(true)) Object.DestroyImmediate(c);
            foreach (var c in go.GetComponentsInChildren<AudioListener>(true)) Object.DestroyImmediate(c);
            foreach (var c in go.GetComponentsInChildren<AudioSource>(true)) Object.DestroyImmediate(c);
            foreach (var c in go.GetComponentsInChildren<Light>(true)) c.enabled = false;
            foreach (var ps in go.GetComponentsInChildren<ParticleSystem>(true))
            {
                var em = ps.emission;
                em.enabled = false;
                ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            }
            foreach (var tr in go.GetComponentsInChildren<Transform>(true)) tr.gameObject.layer = 2; // Ignore Raycast
        }
    }
}
