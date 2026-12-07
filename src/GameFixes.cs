using System.Collections;
using System.Reflection;
using Com.DeGenerals.TankMechanicSimulator;
using Rewired;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace TMSMultiplayer
{
    /// <summary>
    /// Works around vanilla bugs that hurt multiplayer sessions.
    ///
    /// ControllerManager.Init: GameManager calls it while loading a level, sometimes before Rewired is
    /// initialized ("Rewired is not initialized" in Player.log). It then throws on its first line
    /// (ReInput.players is null), never sets up input maps and stays uninitialized. Happens without any
    /// mods. Re-running Init once Rewired is ready finishes what the game meant to do.
    /// </summary>
    internal sealed class GameFixes : MonoBehaviour
    {
        private static readonly FieldInfo InitializedField =
            typeof(ControllerManager).GetField("_Initialized", BindingFlags.Instance | BindingFlags.NonPublic);

        private Coroutine _running;

        private void OnEnable() => SceneManager.sceneLoaded += OnSceneLoaded;
        private void OnDisable() => SceneManager.sceneLoaded -= OnSceneLoaded;

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            StartCoroutine(ScanVehiclesSoon());

            if (InitializedField == null) return; // game changed; do nothing rather than guess
            if (_running != null) StopCoroutine(_running);
            _running = StartCoroutine(RepairControllerManager());
        }

        // Clone parked jeeps/quads into ghost templates while nobody sits in them.
        private static IEnumerator ScanVehiclesSoon()
        {
            yield return new WaitForSecondsRealtime(3f);
            Vehicles.VehicleTemplates.Scan();
        }

        private IEnumerator RepairControllerManager()
        {
            // Give the game's own level init time to run (and possibly fail) first.
            var wait = new WaitForSecondsRealtime(1f);
            ControllerManager cm = null;
            for (int i = 0; i < 30; i++)
            {
                yield return wait;

                cm = FindObjectOfType<ControllerManager>();
                if (cm == null || !ReInput.isReady) continue;
                if ((bool)InitializedField.GetValue(cm)) yield break; // game got it right this time

                try
                {
                    cm.Init();
                    Plugin.Log.LogInfo("Repaired ControllerManager (game init ran before Rewired was ready).");
                }
                catch (System.Exception e)
                {
                    Plugin.Log.LogWarning($"ControllerManager repair failed: {e.Message}");
                }
                yield break;
            }

            Plugin.Log.LogInfo($"ControllerManager repair skipped in {SceneManager.GetActiveScene().name}: " +
                               $"found={(cm != null)}, ReInput.isReady={ReInput.isReady}" +
                               (cm != null ? $", initialized={(bool)InitializedField.GetValue(cm)}" : ""));
        }
    }
}
