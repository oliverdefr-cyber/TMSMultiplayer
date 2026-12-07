# TMS Multiplayer

BepInEx 5 mod that adds Steam multiplayer to Tank Mechanic Simulator.

**v0.1.0: presence.** Host a friends-only Steam lobby, invite friends, see each other walk around the
same map (placeholder avatars with name tags, posture and flashlight), and text chat. Each player still
runs their own world and save; nothing about tanks, parts or money is synced yet.

## Install (players)
1. Install BepInEx 5 x64 (`BepInEx_win_x64_5.4.23.x`) into the game folder.
2. Copy `TMSMultiplayer.dll` into `BepInEx\plugins\TMSMultiplayer\`.
3. Everyone in a lobby needs the same mod version.

## Play
- `F7` opens the multiplayer window (key is configurable in `BepInEx\config\tmsmp.multiplayer.cfg`).
- **Host a game**, then **Invite friends** (opens the Steam overlay).
- Friends join by accepting the invite, or with **Join Game** on you in the Steam friends list.
- You only see players who are on the same map as you.

## Build
Requires the .NET SDK (8+) and BepInEx installed in the game. It compiles against the game's own
assemblies, so you don't need a NuGet download.

```powershell
dotnet build -c Release
```

The build copies the DLL into `BepInEx\plugins\TMSMultiplayer\`. If the game lives somewhere else,
pass `-p:GameDir="D:\path\to\TankMechanicSimulator"`. Pass `-p:Deploy=false` to skip the copy.

## Architecture
| File | Role |
|---|---|
| `src/Plugin.cs` | BepInEx entry, config, creates the persistent root object |
| `src/Net/LobbyManager.cs` | Steam lobby: host, join (invite / friends list / `+connect_lobby`), members |
| `src/Net/SteamTransport.cs` | `SteamNetworkingMessages` P2P over Steam relay, channel 7, lobby-members only |
| `src/Net/Protocol.cs` | Wire format `[version][type][payload]`, `PlayerState` |
| `src/Session.cs` | Glue: full-mesh presence broadcast at `SendRate` Hz, chat, remote lifecycle |
| `src/Presence/LocalPlayer.cs` | Reads `PlayerManager.Instance` (character controller, camera, posture) |
| `src/Presence/RemotePlayer.cs` | Avatar + 100 ms snapshot interpolation |
| `src/UI/MultiplayerUI.cs` | IMGUI window + chat overlay |

Game hooks used (namespace `Com.DeGenerals.TankMechanicSimulator`): `PlayerManager.Instance`,
`CharacterControllerReference`, `CameraReference`, `FPPControlsOn`, `CurrentPostureMode`,
`PlayerInsideTank`, `IsVehicleMode`, `FlashLightReference`, `DisableInput`, `SteamManager.Initialized`
(the game already calls `SteamAPI.RunCallbacks` every frame).

## Roadmap
1. ~~Presence + chat~~
2. Shared tank state: host-authoritative part removal and installation on the workshop tank (Harmony patches on the element/assembly code)
3. Shared inventory, money and contracts; host save streamed to clients on join
