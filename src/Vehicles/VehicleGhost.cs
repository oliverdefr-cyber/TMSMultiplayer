using UnityEngine;

namespace TMSMultiplayer.Vehicles
{
    /// <summary>One visible, display-only copy of a remote player's vehicle.</summary>
    internal sealed class VehicleGhost
    {
        public readonly string Key;
        public Transform Transform => _go != null ? _go.transform : null;

        private readonly GameObject _go;
        private readonly Transform[] _parts;
        private readonly Animator _driverAnimator;
        private readonly int _driverTrigger;
        private bool _driverSeated;

        private VehicleGhost(VehicleTemplate t)
        {
            Key = t.Key;
            _go = Object.Instantiate(t.Root);
            _go.name = "TMSMP_Ghost " + t.Key;
            Object.DontDestroyOnLoad(_go);

            var root = _go.transform;
            _parts = new Transform[t.PartPaths.Length];
            for (int i = 0; i < _parts.Length; i++)
                _parts[i] = t.PartPaths[i] != null ? root.Find(t.PartPaths[i]) : null;

            if (t.DriverPath != null)
            {
                var driver = root.Find(t.DriverPath);
                if (driver != null) driver.gameObject.SetActive(true);
            }
            if (t.AnimatorPath != null)
            {
                var a = root.Find(t.AnimatorPath);
                if (a != null) _driverAnimator = a.GetComponent<Animator>();
            }
            _driverTrigger = t.DriverTrigger;
        }

        public static VehicleGhost Create(string key)
        {
            var t = VehicleTemplates.Get(key);
            return t == null ? null : new VehicleGhost(t);
        }

        public void Apply(VehicleState s)
        {
            if (_go == null) return;
            if (!_go.activeSelf) { _go.SetActive(true); _driverSeated = false; }

            _go.transform.SetPositionAndRotation(s.Position, s.Rotation);
            if (s.PartPositions.Length == _parts.Length)
            {
                for (int i = 0; i < _parts.Length; i++)
                {
                    if (_parts[i] == null) continue;
                    _parts[i].localPosition = s.PartPositions[i];
                    _parts[i].localRotation = s.PartRotations[i];
                }
            }

            // Animator triggers only take once the object is active; seat the driver the frame after.
            if (!_driverSeated && _driverAnimator != null && _driverTrigger != 0 && _driverAnimator.isActiveAndEnabled)
            {
                _driverAnimator.SetTrigger(_driverTrigger);
                _driverSeated = true;
            }
        }

        public void Hide()
        {
            if (_go != null && _go.activeSelf) _go.SetActive(false);
        }

        public void Destroy()
        {
            if (_go != null) Object.Destroy(_go);
        }
    }
}
