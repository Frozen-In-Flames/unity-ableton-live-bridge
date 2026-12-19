# Unity Ableton Live Bridge (MusicBridge)

A single-file bridge that connects Unity to Ableton Live in both directions, over OSC through the [AbletonOSC](https://github.com/ideoforms/AbletonOSC) Remote Script. One core, two backends behind one interface:

- **Live backend:** drives a real Live set. Game state drives Live device parameters, scenes and clips; Live beats, bars and parameter changes drive the game.
- **Baked backend:** plays exported stems with Unity audio, with beat-quantized scene and clip launching on the audio clock (`AudioSettings.dspTime`). This is the shipping path.
- **Auto mode:** uses Live when it is running and falls back to baked after `fallbackAfterSeconds`. If Live appears later, the bridge switches up and re-fires the current music scene.

Game code only ever talks to `MusicBridge`, `GameVars` and `MusicAnalysis`, never to a backend directly. There are no packages to install and no OSC library: the codec is hand-written in the same file.

## Claims

1. One file, `MusicBridge.cs` (namespace `MusicBridgeKit`), zero dependencies, works in the Unity editor and in standalone builds.
2. Bidirectional control: game variables map to Live parameters and back, event triggers fire scenes and clips, Unity scene loads can fire music scenes, and Live beat and bar events reach game code.
3. The same game code runs against a live Ableton set during performance and authoring, and against baked stems in a shipped build, with automatic fallback between them.
4. Every AbletonOSC address used was verified against the AbletonOSC source and README (commit `0ca68214`, 2025-11-19), including listener addresses (`start_listen`, not `start_listening`), reply shapes (track and device ids prepended, empty clip slots as OSC null, `is_playing` as bool), and the `clip_trigger_quantization` enum values (0 none, 2 four bars, 3 two bars, 4 one bar, 7 quarter note).
5. Malformed OSC traffic cannot crash or corrupt the bridge: truncated packets, unterminated strings, unknown type tags and garbage are dropped silently.

## Implications

- A performer can play the game while Live is the instrument, and the shipped build keeps the same musical structure with no Live present.
- Authoring happens against the real set: the editor window mirrors tracks, scenes and clips, fires them, probes parameters, and writes mappings into the scene.
- Because the backend is swappable at runtime, a Live crash or a missing set degrades to baked audio instead of silence, and a set that starts late takes over cleanly.

## Methods

- A background thread receives UDP and enqueues parsed OSC messages. Everything else, including events and callbacks, runs on Unity's main thread inside `Update`.
- The Live backend polls `/live/song/get/tempo` until AbletonOSC answers, then subscribes to beat, playing state and tempo, mirrors the set (track names, scene count, clip names), and subscribes to mapped parameters. Only `/live/*` traffic counts as connection evidence, so Max for Live analysis packets cannot fake a connection. Six seconds without AbletonOSC traffic marks it disconnected.
- Quantized launches on the Live backend set Live's global `clip_trigger_quantization` before firing. That is a visible side effect in the open set, documented below.
- The Baked backend holds each launch as pending until a commit window (`bakedLookaheadSeconds`, default 0.1 s) before its boundary, so a rapid re-launch replaces the pending launch instead of double-scheduling. Commits use `PlayScheduled` on the DSP clock; a commit pushed past its boundary by a frame hitch advances by whole loop lengths so the stem enters in phase.
- Mappings scale game values through an optional curve into raw music values, with frame-rate independent smoothing. `Both` direction mappings suppress their own echo in both directions. Mappings added at runtime, or loaded from a manifest after start, subscribe automatically on the next frame.
- Static state (`GameVars`, `MusicAnalysis`, `Beat` and `Bar` subscribers) is cleared at subsystem registration, so Enter Play Mode Options with domain reload disabled cannot leak state between Play sessions.

## Proofs

Headless verification shipped in `Tests/` (Unity API stubs, .NET 8):

- **Compile:** `MusicBridge.cs` compiles with zero errors and zero warnings against the runtime surface (no `UNITY_EDITOR`, the player build shape) and against the editor surface (`UNITY_EDITOR`, both with and without `UNITY_2023_1_OR_NEWER`).
- **Tests:** 70 checks pass, covering the OSC codec (round trips for int, float, string, bool, int64 and null; bundles; the truncated packet from the verification list below; unterminated and unknown-tag packets), quantization mapping, the static reset hook, the Live backend protocol (outbound addresses captured through `OscLink.OnSend`, inbound replies injected in the exact shapes AbletonOSC sends), baked scheduling (second launch before the bar line wins, launch lands on the boundary, `Stop()` cancels pending launches, parameter convention and clamps), and component behavior (backend selection, mapping scaling into raw ranges, triggers, beat flow).
- **Address audit:** every `/live/...` address in the file was checked against the AbletonOSC handlers and README. This caught a real bug in the first draft, which used `start_listening` and `stop_listening`; AbletonOSC registers `start_listen` and `stop_listen`, so beat, tempo and parameter listeners would never have fired.

Run them with:

```sh
cd Tests
dotnet run --project MusicBridge.Tests.csproj
dotnet build MusicBridge.RuntimeCheck.csproj
```

**Not yet proven:** nobody has run this inside Unity or against a real Ableton Live set yet. The stubs stand in for the Unity API surface only; they do not emulate Unity audio rendering, scene serialization, or the editor GUI. Live integration, editor window behavior in a real project, and stem-swap seam quality are first-run verification items, listed below.

## Prerequisites

- **Unity:** 2021 LTS or newer is safest. Keep the filename `MusicBridge.cs`, because Unity requires it to match the MonoBehaviour class. No packages to install.
- **Ableton Live 11 or newer** with [AbletonOSC](https://github.com/ideoforms/AbletonOSC). Any Live edition works; Max for Live is only needed for the optional analysis device.
- **AbletonOSC setup:** install it into Live's Remote Scripts folder, then select it under Preferences, Link/Tempo/MIDI, Control Surface. Live should report that it is listening on port 11000. The bridge sends to **11000** and listens on **11001**.

## Setup

1. Drop `MusicBridge.cs` into `Assets/` and confirm it compiles with zero errors.
2. Add the **MusicBridge** component to an empty GameObject. It persists across scenes by default and destroys duplicates.
3. Open **Window, Music Bridge** to connect, mirror the Live set, fire clips and probe parameters. The window connects with the scene component's host and port settings when one exists, and disconnects when you enter Play Mode so only one owner holds port 11001.

## Using it from game code

```csharp
using MusicBridgeKit;

GameVars.Set("health", 0.4f);            // drives mappings configured in the inspector
MusicBridge.Trigger("boss_start");       // runs matching EventTriggers
MusicBridge.FireScene(3, Quantize.Bar);
MusicBridge.Beat += b => { };
MusicBridge.Bar += b => { };
float phase = MusicBridge.BeatPhase;     // 0..1 inside the current beat, for visuals
float rms = MusicAnalysis.Rms;           // also Low, Mid, High, Onset
```

Mappings, event triggers and Unity-scene to music-scene maps are lists on the component. They can be saved to and loaded from `StreamingAssets/MusicBridgeManifest.json` (context menu on the component, or the editor window), except on Android, where StreamingAssets is not a readable file path. Baked clips are not included in the manifest; they are scene assets.

Inspector fields worth knowing:

- `mode`: `Auto`, `LiveOnly`, or `BakedOnly`. Use `BakedOnly` on WebGL, consoles, and anywhere UDP sockets or threads are unavailable. WebGL player builds force `BakedOnly` with a warning.
- `liveHost`, `liveSendPort`, `liveListenPort`: where AbletonOSC is. `liveHost` accepts an IP or a hostname, so Live can run on another machine.
- `bindLoopbackOnly`: bind the listen socket to 127.0.0.1 only. Leave it off for LAN performer setups and Max for Live analysis from another machine; the default binds all interfaces.
- `fallbackAfterSeconds`: Auto mode wait before baked audio takes over.
- `visualLatencyOffsetSeconds`: delays `BeatPhase` so visuals can match Live audio arriving through Live's own output buffer. Positive values delay the phase.
- `bakedTempo`, `bakedBeatsPerBar`, `bakedLookaheadSeconds`: must match the exported stems. Raise the lookahead toward 0.25 if frame hitches make stem swaps land late.

## Things that will surprise you

- **Parameter values are raw Live values**, not 0 to 1. Use each mapping's `musicMin` and `musicMax` to scale. Track, device and parameter indices are 0-based positions in Live. Parameter index 0 is usually "Device On", so the first knob is often index 1. Use the window's probe slider to find the right index before writing a mapping.
- **Every quantized launch changes Live's global launch-quantization setting** in the open set, and it is never restored. That is how the Live backend implements `Quantize`.
- **Only one thing can own port 11001.** The editor window disconnects when you enter Play Mode, but a second running instance or another OSC tool will conflict. The window status line shows the last socket error.
- **Baked stems** must be exact-bar loops named `S{scene}_T{track}_{name}.wav`. The clip slot index equals the scene index. Set `bakedTempo` and `bakedBeatsPerBar` to match the stems. Baked parameter convention: device 0, parameter 0 is volume (0 to 1), 1 is low-pass cutoff in Hz (10 to 22000), and 2 is pitch (0.5 to 2).
- **Live cannot be embedded in a shipped game.** A build uses the Live backend only if Live is running on the same machine, or on another machine via `liveHost`. Otherwise it falls back to baked.
- **A misspelled `gameVariable`** in a mapping does nothing. The bridge now warns once per name after five seconds if the variable was never set, so check the console if a mapping looks dead.
- **Windows audio device conflict:** if Live holds the sound card through an exclusive ASIO driver, Unity may play nothing, and the reverse can also happen. Use a multi-client ASIO driver, separate interfaces, or run Live on WASAPI or MME while developing.
- **Baked mode ignores tempo changes.** The baked `Tempo` setter is a no-op because tempo is fixed by the rendered stems.

## Baked stem workflow

1. In Live, export per-track loops (File, Export Audio/Video). Enable **Render as Loop** so reverb and delay tails wrap instead of cutting off. Use WAV/PCM; MP3 adds padding that breaks loop length.
2. Name files `S{scene}_T{track}_{name}.wav`, for example `S0_T0_Drums.wav`, `S1_T0_DrumsBoss.wav`. Every loop must be an exact number of bars at `bakedTempo`, and the stem sample rate should match the Unity project.
3. In Unity, set the clips to Decompress On Load with Preload Audio Data on, put them in a folder, and use the window's **Build Baked Set** button.
4. If stem swaps click at the seam, first add 5 ms fades at the head and tail of each exported loop. If that is not enough, a DSP-thread fade component in its own file is the proper fix; it is not included here.

## Analysis feed (optional)

A Max for Live device can send OSC to port 11001:

```
/mb/analysis  rms low mid high     (floats 0..1)
/mb/onset     strength             (float 0..1)
```

The bridge already receives these into `MusicAnalysis`. The device itself has to be built in Max and is not included. When the Baked backend is active, analysis is computed inside Unity from the output mix; that path is prototype-grade, so use the Max for Live feed if you need precision.

## What is not included

- The Max for Live analysis device (above).
- Ableton Link. It needs a native plugin, so sync currently runs over OSC. Visuals against Live audio can feel late or jittery because Live audio leaves through Live's own buffer and OSC arrives with timing jitter; use `BeatPhase` with `visualLatencyOffsetSeconds`, and measure rather than assume.
- Stem export. Live's API cannot export audio, so stems are exported manually and imported with Build Baked Set.
- Return and master track addressing. Indices address regular tracks; check the AbletonOSC README for how return and master tracks are addressed.
- Mid-song time signature changes. The bridge reads the signature numerator on connect and does not track changes during a song.

## First-run verification

1. It compiles in the editor and in the target build profile, and the window opens.
2. With Live running, the window shows "Connected" and mirrors the tracks and scenes. Beat events show up in `MusicBridge.Beat`.
3. Send the truncated packet `b"/live/song/get/tempo\x00\x00\x00\x00,f"` to `127.0.0.1:11001`. `Tempo` should be unchanged and the console should stay silent. (This case is also covered by the headless tests.)
4. In baked mode, two `FireScene(..., Quantize.Bar)` calls before the bar line should play only the second. `Stop()` should cancel pending launches. With Live closed, `Auto` should log `Active backend: Baked` after the timeout. (Also covered headlessly; confirm with real audio.)
5. Test the Baked backend by itself with `mode = BakedOnly` and one two-stem scene before relying on Auto. Add one mapping at a time and confirm indices with the probe slider first.

If nothing connects, check in order: AbletonOSC selected as a Control Surface and Live's log showing it listening; nothing else owning port 11001; the OS firewall prompt on first run (a rejected prompt blocks replies); the editor window status line for the last socket error.

## Repository layout

- `MusicBridge.cs`: the whole bridge. This is the file you copy into a Unity project.
- `Tests/`: headless compile checks and the 70-check test suite against Unity API stubs.
- `docs/index.html`: a labeled simulation of the signal flow (not a recording of Unity or Live).

## License

Apache-2.0. See `LICENSE`.

Ableton and Ableton Live are trademarks of Ableton AG. This project is an independent bridge and is not affiliated with or endorsed by Ableton. AbletonOSC is a separate project by its own authors.
