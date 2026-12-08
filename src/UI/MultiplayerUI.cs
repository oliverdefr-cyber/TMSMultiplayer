using Com.DeGenerals.TankMechanicSimulator;
using Steamworks;
using TMSMultiplayer.Net;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace TMSMultiplayer.UI
{
    /// <summary>IMGUI lobby window (toggle with the menu key) plus a fading chat overlay.</summary>
    internal sealed class MultiplayerUI : MonoBehaviour
    {
        private const int WindowId = 0x7A5;
        private const string ChatControl = "tmsmp_chat";
        private const float OverlaySeconds = 10f;

        private bool _open;
        private Rect _window = new Rect(40, 40, 380, 460);
        private Vector2 _chatScroll;
        private string _chatInput = "";
        private bool _focusChat;

        // While open, input is blocked through FirstPersonController.AllowInput, the flag the game itself
        // gates movement and mouse look with. (PlayerManager.DisableInput is NOT a live flag: the game only
        // reads it inside EnableFPPControls, so setting it froze players until the next pause/unpause.)
        // Cursor state is restored only for the same player in the same scene.
        private PlayerManager _heldPlayer;
        private CursorLockMode _prevLock;
        private bool _prevCursorVisible;
        private int _sceneAtOpen = -1;

        private void OnEnable() => SceneManager.sceneLoaded += OnSceneLoaded;
        private void OnDisable() => SceneManager.sceneLoaded -= OnSceneLoaded;

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            // Never carry the window (and its input lock) across a level load.
            if (_open && mode == LoadSceneMode.Single) Close();
        }

        private void Update()
        {
            if (Input.GetKeyDown(Plugin.MenuKey.Value))
            {
                if (_open) Close();
                else Open();
            }
        }

        private void LateUpdate()
        {
            if (!_open) return;

            var pm = PlayerManager.Instance;
            if (pm == null) return; // main menu: cursor is already free, nothing to hold

            if (_heldPlayer != pm)
            {
                _heldPlayer = pm;
                _prevLock = Cursor.lockState;
                _prevCursorVisible = Cursor.visible;
            }

            // The game re-locks the cursor and re-allows input on its own; keep both released while open.
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
            var fpc = pm.FirstPersonControllerReference;
            if (fpc != null) fpc.AllowInput = false;
        }

        private void Open()
        {
            _open = true;
            _heldPlayer = null;
            _sceneAtOpen = SceneManager.GetActiveScene().handle;
            _focusChat = true;
        }

        private void Close()
        {
            _open = false;
            GUI.FocusControl(null);

            var pm = PlayerManager.Instance;
            if (_heldPlayer != null && _heldPlayer == pm)
            {
                // Hand input back exactly as the game's ManageCameraControls would set it now.
                var fpc = pm.FirstPersonControllerReference;
                if (fpc != null) fpc.AllowInput = fpc.enabled && !pm.DisableInput;

                if (SceneManager.GetActiveScene().handle == _sceneAtOpen)
                {
                    Cursor.lockState = _prevLock;
                    Cursor.visible = _prevCursorVisible;
                }
            }
            _heldPlayer = null;
        }

        private void OnGUI()
        {
            var s = Session.Instance;
            if (s == null) return;

            if (_open) _window = GUILayout.Window(WindowId, _window, DrawWindow, "TMS Multiplayer " + Plugin.Version);
            else DrawOverlay(s);

            if (Updater.NoticeVisible) DrawBanner(12f, Updater.Notice);
            if (_notice != null && Time.unscaledTime < _noticeUntil) DrawBanner(Screen.height * 0.3f, _notice);
        }

        private static string _notice;
        private static float _noticeUntil;

        /// <summary>Short message in the middle of the screen, e.g. why a button did nothing.</summary>
        public static void ShowNotice(string text)
        {
            _notice = text;
            _noticeUntil = Time.unscaledTime + 4f;
        }

        private static void DrawBanner(float y, string text)
        {
            var rect = new Rect(Screen.width / 2f - 300f, y, 600f, 26f);
            var prev = GUI.color;
            GUI.color = new Color(0f, 0f, 0f, 0.7f);
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
            GUI.color = Color.white;
            var style = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter };
            GUI.Label(rect, text, style);
            GUI.color = prev;
        }

        private void DrawWindow(int id)
        {
            var s = Session.Instance;

            // Enter sends chat; handled before the TextField so it isn't swallowed.
            var e = Event.current;
            if (e.type == EventType.KeyDown && (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter)
                && GUI.GetNameOfFocusedControl() == ChatControl)
            {
                s.SendChat(_chatInput);
                _chatInput = "";
                _chatScroll.y = float.MaxValue;
                e.Use();
            }

            GUILayout.Label(s.Status);
            if (Updater.Notice != null) GUILayout.Label(Updater.Notice);
            GUILayout.Space(4);

            if (!s.Ready)
            {
                GUILayout.Label("Multiplayer needs Steam. Waiting for it to initialize.");
            }
            else if (!s.Lobby.InLobby)
            {
                GUI.enabled = !s.Lobby.Busy;
                if (GUILayout.Button("Host a game (friends only)", GUILayout.Height(30))) s.Host();
                GUI.enabled = true;
                GUILayout.Label("To join: accept a friend's Steam invite, or use \"Join Game\" on them in your Steam friends list. Everyone needs the same mod version.");
            }
            else
            {
                DrawPlayers(s);
                DrawWorld(s);
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Invite friends")) s.Invite();
                if (GUILayout.Button("Leave")) s.Leave();
                GUILayout.EndHorizontal();
            }

            if (s.Ready && GUILayout.Button(s.EchoEnabled ? "Stop echo test" : "Echo test: show my own ghost"))
                s.ToggleEcho();

            var world = World.WorldSync.Instance;
            if (world != null && !s.Lobby.InLobby)
            {
                if (world.ClientStatus != null) GUILayout.Label(world.ClientStatus);
                GUI.enabled = world.CanSelfTest;
                if (GUILayout.Button("World test: reload my world as a client would")) world.SelfTest();
                GUI.enabled = true;
            }

            GUILayout.Space(6);
            GUILayout.Label("Chat");
            _chatScroll = GUILayout.BeginScrollView(_chatScroll, GUILayout.Height(170));
            foreach (var line in s.Chat) GUILayout.Label(Format(line));
            GUILayout.EndScrollView();

            GUI.enabled = s.Ready && s.Lobby.InLobby;
            GUI.SetNextControlName(ChatControl);
            _chatInput = GUILayout.TextField(_chatInput, Protocol.MaxChatLength);
            GUI.enabled = true;
            if (_focusChat) { GUI.FocusControl(ChatControl); _focusChat = false; }

            GUILayout.Label($"{Plugin.MenuKey.Value}: close", GUI.skin.label);
            GUI.DragWindow();
        }

        private static void DrawPlayers(Session s)
        {
            var owner = s.Lobby.Owner;
            var scene = Presence.LocalPlayer.SceneName;
            float now = Time.unscaledTime;

            GUILayout.Label($"Players ({s.Remotes.Count + 1}/{Plugin.MaxPlayers.Value}):");
            GUILayout.Label("  " + SteamFriends.GetPersonaName() + " (you)" + (owner == SteamUser.GetSteamID() ? " [host]" : ""));
            foreach (var r in s.Remotes.Values)
            {
                string where = r.IsTimedOut(now) ? "connecting..."
                    : !r.Latest.HasBody ? "in menus"
                    : r.Latest.Scene == scene ? "here"
                    : "in " + r.Latest.Scene;
                string version = r.ModVersion != null && r.ModVersion != Plugin.Version ? $" (v{r.ModVersion}!)" : "";
                GUILayout.Label($"  {r.Name}{(r.Id == owner ? " [host]" : "")} - {where}{version}");
            }
        }

        private static void DrawWorld(Session s)
        {
            var world = World.WorldSync.Instance;
            if (world == null) return;

            var parts = Coop.PartSync.Instance;
            if (parts != null && (parts.Sent > 0 || parts.Applied > 0))
                GUILayout.Label($"Part changes: {parts.Sent} sent, {parts.Applied} received");

            if (s.Lobby.IsHost)
            {
                var status = world.HostStatus;
                if (status != null) GUILayout.Label(status);
                return;
            }

            if (world.ClientStatus != null) GUILayout.Label(world.ClientStatus);
            GUI.enabled = !world.ClientBusy;
            string label = World.WorldSync.InHostWorld ? "Reload host's world" : "Load host's world";
            if (!World.GameWorld.InMenu) label += " (saves and goes to menu)";
            if (GUILayout.Button(label)) world.RequestHostWorld();
            GUI.enabled = true;
        }

        private static void DrawOverlay(Session s)
        {
            if (s.Chat.Count == 0) return;
            float now = Time.unscaledTime;
            const int maxLines = 6;
            float y = Screen.height - 40f;

            for (int i = s.Chat.Count - 1, shown = 0; i >= 0 && shown < maxLines; i--)
            {
                var line = s.Chat[i];
                float age = now - line.Time;
                if (age > OverlaySeconds) break;

                var prev = GUI.color;
                float alpha = Mathf.Clamp01((OverlaySeconds - age) / 2f);
                var rect = new Rect(20f, y - 22f * (shown + 1), 700f, 22f);
                var text = Format(line);
                GUI.color = new Color(0f, 0f, 0f, alpha);
                GUI.Label(new Rect(rect.x + 1, rect.y + 1, rect.width, rect.height), text);
                GUI.color = new Color(1f, 1f, 1f, alpha);
                GUI.Label(rect, text);
                GUI.color = prev;
                shown++;
            }
        }

        private static string Format(ChatLine line)
        {
            return line.Author == null ? "* " + line.Text : line.Author + ": " + line.Text;
        }
    }
}
