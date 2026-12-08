using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace GrabbySlappy;

// Sounds: short clips built into the plugin (Sounds/*.wav, embedded in the dll), mixed and played by the plugin
// itself (NAudio) - quieter with distance, panned left / right as seen from the camera, and as loud as the game's own
// sound effects are set (master x sound effects volume). Asked for from anywhere (the bone update too); played from the
// UI thread.
public sealed partial class Plugin {
    private readonly Dictionary<string, float[]> soundClips = new();
    private readonly ConcurrentQueue<(string Name, Vector3? At, float Volume, float Offset)> soundQueue = new();
    private WaveOutEvent? soundOut;
    private MixingSampleProvider? soundMixer;
    private bool soundBroken;
    private const int SoundRate = 44100;

    /// <summary>Play a sound (by file name, no extension) - at a spot in the world (null: as if in your ears), from
    /// <paramref name="offset"/> seconds into it.</summary>
    private void PlaySound(string name, Vector3? at = null, float volume = 1, float offset = 0) {
        if(!config.Sounds || soundBroken) return;
        soundQueue.Enqueue((name, at, volume, offset));
    }

    /// <summary>One of several takes, at random (e.g. "chain_soft" -> chain_soft_1 .. _5).</summary>
    private void PlaySoundOf(string family, int takes, Vector3? at = null, float volume = 1) =>
        PlaySound($"{family}_{random.Next(1, takes + 1)}", at, volume);

    /// <summary>Every frame (UI): what was asked for, started.</summary>
    private void UpdateSounds() {
        while(soundQueue.TryDequeue(out var s)) {
            try { StartSound(s.Name, s.At, s.Volume, s.Offset); }
            catch(Exception ex) { soundBroken = true; Log.Error(ex, "Sound playback failed - sounds are off till the plugin's reloaded."); }
        }
    }

    private void StartSound(string name, Vector3? at, float volume, float offset) {
        if(config.SoundsMutedTabbedOut && !GameInFront()) return;   // (tabbed out: not played at all - see WalkWithPair.cs)
        var clip = SoundClip(name);
        if(clip == null) return;
        EnsureSoundOut();
        var gain = volume * config.SoundVolume * GameSoundVolume();
        var pan = 0f;
        if(at is { } spot && CameraPosition(out var camera)) {
            // (quieter with distance: full within a tenth of the set distance, nothing past it - 1.5 m and 15 m by default)
            var distance = Vector3.Distance(camera, spot);
            var far = Math.Clamp(config.SoundDistance, 5f, 35f);
            var near = far * 0.1f;
            gain *= Math.Clamp(1 - (distance - near) / (far - near), 0, 1);
            if(GameGui.WorldToScreen(spot, out var onScreen)) {
                var width = Dalamud.Bindings.ImGui.ImGui.GetMainViewport().Size.X;
                if(width > 0) pan = Math.Clamp((onScreen.X / width) * 2 - 1, -1, 1) * 0.7f;
            }
        }
        if(gain <= 0.001f) return;
        soundMixer!.AddMixerInput(new SoundVoice(clip, (int)(offset * SoundRate), gain, pan));
    }

    /// <summary>The game's own sound effect loudness (master x effects, 0..1) - 1 if it can't be read.</summary>
    private float GameSoundVolume() {
        try {
            float v = 1;
            if(GameConfig.System.TryGet("SoundMaster", out uint master)) v *= master / 100f;
            if(GameConfig.System.TryGet("SoundSe", out uint effects)) v *= effects / 100f;
            return Math.Clamp(v, 0, 1);
        } catch(Exception) { return 1; }
    }

    private void EnsureSoundOut() {
        if(soundOut != null) return;
        soundMixer = new MixingSampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(SoundRate, 2)) { ReadFully = true };
        soundOut = new WaveOutEvent { DesiredLatency = 90, NumberOfBuffers = 3 };
        soundOut.Init(soundMixer);
        soundOut.Play();
    }

    private void StopSounds() {
        try { soundOut?.Stop(); soundOut?.Dispose(); } catch(Exception) { }
        soundOut = null;
        soundMixer = null;
    }

    /// <summary>A clip's samples (mono, 44.1 kHz), read from the dll once.</summary>
    private int slapTakes = -1;

    /// <summary>How many slap takes the plugin carries (slap_1 .. slap_N).</summary>
    private int SlapTakes() {
        if(slapTakes >= 0) return slapTakes;
        var names = new HashSet<string>(typeof(Plugin).Assembly.GetManifestResourceNames());
        slapTakes = 0;
        while(names.Contains($"GrabbySlappy.Sounds.slap_{slapTakes + 1}.wav")) slapTakes++;
        return slapTakes;
    }

    private float[]? SoundClip(string name) {
        if(soundClips.TryGetValue(name, out var known)) return known;
        float[]? samples = null;
        using(var stream = typeof(Plugin).Assembly.GetManifestResourceStream($"GrabbySlappy.Sounds.{name}.wav")) {
            if(stream != null) {
                using var reader = new WaveFileReader(stream);
                var provider = reader.ToSampleProvider();
                if(provider.WaveFormat.Channels == 2) provider = new StereoToMonoSampleProvider(provider);
                if(provider.WaveFormat.SampleRate != SoundRate) provider = new WdlResamplingSampleProvider(provider, SoundRate);
                var list = new List<float>();
                var buffer = new float[4096];
                int read;
                while((read = provider.Read(buffer, 0, buffer.Length)) > 0) for(var i = 0; i < read; i++) list.Add(buffer[i]);
                samples = list.ToArray();
            } else Log.Warning($"[sound] no sound called {name}");
        }
        soundClips[name] = samples!;
        return samples;
    }

    /// <summary>One clip playing: mono into stereo, with its loudness and pan.</summary>
    private sealed class SoundVoice : ISampleProvider {
        private readonly float[] clip;
        private int at;
        private readonly float left, right;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(SoundRate, 2);

        public SoundVoice(float[] clip, int start, float gain, float pan) {
            this.clip = clip;
            at = Math.Clamp(start, 0, clip.Length);
            // (equal power pan)
            var angle = (pan + 1) * MathF.PI / 4;
            left = gain * MathF.Cos(angle) * 1.414f * 0.7071f;
            right = gain * MathF.Sin(angle) * 1.414f * 0.7071f;
        }

        public int Read(float[] buffer, int offset, int count) {
            var frames = Math.Min(count / 2, clip.Length - at);
            for(var i = 0; i < frames; i++) {
                var s = clip[at + i];
                buffer[offset + i * 2] = s * left;
                buffer[offset + i * 2 + 1] = s * right;
            }
            at += frames;
            return frames * 2;   // (0 once done: the mixer drops it)
        }
    }
}
