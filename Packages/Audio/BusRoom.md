# Stereo room insert V1

Use one prepared insert per child bus (Bgm, Sfx, Ui or Voice). It is off by default. The C API and `AudioEngineRuntime` share the same sequential data layouts. No change is required in play parameters or the existing 3D spatializer.

```cs
if (!AudioEngineRuntime.SupportsBusRoom)
    throw new NotSupportedException("Stage the V1 audio package.");
rt.PrepareBusRoom(AudioBus.Sfx, AudioRoomConfig.Default);
rt.SetBusRoom(AudioBus.Sfx, new AudioRoomMix(.8, .6, 12000, .18, .08));
rt.SetBusGain(AudioBus.Sfx, .7f);
rt.SetBusRoom(AudioBus.Sfx, null);
```

- Prepare on the serialized control thread. Storage is owned by the mixer until shutdown. Repeating a configuration preserves the room. Changing the delay topology requires a fresh mixer. Send only the six live targets while playing. Native functions return zero on rejection. The managed room API reports rejected operations as exceptions.
- Chain order is bus filter → room insert → bus fader → ducking and master. A gain-only child snapshot preserves filter, send, mute, solo and room. ExclusiveSend=1 blocks the shared return on that bus while active. Zero allows both. Bypass is immediate and continues rendering the room internally. Use smoothed target changes for audible transitions. A fully muted bus stops feeding the delay lines while existing tails decay.
- The insert has three pairs of side reflections, a fixed 87 ms rear reflection, two diffusers per channel and an eight-path orthogonal feedback network. Depth crossfades to a modulated low-pass pair and three late echoes. Times, gains and widths stay independent of block boundaries. The soft knee begins at 0.72 with a ceiling of 0.95. This insert is not a transparent unity gain path. Use bypass for a dry reference.
- Times are seconds except PreDelayMs (1–87) and echo delays (1–2000). Decay is 0.05–20 s, bass decay 0.05 s through the broadband decay. Blend, attack and release are 0.001–10 s. Filter frequencies are 20–24000 Hz, live cutoff 40–24000 Hz, limited by the sample rate. Wet low cut must be below high cut. Modulation is up to ±1200 cents at ±20 Hz. WallShare is 0–0.5, each tail coefficient ±2, color gain 0–2. Echo pan is ±1, echo gain 0–1. Live gains are 0–4, depth 0–1. Invalid values are rejected before publication.
- `SetVoicePan` opts a non-spatial voice into a listener-independent equal-power pan. A centered mono input gives 0.707 per channel. Pass pan in [−1, 1] and occlusion in [0, 1]. Zero fully bypasses occlusion after a four-millisecond ramp. The panner preserves the voice's channel routing, so use mono for point sources.

Offline coverage lives in `Test/Audio/AudioMixerTests.cpp` and `Test/Audio/AudioPackageTests`. Use a Release build with CA_AUDIO_TESTS enabled and matching native and managed binaries.
