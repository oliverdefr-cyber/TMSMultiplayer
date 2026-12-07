using Com.DeGenerals.TankMechanicSimulator;
using TMSMultiplayer.Net;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace TMSMultiplayer.Presence
{
    /// <summary>Reads the local player's state out of the game's PlayerManager.</summary>
    internal static class LocalPlayer
    {
        public static string SceneName => SceneManager.GetActiveScene().name;

        public static Camera Camera
        {
            get
            {
                var pm = PlayerManager.Instance;
                if (pm != null && pm.CameraReference != null) return pm.CameraReference;
                return Camera.main;
            }
        }

        public static PlayerState Capture()
        {
            var s = new PlayerState { Scene = SceneName };

            var pm = PlayerManager.Instance;
            if (pm == null || !pm.isActiveAndEnabled) return s;

            var cc = pm.CharacterControllerReference;
            var body = cc != null ? cc.transform : pm.transform;

            if (cc != null)
            {
                float height = cc.height * body.lossyScale.y;
                s.Feet = body.TransformPoint(cc.center) - Vector3.up * (height * 0.5f);
                s.Height = height;
            }
            else
            {
                s.Feet = pm.CurrentPosition;
                s.Height = 1.8f;
            }

            var cam = pm.CameraReference != null ? pm.CameraReference.transform : null;
            if (pm.FPPControlsOn && cam != null)
            {
                var e = cam.eulerAngles;
                s.Yaw = e.y;
                s.Pitch = e.x > 180f ? e.x - 360f : e.x;
            }
            else
            {
                // Overview / orbit camera: the camera is not where the body is, so use the body's facing.
                s.Yaw = body.eulerAngles.y;
                s.Pitch = 0f;
            }

            s.Posture = (byte)pm.CurrentPostureMode;
            if (pm.PlayerInsideTank) s.Flags |= PlayerFlags.InsideTank;
            if (pm.IsVehicleMode) s.Flags |= PlayerFlags.InVehicle;
            var light = pm.FlashLightReference;
            if (light != null && light.enabled && light.gameObject.activeInHierarchy) s.Flags |= PlayerFlags.Flashlight;

            s.HasBody = true;
            return s;
        }
    }
}
