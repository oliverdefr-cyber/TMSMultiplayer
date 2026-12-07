using System.Collections.Generic;
using Steamworks;
using TMSMultiplayer.Net;
using TMSMultiplayer.Vehicles;
using UnityEngine;

namespace TMSMultiplayer.Presence
{
    /// <summary>
    /// A placeholder avatar (capsule body, head with visor, name tag, optional flashlight) driven by
    /// interpolated snapshots rendered ~100 ms in the past to hide network jitter.
    /// </summary>
    internal sealed class RemotePlayer
    {
        private const float InterpolationDelay = 0.1f;
        private const float TimeoutSeconds = 5f;
        private const int MaxSnapshots = 32;
        private const int PostureProne = 2; // PlayerPostureMode.Prone

        public readonly CSteamID Id;
        public string Name;
        public string ModVersion;
        public float LastHeard = -999f;
        public PlayerState Latest;

        private struct Snapshot { public float Time; public PlayerState State; }
        private readonly List<Snapshot> _snapshots = new List<Snapshot>();

        private GameObject _root;
        private Transform _body, _head, _label;
        private TextMesh _labelText;
        private Light _flashlight;
        private VehicleGhost _ghost;

        public RemotePlayer(CSteamID id, string name)
        {
            Id = id;
            Name = name;
        }

        public bool IsTimedOut(float now) => now - LastHeard > TimeoutSeconds;

        public void Push(PlayerState state, float now)
        {
            Latest = state;
            LastHeard = now;
            if (!state.HasBody) { _snapshots.Clear(); return; }
            _snapshots.Add(new Snapshot { Time = now, State = state });
            if (_snapshots.Count > MaxSnapshots) _snapshots.RemoveAt(0);
        }

        public void Tick(float now, string localScene, Camera localCamera)
        {
            bool visible = Latest.HasBody
                           && _snapshots.Count > 0
                           && Latest.Scene == localScene
                           && !IsTimedOut(now);

            if (!visible)
            {
                if (_root != null && _root.activeSelf) _root.SetActive(false);
                _ghost?.Hide();
                return;
            }

            if (_root == null) Build();
            if (!_root.activeSelf) _root.SetActive(true);

            var s = Sample(now - InterpolationDelay);
            if (s.Vehicle != null && EnsureGhost(s.Vehicle.Key))
            {
                // Driving: the vehicle ghost (with the game's own driver model) replaces the capsule.
                _ghost.Apply(s.Vehicle);
                _body.gameObject.SetActive(false);
                _head.gameObject.SetActive(false);
                _label.position = _ghost.Transform.position + Vector3.up * 2.6f;
            }
            else
            {
                _ghost?.Hide();
                _body.gameObject.SetActive(true);
                _head.gameObject.SetActive(true);
                Apply(s);
            }

            if (_label != null)
            {
                _label.gameObject.SetActive(Plugin.ShowNameTags.Value);
                if (localCamera != null)
                    _label.rotation = Quaternion.LookRotation(_label.position - localCamera.transform.position);
            }
        }

        private PlayerState Sample(float t)
        {
            int last = _snapshots.Count - 1;
            if (last == 0 || t <= _snapshots[0].Time) return _snapshots[0].State;
            if (t >= _snapshots[last].Time) return _snapshots[last].State;

            for (int i = 0; i < last; i++)
            {
                var a = _snapshots[i];
                var b = _snapshots[i + 1];
                if (t > b.Time) continue;

                // Teleports (respawn, scene spawn) snap instead of sliding across the map.
                if ((b.State.Feet - a.State.Feet).sqrMagnitude > 100f) return b.State;

                float k = Mathf.InverseLerp(a.Time, b.Time, t);
                var s = b.State;
                s.Feet = Vector3.Lerp(a.State.Feet, b.State.Feet, k);
                s.Height = Mathf.Lerp(a.State.Height, b.State.Height, k);
                s.Yaw = Mathf.LerpAngle(a.State.Yaw, b.State.Yaw, k);
                s.Pitch = Mathf.Lerp(a.State.Pitch, b.State.Pitch, k);
                s.Vehicle = VehicleState.Lerp(a.State.Vehicle, b.State.Vehicle, k);
                return s;
            }
            return _snapshots[last].State;
        }

        private void Apply(PlayerState s)
        {
            var yaw = Quaternion.Euler(0f, s.Yaw, 0f);
            bool prone = s.Posture == PostureProne;
            float height = Mathf.Max(0.4f, s.Height);

            if (prone)
            {
                _body.SetPositionAndRotation(s.Feet + Vector3.up * 0.3f, yaw * Quaternion.Euler(90f, 0f, 0f));
                _body.localScale = new Vector3(0.6f, 0.8f, 0.6f);
                _head.position = s.Feet + Vector3.up * 0.35f + yaw * Vector3.forward * 0.95f;
            }
            else
            {
                _body.SetPositionAndRotation(s.Feet + Vector3.up * (height * 0.5f), yaw);
                _body.localScale = new Vector3(0.6f, height * 0.5f, 0.6f);
                _head.position = s.Feet + Vector3.up * (height - 0.1f);
            }
            _head.rotation = yaw * Quaternion.Euler(s.Pitch, 0f, 0f);

            _label.position = _head.position + Vector3.up * 0.45f;
            _flashlight.enabled = (s.Flags & PlayerFlags.Flashlight) != 0;
        }

        private void Build()
        {
            _root = new GameObject($"TMSMP_Remote_{Name}");
            Object.DontDestroyOnLoad(_root);

            var color = Color.HSVToRGB((Id.m_SteamID % 360UL) / 360f, 0.65f, 0.95f);
            var material = MakeMaterial(color);

            _body = MakePrimitive(PrimitiveType.Capsule, "Body", material).transform;
            _head = MakePrimitive(PrimitiveType.Sphere, "Head", material).transform;
            _head.localScale = Vector3.one * 0.3f;

            var visor = MakePrimitive(PrimitiveType.Cube, "Visor", MakeMaterial(Color.black)).transform;
            visor.SetParent(_head, false);
            visor.localPosition = new Vector3(0f, 0.1f, 0.42f);
            visor.localScale = new Vector3(0.75f, 0.25f, 0.3f);

            var lightGo = new GameObject("Flashlight");
            lightGo.transform.SetParent(_head, false);
            lightGo.transform.localPosition = new Vector3(0f, 0f, 0.6f);
            _flashlight = lightGo.AddComponent<Light>();
            _flashlight.type = LightType.Spot;
            _flashlight.range = 18f;
            _flashlight.spotAngle = 55f;
            _flashlight.intensity = 1.6f;
            _flashlight.enabled = false;

            var labelGo = new GameObject("NameTag");
            labelGo.transform.SetParent(_root.transform, false);
            _label = labelGo.transform;
            _labelText = labelGo.AddComponent<TextMesh>();
            _labelText.text = Name;
            _labelText.anchor = TextAnchor.MiddleCenter;
            _labelText.alignment = TextAlignment.Center;
            _labelText.fontSize = 64;
            _labelText.characterSize = 0.025f;
            _labelText.color = color;
            var font = LoadBuiltinFont();
            if (font != null)
            {
                _labelText.font = font;
                labelGo.GetComponent<MeshRenderer>().sharedMaterial = font.material;
            }
        }

        private GameObject MakePrimitive(PrimitiveType type, string name, Material material)
        {
            var go = GameObject.CreatePrimitive(type);
            go.name = name;
            go.layer = 2; // Ignore Raycast: keeps the game's interaction raycasts from hitting avatars
            Object.Destroy(go.GetComponent<Collider>()); // never block the local player
            if (material != null) go.GetComponent<Renderer>().sharedMaterial = material;
            go.transform.SetParent(_root.transform, false);
            return go;
        }

        private static Material MakeMaterial(Color color)
        {
            var shader = Shader.Find("Standard");
            if (shader == null) return null;
            return new Material(shader) { color = color };
        }

        private static Font LoadBuiltinFont()
        {
            try { return Resources.GetBuiltinResource<Font>("Arial.ttf"); }
            catch { }
            try { return Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf"); }
            catch { }
            return null;
        }

        private bool EnsureGhost(string key)
        {
            if (_ghost != null && _ghost.Key == key) return true;
            _ghost?.Destroy();
            _ghost = VehicleGhost.Create(key); // null if this map has no copy of that vehicle to clone
            return _ghost != null;
        }

        public void Destroy()
        {
            if (_root != null) Object.Destroy(_root);
            _root = null;
            _ghost?.Destroy();
            _ghost = null;
        }
    }
}
