using System.Runtime.InteropServices;

namespace Cascaded.Audio;

[StructLayout(LayoutKind.Sequential)]
public readonly record struct AudioRoomEcho(float DelayMs, float Pan, float Gain);

/// <summary>Immutable V1 chamber topology. Bass decay must not exceed broadband decay.
/// ExclusiveSend=1 suppresses the shared send while this insert is active.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct AudioRoomConfig(
    float DecaySeconds, float BassDecaySeconds, float BassHz, float DampingHz,
    float WetLowCutHz, float WetHighCutHz, float PreDelayMs,
    float WallShare, float TailSame, float TailCross,
    float ColorLowHz, float ColorHighHz, float ColorLowCents, float ColorHighCents,
    float EchoCutHz, float ColorGain,
    double ColorLowRateHz, double ColorHighRateHz, double BlendSeconds,
    double AttackSeconds, double ReleaseSeconds,
    AudioRoomEcho FirstEcho, AudioRoomEcho SecondEcho, AudioRoomEcho ThirdEcho,
    int ExclusiveSend = 1)
{
    public static AudioRoomConfig Default => new(
        2, 1.5f, 300, 5500, 120, 6000, 25, .1f, .95f, .3f,
        500, 700, 0, 0, 400, 1, 0, 0, .12, .2, .2,
        new(200, -.4f, .04f), new(450, .5f, .03f), new(700, 0, .02f));
}

/// <summary>Live targets. Gains are linear, cutoff is in Hz.
/// Depth blends the clear return with a filtered, modulated echo path (0..1).</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct AudioRoomMix(
    double Direct, double Diffuse, double CutoffHz, double Walls, double Rear, double Depth = 0);
