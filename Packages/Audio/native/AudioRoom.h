#pragma once
#include "AudioDsp.h"
#include <vector>
#include <cstddef>
#include <cstring>

namespace cascaded::audio {

// Control-thread construction. One fixed topology per prepared bus.
// Only the audio thread changes the active mix and delay/filter state.
class BusRoom {
    struct Stereo { float l = 0, r = 0; };
    using View = ca_audio_room_mix_t;
    using Config = ca_audio_room_config_t;
    Config config{};

    // A private stereo room. Eight unequal paths and an orthogonal Hadamard
    // feedback matrix diffuse sustained notes without borrowing a voice or
    // putting any part of the tail on the engine's shared ReverbReturn.
    struct Room {
        struct Line {
            std::vector<float> audio;
            uint32_t pos = 0;
            float feedback = 0, low = 0;
            float bass = 0, bassLoss = 0;
        };
        Line lines[8];
        float damp = 0, bassStep = 0;

        void Initialize(float rate, const Config& c) {
            constexpr int lengths[] = {1301, 1543, 1867, 2089, 2441, 2731, 3049, 3469};
            damp = std::exp(-kTwoPi * c.damping_hz / rate);
            bassStep = 1 - std::exp(-kTwoPi * c.bass_hz / rate);
            for (int i = 0; i < 8; ++i) {
                float n = std::round(lengths[i] * rate / 48000);
                lines[i].audio.resize(static_cast<uint32_t>(n));
                // Normalized Hadamard. Extra loss applies to bass in feedback only.
                lines[i].feedback = .35355339f * std::pow(.001f, n / (c.decay_s * rate));
                lines[i].bassLoss = 1 - std::pow(.001f, (1 / c.bass_decay_s - 1 / c.decay_s) * n / rate);
            }
        }

        Stereo Process(float l, float r) noexcept {
            float x[8];
            for (int i = 0; i < 8; ++i) {
                auto& line = lines[i];
                float sample = line.audio[line.pos];
                x[i] = line.low = sample + damp * (line.low - sample);
            }
            for (int step = 1; step < 8; step *= 2) {
                for (int base = 0; base < 8; base += 2 * step) {
                    for (int j = base; j < base + step; ++j) {
                        float a = x[j], b = x[j + step];
                        x[j] = a + b;
                        x[j + step] = a - b;
                    }
                }
            }
            for (int i = 0; i < 8; ++i) {
                auto& line = lines[i];
                line.bass += bassStep * (x[i] - line.bass);
                float feedback = (x[i] - line.bassLoss * line.bass) * line.feedback;
                line.audio[line.pos] = ((i & 1) ? r : l) + feedback;
                if (++line.pos == line.audio.size()) line.pos = 0;
            }
            return { .055f * x[2], .055f * x[5] };
        }
    } room;

    // Direct attacks remain clear. The side walls return three progressively
    // softer images from different angles, followed by the 87 ms rear wall.
    // Fixed path lengths keep mix changes free of pitch modulation.
    struct Wall {
        float leftMs, rightMs, same, cross;
        uint32_t left = 0, right = 0;
    };
    Wall walls[3] = {{26.4f, 33.6f, .76f, .24f}, {52.9f, 42.7f, .21f, .53f},
                     {65.3f, 74.6f, .31f, .16f}};
    StereoBiquad roomLowCut, roomHighCut;
    uint32_t preDelay = 0;

    // Scatter each channel before the feedback network. This spreads a
    // short pluck across many arrivals without extending the decay time.
    struct Diffuser {
        std::vector<float> line;
        uint32_t cursor = 0;
        float Process(float x, float g) noexcept {
            float y = line[cursor] - g * x;
            line[cursor] = FlushDenormal(x + g * y);
            if (++cursor == line.size()) cursor = 0;
            return y;
        }
    } spread[4];

    // Only the low-passed room return reaches these color taps.
    struct Tap {
        float pan = 0, gain = 0;
        uint32_t delay = 0;
        float cross = 0, same = 0;
    };
    Tap taps[3];
    std::vector<Stereo> early, shadow;
    uint32_t earlyPos = 0, shadowPos = 0;
    StereoBiquad tone, swell, rolloff, shade;
    uint64_t frame = 0;
    float rate = 0;
    View target{}, view{};
    double depth = 0, fade = 0, immerse = 0, surface = 0;
    bool active = false, started = false;

    void Advance() noexcept {
        view.direct += fade * (target.direct - view.direct);
        view.diffuse += fade * (target.diffuse - view.diffuse);
        view.walls += fade * (target.walls - view.walls);
        view.rear += fade * (target.rear - view.rear);
        view.cutoff += fade * (target.cutoff - view.cutoff);
        depth += (target.depth > depth ? immerse : surface) * (target.depth - depth);

        // Filter control runs on the sample clock, never on block or game
        // boundaries. Web Audio low-pass Q is in dB (-3 and -0.4).
        if ((frame & 7) == 0)
            tone.Configure(CA_AUDIO_FILTER_LOWPASS, static_cast<float>(view.cutoff), rate, .707946f);
        if ((frame & 63) == 0) {
            double phase = kTwoPi * (static_cast<double>(frame) / rate);
            float hz1 = static_cast<float>(config.color_low_hz * std::exp2(config.color_low_cents * std::sin(config.color_low_rate * phase) / 1200));
            float hz2 = static_cast<float>(config.color_high_hz * std::exp2(config.color_high_cents * std::sin(config.color_high_rate * phase) / 1200));
            swell.Configure(CA_AUDIO_FILTER_LOWPASS, hz1, rate, .954993f);
            rolloff.Configure(CA_AUDIO_FILTER_LOWPASS, hz2, rate, .707946f);
        }
        ++frame;
    }

    Stereo ReadEarly(uint32_t delay) const noexcept {
        auto index = earlyPos >= delay ? earlyPos : earlyPos + early.size();
        return early[index - delay];
    }

    Stereo Chamber(float l, float r, Stereo& sides, Stereo& rear) noexcept {
        // Keep bass in the direct path.
        // Damping the reflections also keeps the initial transient distinct.
        roomLowCut.ProcessSample(l, r);
        roomHighCut.ProcessSample(l, r);
        // Keep the first image directional. Share a little of the two
        // later images without changing their sum in a mono fold-down.
        auto reflect = [&](const Wall& wall) {
            Stereo a = ReadEarly(wall.left), b = ReadEarly(wall.right);
            sides.l += a.l * wall.same + a.r * wall.cross;
            sides.r += b.r * wall.same + b.l * wall.cross;
        };
        if (config.wall_share == 0) reflect(walls[0]);
        reflect(walls[1]);
        reflect(walls[2]);
        float share = config.wall_share * (sides.l - sides.r);
        sides.l -= share;
        sides.r += share;
        if (config.wall_share != 0) reflect(walls[0]);
        rear = early[earlyPos];
        Stereo send = ReadEarly(preDelay);
        early[earlyPos] = {l, r};
        if (++earlyPos == early.size()) earlyPos = 0;
        send.l = spread[0].Process(spread[1].Process(send.l, .57f), -.64f);
        send.r = spread[2].Process(spread[3].Process(send.r, .57f), -.64f);
        // Let both ears share some of the late field. Keep the directional
        // cues in the wall reflections, including on a mono downmix.
        Stereo tail = room.Process(send.l, send.r);
        return {config.tail_same * tail.l + config.tail_cross * tail.r, config.tail_same * tail.r + config.tail_cross * tail.l};
    }

    Stereo Reflections(Stereo wet) noexcept {
        shade.ProcessSample(wet.l, wet.r);
        Stereo echo;
        for (const auto& tap : taps) {
            auto index = shadowPos >= tap.delay ? shadowPos : shadowPos + shadow.size();
            auto s = shadow[index - tap.delay];
            if (tap.pan < 0) {
                echo.l += s.l * tap.gain + s.r * tap.cross;
                echo.r += s.r * tap.same;
            } else {
                echo.l += s.l * tap.same;
                echo.r += s.r * tap.gain + s.l * tap.cross;
            }
        }
        shadow[shadowPos] = wet;
        if (++shadowPos == shadow.size()) shadowPos = 0;
        return echo;
    }

    static float Ceiling(float x) noexcept {
        // Leave room for other buses before the engine's limiter.
        if (std::abs(x) <= .72f) return x;
        return std::copysign(.72f + .23f * std::tanh((std::abs(x) - .72f) / .23f), x);
    }

public:
    static bool Valid(const Config& c) noexcept {
        // Positive range checks also reject NaN and infinities.
        auto hz = [](float x) { return x >= 20 && x <= 24000; };
        auto seconds = [](double x) { return x >= .001 && x <= 10; };
        for (const auto& tap : c.echoes) {
            if (!(tap.delay_ms >= 1 && tap.delay_ms <= 2000 && std::abs(tap.pan) <= 1
                && tap.gain >= 0 && tap.gain <= 1)) return false;
        }
        return c.decay_s >= .05f && c.decay_s <= 20 && c.bass_decay_s >= .05f
            && c.bass_decay_s <= c.decay_s && hz(c.bass_hz) && hz(c.damping_hz)
            && hz(c.wet_low_cut_hz) && hz(c.wet_high_cut_hz) && c.wet_low_cut_hz < c.wet_high_cut_hz
            && c.pre_delay_ms >= 1 && c.pre_delay_ms <= 87 && c.wall_share >= 0 && c.wall_share <= .5f
            && std::abs(c.tail_same) <= 2 && std::abs(c.tail_cross) <= 2
            && hz(c.color_low_hz) && hz(c.color_high_hz) && hz(c.echo_cut_hz)
            && std::abs(c.color_low_cents) <= 1200 && std::abs(c.color_high_cents) <= 1200
            && std::abs(c.color_low_rate) <= 20 && std::abs(c.color_high_rate) <= 20
            && c.color_gain >= 0 && c.color_gain <= 2 && seconds(c.blend_s)
            && seconds(c.attack_s) && seconds(c.release_s)
            && (c.exclusive_send == 0 || c.exclusive_send == 1);
    }

    static bool Valid(const View& m) noexcept {
        auto gain = [](double x) { return x >= 0 && x <= 4; };
        return gain(m.direct) && gain(m.diffuse) && gain(m.walls) && gain(m.rear)
            && m.cutoff >= 40 && m.cutoff <= 24000 && m.depth >= 0 && m.depth <= 1;
    }

    bool Matches(const Config& c) const noexcept {
        // Packed runs of 16 floats, 5 doubles and 3 taps, excluding trailing ABI padding.
        static_assert(offsetof(Config, exclusive_send) == 16 * sizeof(float) + 5 * sizeof(double) + 9 * sizeof(float));
        return std::memcmp(&config, &c, offsetof(Config, exclusive_send)) == 0
            && config.exclusive_send == c.exclusive_send;
    }

    void Initialize(uint32_t sampleRate, const Config& c) {
        config = c;
        rate = static_cast<float>(sampleRate);
        room.Initialize(rate, c);
        auto frames = [sampleRate](double ms) {
            return static_cast<uint32_t>(std::round(sampleRate * ms / 1000));
        };
        early.resize(frames(87));
        for (auto& wall : walls) {
            wall.left = frames(wall.leftMs);
            wall.right = frames(wall.rightMs);
        }
        preDelay = frames(c.pre_delay_ms);
        constexpr double scatterMs[] = {4.73, 11.27, 6.19, 13.61};
        for (int i = 0; i < 4; ++i) spread[i].line.resize(frames(scatterMs[i]));
        roomLowCut.Configure(CA_AUDIO_FILTER_HIGHPASS, c.wet_low_cut_hz, rate, .70710678f);
        roomHighCut.Configure(CA_AUDIO_FILTER_LOWPASS, c.wet_high_cut_hz, rate, .70710678f);
        uint32_t maxDelay = 0;
        for (int i = 0; i < 3; ++i) {
            auto& tap = taps[i];
            tap.delay = frames(c.echoes[i].delay_ms);
            tap.pan = c.echoes[i].pan;
            tap.gain = c.echoes[i].gain;
            maxDelay = std::max(maxDelay, tap.delay);
            float angle = std::abs(tap.pan) * kPi * .5f;
            tap.cross = tap.gain * std::sin(angle);
            tap.same = tap.gain * std::cos(angle);
        }
        shadow.resize(maxDelay);
        shade.Configure(CA_AUDIO_FILTER_LOWPASS, c.echo_cut_hz, rate, .707946f);
        fade = 1 - std::exp(-1 / (c.blend_s * rate));
        immerse = 1 - std::exp(-1 / (c.attack_s * rate));
        surface = 1 - std::exp(-1 / (c.release_s * rate));
    }

    bool Exclusive() const noexcept { return active && config.exclusive_send; }

    void Select(const View& mix, bool enabled, float gain, SmoothedFloat& fader) noexcept {
        active = enabled;
        if (!active) return;
        target = mix;
        target.cutoff = std::min(target.cutoff, .45 * rate);
        if (!started) {
            // The engine creates buses at unity. A muted launch has no
            // previous sound to fade. Subsequent changes use its normal ramp.
            if (gain == 0) fader.Snap(0);
            view = target;
            depth = target.depth;
            started = true;
        }
    }

    void Process(float& l, float& r, const SmoothedFloat& fader) noexcept {
        if (!started) return;
        Advance();
        // Decay old tails during silence, but never seed new echoes with
        // a hidden attack that would become audible after unmuting.
        bool silent = fader.current == 0 && fader.target == 0;
        float a = silent ? 0 : l, b = silent ? 0 : r;
        tone.ProcessSample(a, b);
        Stereo sides, rear;
        Stereo wet = Chamber(a, b, sides, rear);
        auto mix = [this](float dry, float side, float back, float tail) {
            return static_cast<float>(dry * view.direct + side * view.walls
                + back * view.rear + tail * view.diffuse);
        };
        float clearL = mix(a, sides.l, rear.l, wet.l);
        float clearR = mix(b, sides.r, rear.r, wet.r);
        float deepL = clearL, deepR = clearR;
        swell.ProcessSample(deepL, deepR);
        rolloff.ProcessSample(deepL, deepR);
        Stereo echo = Reflections(wet);
        // Both paths keep running through mix changes and bypass.
        // The original bus fader follows this insert, including all tails.
        if (active) {
            float d = static_cast<float>(depth);
            l = Ceiling(clearL * (1 - d) + config.color_gain * d * (deepL + echo.l));
            r = Ceiling(clearR * (1 - d) + config.color_gain * d * (deepR + echo.r));
        }
    }
};

} // namespace cascaded::audio
