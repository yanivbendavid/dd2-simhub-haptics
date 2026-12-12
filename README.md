# DD2 Haptics – Dragon's Dogma 2 → SimHub bass shakers

Pulses your bass shakers when you land a hit (or get hit) in Dragon's Dogma 2.

Dragon's Dogma 2 has no telemetry, so this uses two parts:

| Part | Where it runs | What it does |
|---|---|---|
| `lua/dd2_simhub_haptics.lua` | In the game, via [REFramework](https://github.com/praydog/REFramework) | Hooks `app.HitController` damage handling, works out whether you dealt or took the hit, and writes it to `reframework/data/dd2_simhub/hit.txt` |
| `plugin/` (SimHub plugin, C# / .NET Framework 4.8) | In SimHub | Watches that file and plays a short low-frequency thump on your shaker outputs, using the NAudio library that ships with SimHub |

## Features
- Separate frequencies for **your hits** and **hits on you**; strength scales with damage.
- Drives **several sound outputs at once**, with per-channel on/off for each hit type, a level slider and a Test button.
- **Import from ShakeIt** copies the outputs and channel names from your active ShakeIt Bass Shakers profile.
- Exposes SimHub properties `DD2HapticsPlugin.Pulse` (0–100), `HitCount` and `LastKind` for ShakeIt custom effects or dashboards.

## Install
1. Install REFramework for Dragon's Dogma 2 (`dinput8.dll` in the game folder).
2. Copy `lua/dd2_simhub_haptics.lua` to `<game>\reframework\autorun\`, and create the folder `<game>\reframework\data\dd2_simhub\`.
3. Build the plugin (`dotnet build -c Release` in `plugin/`; it references the DLLs in `C:\Program Files (x86)\SimHub` – edit `SimHubDir` in the `.csproj` if yours is elsewhere).
4. Copy `plugin\bin\Release\net48\DD2Haptics.dll` into the SimHub folder, restart SimHub and enable **DD2 Haptics**.
5. In the plugin page, check the outputs and channels, and set the hit file path if your game isn't in `D:\Games\Dragons Dogma 2`.

## Tuning in game
Press **Insert** → **Script Generated UI** → **DD2 SimHub Bass Shaker**: choose which hits pulse, set damage scaling, send a test pulse, and see the hit counters.
The first 40 hits are logged to `reframework/data/dd2_simhub/debug_hits.json`, which helps when adjusting hit detection.
