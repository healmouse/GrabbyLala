using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Enums;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using GameCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace GrabbySlappy;

// The leash (/slappy leash while holding hands): the hand you hold with holds a leash instead - the hand closes in a
// fist round the leash's handle, and the one you held walks behind you on it. The leash itself is the Slappy Leash
// minion mod (the Wind-Up Leviathan, rigged: j_leash_00 the clip .. j_leash_14 along the chain, j_leash_15 the handle):
// whoever of the two has it out, its bones are posed every frame - the clip at the leashed one's throat, the handle in
// the holder's fist, the chain hanging between them (a rope: gravity, the floor, its links' length).
public sealed partial class Plugin {
    private const int LeashBones = 16;               // j_leash_00 .. j_leash_15 (15 the handle)
    private const float LeashLink = 0.0876f;          // between bone heads (metres, as modelled)
    private const float PlugEyeOut = 0.012f;          // the plug model: from its flange to its eye (bone 1's head)
    private const float RingEyeOut = 0.030f;          // the penis ring model: from its middle to its eye (bone 1's head)
    private const float LeashGrip = 0.215f;           // from the handle bone's head (the ring) to the loop's far end (the old flat loop: 0.326)
    private const float LeashReelGrip = 0.1204f;      // a retractable's: from the handle bone's head to the D handle's grip

    private sealed class LeashRope {
        public readonly Vector3[] At = new Vector3[LeashBones], Was = new Vector3[LeashBones];
        public bool Started;
        public nint Skeleton;                         // (the minion's skeleton the bone indices are for)
        public readonly int[] Index = new int[LeashBones];
        public DateTime SeenAt;
        public readonly Vector3[] Before = new Vector3[LeashBones];   // (last frame's: how much the chain moves - its jingle)
        public float Motion;                          // (m/s, eased)
        public bool WasTight;
        public double NextJingle, TautAt;
        public Vector3 RingWay;                       // (the collar's ring: which way round the neck it's slid - their model space, flat)
        public string Type = string.Empty;            // (the leash's type it's laid out for)
    }

    private readonly Dictionary<(nint Holder, nint Leashed), LeashRope> ropes = new();

    // the ground under each chain: its ends written by the bone update, the ground along the line between them looked up
    // on the UI thread (the game's collision - not from the bone update), read back by the bone update
    private sealed class RopeGround {
        public Vector3 A, B;              // (the chain's ends, as last posed)
        public Vector3 SampledA, SampledB;
        public float[]? Samples;          // (the ground's height at RopeGroundSamples points from A to B)
        public DateTime SeenAt;
    }
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(nint, nint), RopeGround> ropeGrounds = new();
    private const int RopeGroundSamples = 9;

    /// <summary>The ground under a point of the chain: between the samples it's over (along the line between the ends).</summary>
    private static float GroundAlong(RopeGround ground, float[] samples, Vector3 p) {
        var ab = new Vector2(ground.SampledB.X - ground.SampledA.X, ground.SampledB.Z - ground.SampledA.Z);
        var ap = new Vector2(p.X - ground.SampledA.X, p.Z - ground.SampledA.Z);
        var t = ab.LengthSquared() > 1e-6f ? Math.Clamp(Vector2.Dot(ap, ab) / ab.LengthSquared(), 0, 1) : 0;
        var f = t * (samples.Length - 1);
        var i = Math.Min((int)f, samples.Length - 2);
        return samples[i] + (samples[i + 1] - samples[i]) * (f - i);
    }

    /// <summary>Every frame (UI): the ground under each chain looked up again - once its ends have moved a little.</summary>
    private void UpdateRopeGrounds() {
        if(ropeGrounds.IsEmpty) return;
        var now = DateTime.UtcNow;
        using(Time("leash: ground")) {
            foreach(var (key, ground) in ropeGrounds) {
                if((now - ground.SeenAt).TotalSeconds > 2) { ropeGrounds.TryRemove(key, out _); continue; }
                Vector3 a = ground.A, b = ground.B;
                if(ground.Samples != null && Vector3.Distance(a, ground.SampledA) < 0.03f && Vector3.Distance(b, ground.SampledB) < 0.03f) continue;
                var low = MathF.Min(a.Y, b.Y);
                var high = MathF.Max(a.Y, b.Y);
                var samples = new float[RopeGroundSamples];
                var fallback = low - 1.2f;
                for(var i = 0; i < samples.Length; i++) {
                    var spot = Vector3.Lerp(a, b, i / (float)(samples.Length - 1));
                    var found = FloorUnder(spot, low - 0.5f);
                    samples[i] = found is { } y && y <= high + 0.05f ? y : float.NaN;
                }
                // (no ground found at some: from their neighbours - or the old way, under the lower end)
                for(var i = 0; i < samples.Length; i++) {
                    if(!float.IsNaN(samples[i])) continue;
                    float? left = null, right = null;
                    for(var k = i - 1; k >= 0; k--) if(!float.IsNaN(samples[k])) { left = samples[k]; break; }
                    for(var k = i + 1; k < samples.Length; k++) if(!float.IsNaN(samples[k])) { right = samples[k]; break; }
                    samples[i] = left ?? right ?? fallback;
                }
                ground.SampledA = a;
                ground.SampledB = b;
                ground.Samples = samples;
            }
        }
    }
    // how big each leashed one is (to the size the leash is made for) - worked out in the bone update, read when walking
    private readonly System.Collections.Concurrent.ConcurrentDictionary<nint, float> leashBodyScales = new();

    /// <summary>How big this one is to the leash's own size: their neck's height standing (their skeleton's rest pose -
    /// race and height, not crouching or sitting) over the neck height the leash is made for.</summary>
    private unsafe float LeashBodyScale(nint actor) {
        if(!config.LeashScaleByBody || actor == 0) return 1;
        var height = NeckHeight(actor);
        if(height <= 0) return leashBodyScales.TryGetValue(actor, out var known) ? known : 1;
        var size = Math.Clamp(height / Math.Max(config.LeashBodyHeight, 0.5f), 0.4f, 1.6f);
        leashBodyScales[actor] = size;
        return size;
    }

    /// <summary>How high this one's neck is standing (m): their skeleton's rest pose - race and height, not how they
    /// stand now. 0 if it can't be read.</summary>
    private unsafe float NeckHeight(nint actor) {
        var pose = Pose(actor, out _);
        if(pose == null || !Root(actor, out _, out _, out var rootScale)) return 0;
        var neck = BoneIndex(HandBody(actor), pose, "j_kubi");
        var reference = pose->Skeleton->ReferencePose;
        var parents = pose->Skeleton->ParentIndices;
        if(neck < 0 || neck >= reference.Length) return 0;
        var chain = new List<int>();
        for(var i = neck; i >= 0 && chain.Count < 64; i = parents[i]) chain.Add(i);
        Vector3 at = Vector3.Zero, scale = Vector3.One;
        var turn = Quaternion.Identity;
        for(var c = chain.Count - 1; c >= 0; c--) {
            var local = reference[chain[c]];
            at += Vector3.Transform(ToVector(local.Translation) * scale, turn);
            turn = Quaternion.Normalize(turn * new Quaternion(local.Rotation.X, local.Rotation.Y, local.Rotation.Z, local.Rotation.W));
            scale *= ToVector(local.Scale);
        }
        var height = at.Y * rootScale.Y;
        return float.IsFinite(height) && height >= 0.2f ? height : 0;
    }

    // ------------------------------------------------------------------ (test) the tall bending down to a small one's leash

    // Only while being clipped on: they bend down to the hand reaching for their throat (as it reaches), stay down a
    // moment once it's on, and straighten up again - not bent all the while they're on the leash.
    private sealed class LeashBendState {
        public float Weight, Amount, Hold;
        public Vector3 Toward;
        public nint Holder;
        public int Side;
        public bool Following;   // (this frame: following your hand's reach)
        public bool Rising;      // (clipped on without a reach - someone else's, or from holding hands: down and up again)
    }
    private readonly Dictionary<nint, LeashBendState> leashBends = new();

    private LeashBendState? BendStateFor(nint leashed, nint holder, int side, string type) {
        if(!config.LeashBend || leashed == 0 || holder == 0) return null;
        if(!BendsFor(type)) return null;   // (only what goes on the throat - or the breasts: down to the hand)
        if(!leashBends.TryGetValue(leashed, out var state)) leashBends[leashed] = state = new LeashBendState();
        state.Holder = holder;
        state.Side = side;
        var taller = NeckHeight(leashed) - NeckHeight(holder);
        state.Amount = config.LeashBendAlways ? 1 : Math.Clamp(taller / Math.Max(config.LeashBendRange, 0.05f), 0, 1);
        return state;
    }

    /// <summary>(Bone update) your clip hand reaching for their throat: they bend toward it as far as it's got.</summary>
    private void BendWithReach(nint leashed, nint holder, int clipSide, float reach) {
        if(crotchPicked == leashed) return;   // (clipped on lower down: no bending to it)
        if(BendStateFor(leashed, holder, clipSide, TypePart(leashCarrySkin)) is not { } state) return;
        state.Weight = MathF.Max(state.Weight, Math.Clamp(reach, 0, 1));
        state.Following = true;
        state.Rising = false;
        state.Hold = 0.35f;
    }

    /// <summary>The types the one clipped on bends down to the hand for: the throat's - and the nipple chain (not the
    /// plug, not handcuffs).</summary>
    private static bool BendsFor(string type) => type is not ("plug" or "cuffs" or "cockring");

    /// <summary>The leashes that go on the throat (or, clicked on there, the crotch).</summary>
    private static bool ThroatType(string type) => type is not ("plug" or "cuffs" or "cockring" or "nipple");

    /// <summary>(Bone update) a leash just clipped on with no reach seen: down to the hand and up again.</summary>
    private void BendOnce(nint leashed, nint holder, int side) {
        if(leashBends.TryGetValue(leashed, out var known) && known.Weight > 0) return;   // (already bending - the reach)
        if(LeashLineFor(holder, leashed) is { Crotch: true }) return;
        if(BendStateFor(leashed, holder, side, TypePart(LeashSkinOf(holder, leashed))) is not { } state) return;
        state.Rising = true;
        state.Hold = 0.35f;
    }

    /// <summary>(Bone update, after the leashes) everyone bending: eased down / held / back up, and posed.</summary>
    private unsafe void UpdateLeashBends() {
        // (one bend per character a frame: the clip-on bend or a yank, whichever's further)
        var bends = new Dictionary<nint, (Vector3 Toward, float Degrees)>();
        List<nint>? gone = null;
        foreach(var (who, state) in leashBends) {
            if(!state.Following) {
                if(state.Rising) {
                    state.Weight = Math.Clamp(state.Weight + lastDt / 0.45f, 0, 1);
                    if(state.Weight >= 1) state.Rising = false;
                } else if(state.Hold > 0) state.Hold -= lastDt;
                else state.Weight = Math.Clamp(state.Weight - lastDt / 0.7f, 0, 1);
            }
            state.Following = false;
            var done = state.Weight <= 0 || !ObjectAlive(who) || !config.LeashBend;
            if(!done && state.Toward != Vector3.Zero) bends[who] = (state.Toward, config.LeashBendMax * SmoothStep(state.Weight) * state.Amount);
            if(done && !state.Rising) (gone ??= new()).Add(who);
        }
        if(gone != null) foreach(var who in gone) leashBends.Remove(who);
        foreach(var (who, yank) in yanks) {
            yank.T += lastDt;
            var curve = YankBendCurve(yank.T);
            if(curve <= 0 || yank.Toward == Vector3.Zero) continue;
            var degrees = config.LeashYankBend * curve;
            if(!bends.TryGetValue(who, out var other) || other.Degrees < degrees) bends[who] = (yank.Toward, degrees);
        }
        foreach(var key in new List<nint>(yanks.Keys)) if(yanks[key].T > 1.2f) yanks.TryRemove(key, out _);
        foreach(var (who, bend) in bends) if(ObjectAlive(who)) BendBody(who, bend.Toward, bend.Degrees, false);
        // (bent last frame, not now: straight again - nothing of ours left on them)
        foreach(var who in leashBentLast) if(!bends.ContainsKey(who) && ObjectAlive(who)) BendBody(who, Vector3.Zero, 0, true);
        leashBentLast.Clear();
        foreach(var who in bends.Keys) leashBentLast.Add(who);
    }

    private readonly HashSet<nint> leashBentLast = new();

    // ------------------------------------------------------------------ the yank

    private sealed class YankState { public nint Holder; public int Side; public float T; public Vector3 Toward; }
    private readonly System.Collections.Concurrent.ConcurrentDictionary<nint, YankState> yanks = new();   // (by the one yanked)
    private int yankCount;
    private nint yankTo;
    private DateTime yankAt;
    private bool yankMouseWas, yankHolding;
    private bool grabOverlayUp;   // (the grab keys held: our see-through window over the screen is up - the mouse is "over a window")
    private (LeashLine Line, DateTime At)? leashLengthShown;
    private DateTime leashWheelAt;
    private bool leashZoomKept;
    private float leashZoom, leashZoomInterp;

    // Ctrl over one on your leash (their body - or the breasts, a nipple chain): the wheel's the leash's, so the camera
    // can't zoom at all meanwhile - its nearest and furthest set to where it is now (put back after). Putting the zoom
    // back after the game had moved it still let it jump now and then.
    private bool zoomLocked;
    private float zoomMin, zoomMax, zoomHeld;
    private float zoomFovMin, zoomFovMax, zoomFovHeld = float.NaN;
    private nint zoomCamera;
    internal bool yankHoverNow;   // (this frame: Ctrl over one on your leash - set by the yank click)

    private unsafe void LockCameraZoom(bool on) {
        var manager = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager.Instance();
        var camera = manager != null ? manager->GetActiveCamera() : null;
        if(on && camera != null && !phoneCamHeld) {   // (the phone has the camera: left alone - each puts back only its own)
            if(!zoomLocked || zoomCamera != (nint)camera) {
                if(zoomLocked) LockCameraZoom(false);
                zoomMin = camera->MinDistance; zoomMax = camera->MaxDistance;
                zoomCamera = (nint)camera;
                zoomLocked = true;
                zoomHeld = camera->Distance;
                // (and its field of view: the wheel zooms that too, once the camera's as near as it goes)
                zoomFovMin = CamFov(camera, 1); zoomFovMax = CamFov(camera, 2);
                zoomFovHeld = CamFov(camera, 0);
            }
            // (where it was when held: kept there - the far / near limits, and the zoom itself and where it's easing to)
            camera->MinDistance = camera->MaxDistance = zoomHeld;
            camera->Distance = camera->InterpDistance = zoomHeld;
            if(float.IsFinite(zoomFovHeld) && zoomFovHeld > 0) CamFov(camera, 1) = CamFov(camera, 2) = CamFov(camera, 0) = zoomFovHeld;
            return;
        }
        if(!zoomLocked) return;
        // (the same camera, put back as it was)
        if(camera != null && (nint)camera == zoomCamera) {
            camera->MinDistance = zoomMin; camera->MaxDistance = zoomMax;
            if(float.IsFinite(zoomFovHeld) && zoomFovHeld > 0) { CamFov(camera, 1) = zoomFovMin; CamFov(camera, 2) = zoomFovMax; }
        }
        zoomLocked = false;
        zoomCamera = 0;
    }

    /// <summary>Every frame (after the clicks): the zoom held while Ctrl's over one on your leash.</summary>
    private void UpdateZoomLock() {
        var ctrl = Dalamud.Bindings.ImGui.ImGui.GetIO().KeyCtrl || (GetAsyncKeyState(0x11) & 0x8000) != 0;
        var over = yankHoverNow || nippleWheelHover || spotWheelHover;
        // (anywhere on the body of one on your leash - not only where the clicks look: those flickered off a frame now
        // and then, and a wheel turn in that frame zoomed)
        if(ctrl && !over && leashLines.Count > 0) {
            var mouse = Dalamud.Bindings.ImGui.ImGui.GetMousePos();
            foreach(var line in leashLines)
                if(ObjectAlive(line.Actor) && BodyUnderMouse(line.Actor, mouse) < 1.4f) { over = true; break; }
        }
        var now = DateTime.UtcNow;
        if(ctrl && over) zoomHoverAt = now;
        // (held on a moment after, while Ctrl still is: a frame off them doesn't let one through)
        LockCameraZoom(ctrl && !typingNow && config.Enabled && (now - zoomHoverAt).TotalSeconds < 0.4);
        yankHoverNow = false;
    }
    private DateTime zoomHoverAt;

    /// <summary>The camera's zoom: remembered (<paramref name="remember"/>), or put back as remembered.</summary>
    private unsafe void KeepCameraZoom(bool remember) {
        var manager = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager.Instance();
        var camera = manager != null ? manager->GetActiveCamera() : null;
        if(camera == null) return;
        if(zoomLocked) return;   // (held still anyway)
        if(remember) {
            leashZoom = camera->Distance;
            leashZoomInterp = camera->InterpDistance;
            leashZoomKept = true;
        } else if(leashZoomKept) {
            camera->Distance = leashZoom;
            camera->InterpDistance = leashZoomInterp;
        }
    }

    /// <summary>The yanked one's bend over time: jerked over fast, a moment there, back up slower.</summary>
    private static float YankBendCurve(float t) =>
        t < 0.1f ? SmoothStep(t / 0.1f) : t < 0.25f ? 1 : t < 0.9f ? 1 - SmoothStep((t - 0.25f) / 0.65f) : 0;

    /// <summary>The yanking arm's jerk back over time (sooner than their bend, and over sooner).</summary>
    private static float YankArmCurve(float t) =>
        t < 0.07f ? SmoothStep(t / 0.07f) : t < 0.15f ? 1 : t < 0.5f ? 1 - SmoothStep((t - 0.15f) / 0.35f) : 0;

    /// <summary>The hand that yanked: how far its arm is jerked back now (0..1).</summary>
    private float YankArmNow(nint holder, int side) {
        var most = 0f;
        foreach(var yank in yanks.Values) if(yank.Holder == holder && yank.Side == side) most = MathF.Max(most, YankArmCurve(yank.T));
        return most;
    }

    /// <summary>A yank on the leash on <paramref name="leashed"/>: their body jerked over toward the hand, a step toward
    /// you, the arm jerking back, the chain snapping taut. Yours: told to your pairs, who see it too.</summary>
    private unsafe void TriggerYank(nint holder, nint leashed) {
        if(holder == 0 || leashed == 0 || !ObjectAlive(leashed)) return;
        var side = -1;
        if(SelfActor() is { } me && me.Address == holder) { if(LeashLineOf(leashed) is { } mine) side = mine.Side; }
        else if(RemoteFor(holder) is { } remote) foreach(var line in remote.LeashLines) if(line.Actor == leashed) side = line.Side;
        if(side < 0) return;
        var yank = new YankState { Holder = holder, Side = side };
        if(FistPoint(holder, side, out var hand, out _)) yank.Toward = hand;
        yanks[leashed] = yank;
        var at = (Vector3)((GameObjectStruct*)leashed)->Position + Vector3.UnitY * 1.3f;
        // (a stagger - the game's own animation, as after a hard landing)
        if(config.LeashYankAnimOn && YankAnimId() is var anim and not 0)
            ((GameCharacter*)leashed)->Timeline.TimelineSequencer.PlayTimeline(anim);
        if(Chainy(TypePart(LeashSkinOf(holder, leashed)))) {
            PlaySoundOf("chain_taut", 2, at, 1f);
            PlaySoundOf("chain_rattle", 2, at, 0.6f);
        }
        // (yours: a step toward you, and turning to you)
        if(SelfActor() is { } self && self.Address == holder) {
            if(led.TryGetValue(LedKey(leashed), out var l)) l.YankPull = config.LeashYankStep;   // (only taken while you're walking)
            yankCount++;
            yankTo = leashed;
            Log.Warning($"[leash] yank - {NameOf(leashed)}");
        }
    }

    private string? yankAnimFor;
    private ushort yankAnimId;

    /// <summary>The yank's stagger animation: the one named in the settings - or, with none named, the one the game plays
    /// on a hard landing (found by its name: "landing" and "damage" in it). 0: none found.</summary>
    private ushort YankAnimId() {
        var wanted = string.IsNullOrEmpty(config.LeashYankAnim) ? "normal/damage" : config.LeashYankAnim;
        if(yankAnimFor == wanted) return yankAnimId;
        yankAnimFor = wanted;
        yankAnimId = 0;
        TimelineKey(0);   // (the names read in)
        if(timelineKeys == null) return 0;
        if(wanted.Length > 0) {
            foreach(var (id, key) in timelineKeys) if(string.Equals(key, wanted, StringComparison.OrdinalIgnoreCase) && id <= ushort.MaxValue) { yankAnimId = (ushort)id; break; }
        } else {
            var best = int.MaxValue;
            foreach(var (id, key) in timelineKeys) {
                if(id > ushort.MaxValue) continue;
                var k = key.ToLowerInvariant();
                var score = k.Contains("landing") && (k.Contains("damage") || k.Contains("dmg")) ? 0
                    : k.Contains("fall") && (k.Contains("damage") || k.Contains("dmg")) ? 1 : -1;
                if(score >= 0 && (score < best || (score == best && key.Length < TimelineKey(yankAnimId).Length))) { best = score; yankAnimId = (ushort)id; }
            }
        }
        Log.Warning($"[leash] yank animation: {(yankAnimId == 0 ? "none found" : $"{TimelineKey(yankAnimId)} ({yankAnimId})")}");
        return yankAnimId;
    }

    /// <summary>(Dev) the game's animations whose names have this in them (at most this many).</summary>
    internal List<(uint Id, string Key)> FindAnimations(string part, int most) {
        var found = new List<(uint, string)>();
        TimelineKey(0);
        if(timelineKeys == null || part.Length < 2) return found;
        foreach(var (id, key) in timelineKeys) {
            if(key.Length == 0 || !key.Contains(part, StringComparison.OrdinalIgnoreCase)) continue;
            found.Add((id, key));
            if(found.Count >= most) break;
        }
        return found;
    }

    /// <summary>(Dev) an animation tried out: on the first one on your leash, else your target, else you.</summary>
    internal unsafe void TryAnimation(uint id) {
        if(id > ushort.MaxValue || Objects.LocalPlayer is not { } self) return;
        var who = leashLines.Count > 0 && ObjectAlive(leashLines[0].Actor) ? leashLines[0].Actor : Targets.Target?.Address ?? self.Address;
        ((GameCharacter*)who)->Timeline.TimelineSequencer.PlayTimeline((ushort)id);
    }

    /// <summary>(Dev) the yank's animation now, by name.</summary>
    internal string YankAnimName() => YankAnimId() is var id and not 0 ? TimelineKey(id) : "(none found)";

    /// <summary>Every frame (UI): clicking a leash's chain - or Ctrl / Alt + clicking the one on it - yanks it.</summary>
    private unsafe bool UpdateYankClick() {
        if(!config.LeashYank || leashLines.Count == 0 || Objects.LocalPlayer is not { } self || Client.IsGPosing) return false;
        var io = Dalamud.Bindings.ImGui.ImGui.GetIO();
        if(io.WantCaptureMouse && !grabOverlayUp) return false;   // (over a window - but not our own see-through one, up while the grab keys are held: Ctrl's one of them)
        var mouse = Dalamud.Bindings.ImGui.ImGui.GetMousePos();
        var reach = 45 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;
        // which of the ones on your leashes the mouse is on: near their body, hips to neck
        LeashLine? hit = null;
        var best = float.MaxValue;
        foreach(var line in leashLines) {
            if(!ObjectAlive(line.Actor) || !TorsoLine(line.Actor, out var chest, out var hips, out _)) continue;
            if(!GameGui.WorldToScreen(hips, out var hipsOnScreen)) continue;
            var top = CollarPoint(line.Actor, out var neck, out _) ? neck : chest;
            if(!GameGui.WorldToScreen(top, out var topOnScreen)) continue;
            var d = DistanceToSegment(mouse, hipsOnScreen, topOnScreen);
            if(d < reach && d < best) { best = d; hit = line; }
        }
        var down = GameInFront() && (GetAsyncKeyState(0x01) & 0x8000) != 0;   // (a click in another window isn't one here)
        var clicked = Dalamud.Bindings.ImGui.ImGui.IsMouseClicked(Dalamud.Bindings.ImGui.ImGuiMouseButton.Left) || (down && !yankMouseWas);
        yankMouseWas = down;
        // Ctrl + the mouse wheel over one of them: their leash shorter / longer (they walk to the new distance)
        var wheel = io.MouseWheel;
        var ctrl = io.KeyCtrl || (GetAsyncKeyState(0x11) & 0x8000) != 0;
        // (the camera kept where it is meanwhile: the game zooms on the wheel too - it's put back as it was)
        var wheelNow = DateTime.UtcNow;
        if(hit != null && ctrl) yankHoverNow = true;
        if((hit != null || nippleWheelHover || spotWheelHover) && ctrl) {
            if(wheel == 0 && (wheelNow - leashWheelAt).TotalSeconds > 0.5) KeepCameraZoom(true);
        } else if((wheelNow - leashWheelAt).TotalSeconds > 0.5) leashZoomKept = false;
        if(wheel != 0 && hit != null && ctrl) leashWheelAt = wheelNow;
        if((wheelNow - leashWheelAt).TotalSeconds < 0.5) KeepCameraZoom(false);
        if(hit != null && ctrl && hit.SpotRest == null) {   // (a clip with a spot of its own: the wheel's the clip's - LeashSpot.cs)
            // (Ctrl over them: what the wheel does, shown - and it's theirs)
            leashLengthShown = (hit, DateTime.UtcNow);
            if(wheel != 0) {
                hit.Length = Math.Clamp(hit.Length + MathF.Sign(wheel) * 0.05f, LeashFree ? 0.1f : 0.3f, 1f);
                hit.Relocating = true;
                Log.Warning($"[leash] {NameOf(hit.Actor)}'s leash {hit.Length * 100:0}% (wheel {wheel})");
                if(leashLengthShown is { } now)
                    Dalamud.Bindings.ImGui.ImGui.GetForegroundDrawList().AddText(mouse + new Vector2(16, -18) * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale,
                        0xFFFFFFFF, $"{NameOf(now.Line.Actor)}'s leash: {now.Line.Length * 100:0}%  (Ctrl + wheel)");
                return true;   // (the wheel's the leash's - not turning a hand's elbow too)
            }
        }
        if(leashLengthShown is { } shown && (DateTime.UtcNow - shown.At).TotalSeconds < 1.2 && leashLines.Contains(shown.Line))
            Dalamud.Bindings.ImGui.ImGui.GetForegroundDrawList().AddText(mouse + new Vector2(16, -18) * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale,
                0xFFFFFFFF, $"{NameOf(shown.Line.Actor)}'s leash: {shown.Line.Length * 100:0}%  (Ctrl + wheel)");
        // (the grab keys held - Alt / Ctrl: a click's a grab or slap as ever, not a yank; only Ctrl + the wheel is the leash's)
        if(io.WantCaptureMouse) { yankMouseWas = (GetAsyncKeyState(0x01) & 0x8000) != 0; return false; }
        // (the button still down from a yank: still the yank's - a grab didn't start under it a moment later)
        if(yankHolding) { if(down) return true; yankHolding = false; }
        if(hit == null) return false;
        if(!clicked) return false;   // (just over them: grabbing / slapping as ever - only the click is the yank's)
        if(!config.LeashYankOnClick) return false;   // (turned off in the leashes window: a click's a grab or slap as ever)
        if((DateTime.UtcNow - yankAt).TotalSeconds < 0.35) return true;
        yankAt = DateTime.UtcNow;
        yankHolding = down;
        TriggerYank(self.Address, hit.Actor);
        return true;   // (the click is the yank's - not a grab or slap)
    }

    private static float DistanceToSegment(Vector2 p, Vector2 a, Vector2 b) {
        var ab = b - a;
        var t = ab.LengthSquared() > 1e-6f ? Math.Clamp(Vector2.Dot(p - a, ab) / ab.LengthSquared(), 0, 1) : 0;
        return Vector2.Distance(p, a + ab * t);
    }

    private readonly Dictionary<(nint Pose, int Index), Written> leashFaceWritten = new();

    /// <summary>The character's other skeletons - the face's, the hair's, a hat's, ears - each hung on a body bone: if
    /// that bone was moved here, the whole skeleton moved with it (they're placed off it before we pose, so they don't
    /// follow by themselves: the head and the bunny ears stayed up while the body bent).</summary>
    private unsafe void MoveHungSkeletons(nint actor, hkaPose* bodyPose, Dictionary<int, hkQsTransformf> before) {
        var draw = ((GameCharacter*)actor)->GameObject.DrawObject;
        if(draw == null || draw->Object.GetObjectType() != ObjectType.CharacterBase) return;
        var skeleton = ((CharacterBase*)draw)->Skeleton;
        if(skeleton == null || skeleton->PartialSkeletons == null) return;
        for(var p = 1; p < skeleton->PartialSkeletonCount; p++) {
            ref var hung = ref skeleton->PartialSkeletons[p];
            int on = hung.ConnectedParentBoneIndex;
            if(on < 0 || !before.TryGetValue(on, out var was)) continue;
            var now = BoneAt(bodyPose, on, hkaPose.PropagateOrNot.DontPropagate);
            if(now == null) continue;
            var partial = hung.GetHavokPose(0);
            if(partial == null || partial->Skeleton == null || partial->ModelInSync == 0) continue;
            // the bone's move: from where it was to where it is now
            var wasTurn = Quaternion.Normalize(new Quaternion(was.Rotation.X, was.Rotation.Y, was.Rotation.Z, was.Rotation.W));
            var nowTurn = Quaternion.Normalize(new Quaternion(now->Rotation.X, now->Rotation.Y, now->Rotation.Z, now->Rotation.W));
            var turn = Quaternion.Normalize(nowTurn * Quaternion.Inverse(wasTurn));
            Vector3 pivot = ToVector(was.Translation), movedPivot = ToVector(now->Translation);
            var key = (nint)partial;
            var count = partial->Skeleton->Bones.Length;
            for(var index = 0; index < count; index++) {
                var bone = BoneAt(partial, index, hkaPose.PropagateOrNot.DontPropagate);
                if(bone == null) continue;
                var current = *bone;
                var start = leashFaceWritten.TryGetValue((key, index), out var last) && last.Valid && Same(current, last.Result) ? last.Base : current;
                var moved = Moved(start, pivot, movedPivot, turn, 1);
                *bone = moved;
                leashFaceWritten[(key, index)] = new Written { Valid = true, Base = start, Result = moved };
            }
        }
        if(leashFaceWritten.Count > 8192) leashFaceWritten.Clear();
    }

    /// <summary>The back and neck bent toward a spot (world) - <paramref name="amount"/> of the furthest bend (never
    /// past pointing right at it); the head turned back up part of the way.</summary>
    private unsafe void BendBody(nint actor, Vector3 towardWorld, float degrees, bool done) {
        var pose = Pose(actor, out _);
        if(pose == null || pose->ModelInSync == 0 || !Root(actor, out var rootAt, out var rootTurn, out var rootScale)) return;
        var body = HandBody(actor);
        int waist = BoneIndex(body, pose, "j_sebo_a"), neck = BoneIndex(body, pose, "j_kubi"), head = BoneIndex(body, pose, "j_kao");
        if(waist < 0 || neck < 0) return;
        var touched = new HashSet<int>();
        var starts = new Dictionary<int, hkQsTransformf>();
        foreach(var index in Subtree(body, pose, waist)) {
            var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) continue;
            var start = StartAfterHands(body, actor, index, *bone);
            *bone = start;
            starts[index] = start;
        }
        if(done || degrees <= 0.01f) {
            foreach(var index in starts.Keys) if(!HandsPosed(actor, index)) body.Last.Remove(index);
            return;
        }
        if(!Read(pose, waist, out var waistAt, out _) || !Read(pose, neck, out var neckAt, out _)) return;
        var toward = Vector3.Transform(towardWorld - rootAt, Quaternion.Inverse(rootTurn)) / rootScale;
        var up = neckAt - waistAt;
        var to = toward - waistAt;
        if(up.LengthSquared() < 1e-6f || to.LengthSquared() < 1e-6f) return;
        var axis = Vector3.Cross(Vector3.Normalize(up), Vector3.Normalize(to));
        if(axis.LengthSquared() < 1e-8f) return;
        axis = Vector3.Normalize(axis);
        var most = MathF.Acos(Math.Clamp(Vector3.Dot(Vector3.Normalize(up), Vector3.Normalize(to)), -1, 1));
        var angle = MathF.Min(most, MathF.Max(degrees, 0) * MathF.PI / 180);
        // (spread down the back: the lower back most, the neck least)
        var turns = new List<(Vector3 Pivot, Quaternion Turn)>();
        foreach(var (name, share) in new[] { ("j_sebo_a", 0.35f), ("j_sebo_b", 0.3f), ("j_sebo_c", 0.2f), ("j_kubi", 0.15f) }) {
            var index = BoneIndex(body, pose, name);
            if(index < 0 || !Read(pose, index, out var at, out _)) continue;
            var turn = Quaternion.CreateFromAxisAngle(axis, angle * share);
            RotateSubtree(body, pose, index, at, turn, touched);
            turns.Add((at, turn));
        }
        // (the head back up a little: looking at them, not at the floor)
        if(head >= 0 && config.LeashBendHead > 0 && Read(pose, head, out var headAt, out _)) {
            var turn = Quaternion.CreateFromAxisAngle(axis, -angle * Math.Clamp(config.LeashBendHead, 0, 1));
            RotateSubtree(body, pose, head, headAt, turn, touched);
            turns.Add((headAt, turn));
        }
        // the arms: still hanging the way they were (the shoulders go with the body, the arms don't swing up with it)
        var hang = Math.Clamp(config.LeashBendArmsHang, 0, 1);
        if(hang > 0)
            for(var side = 0; side < 2; side++) {
                var upper = BoneIndex(body, pose, $"j_ude_a_{SideName[side]}");
                if(upper < 0 || !starts.TryGetValue(upper, out var wasArm)) continue;
                var nowArm = BoneAt(pose, upper, hkaPose.PropagateOrNot.DontPropagate);
                if(nowArm == null) continue;
                var wasTurn = Quaternion.Normalize(new Quaternion(wasArm.Rotation.X, wasArm.Rotation.Y, wasArm.Rotation.Z, wasArm.Rotation.W));
                var nowTurn = Quaternion.Normalize(new Quaternion(nowArm->Rotation.X, nowArm->Rotation.Y, nowArm->Rotation.Z, nowArm->Rotation.W));
                var back = Quaternion.Slerp(Quaternion.Identity, Quaternion.Normalize(wasTurn * Quaternion.Inverse(nowTurn)), hang);
                RotateSubtree(body, pose, upper, ToVector(nowArm->Translation), back, touched);
            }
        // the face's, hair's, hat's (bunny ears'...) own skeletons: moved with the body bones they hang on
        MoveHungSkeletons(actor, pose, starts);
        foreach(var (index, start) in starts) {
            var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) continue;
            RememberAfterHands(body, actor, index, start, *bone, touched.Contains(index));
        }
    }

    /// <summary>(Walking) this leashed one's size, as last worked out (1 till then).</summary>
    private float LeashBodyScaleKnown(nint actor) =>
        !config.LeashScaleByBody ? 1 : leashBodyScales.TryGetValue(actor, out var s) ? s : PairOfCopy(actor) is var r and not 0 && leashBodyScales.TryGetValue(r, out var t) ? t : 1;

    // ------------------------------------------------------------------ the command

    // Leashes: each one clipped on someone is a line - its handle in one of your hands (up to 3 a hand, 6 in all), them
    // walking off to that side of you, each further out than the one before. A free leash can be carried (both hands)
    // as well, to clip on someone next.
    private sealed class LeashLine {
        public nint Actor;
        public int Side;      // the hand its handle's in (0 left, 1 right)
        public int Slot;      // 0.. (which of that hand's leashes: how far out to the side they walk)
        public bool Relocating;   // (moved to another spot: walking over to it, even with you standing)
        public float Length = 1;  // (this one's leash: how far out their spot is - Ctrl + the mouse wheel over them)
        public string Skin = LeashSkinClassic;   // (its look)
        public bool CuffFront;    // (handcuffs: their hands cuffed in front - else behind their back; goes with the walk mode, /slappy cpose)
        public Vector3? MinionRest;   // (a minion: where on it - a point of its model, rest pose)
        public bool Crotch;           // (a chain / thin / leather / retractable clipped to their crotch - the chastity cage - not the throat)
        public float NippleOut;       // (nipple chain: its clamps this much further out of the skin - Ctrl + the wheel over the breasts)
        public Vector3? SpotRest;     // (a chain / leather / thin / retractable on a player: where its clip goes - a spot on their skin, rest pose. Null: the throat)
        public float SpotOut;         // (...and that much further out of the skin there: Ctrl + the wheel over them)
        public Vector3? NippleRest;   // (nipple chain: where its clamps go - a spot on the left breast's skin, rest pose; the right mirrored. Null: the tips)
    }

    private readonly List<LeashLine> leashLines = new();
    private bool leashCarry;                          // a free leash in your hands (to clip on someone)
    private string leashCarrySkin = LeashSkinClassic; // (...its skin)
    private bool leashOut => leashCarry || leashLines.Count > 0;
    private const int LeashesPerHand = 3;
    private readonly Dictionary<nint, float> carryWeight = new();   // (the carrying arms, eased in / out, per character)
    private bool leashMouseWas;
    private nint leashReachTo;                        // clipping it on: the clip hand reaching to their throat
    private float leashReachT;                        // (0 .. 1: how far the reach has got)
    private bool leashReachClipped;                   // (there - clipped on; the arm eases back from it)
    private const float LeashReachTime = 1.0f;       // (the click's last snap: 1 s into it - when it's clipped on)

    /// <summary>Clipping the carried leash on someone: the clip hand reaches to their throat first, then it's on.</summary>
    private unsafe void StartLeashReach(nint who) {
        if(who == 0 || (leashReachTo != 0 && !leashReachClipped)) return;
        // (only someone right by you - within arm's reach, near enough)
        if(Objects.LocalPlayer is { } self && LeashApart(self.Position, who) > config.LeashReach) {
            if((DateTime.UtcNow - leashTooFarSaid).TotalSeconds > 3) {
                leashTooFarSaid = DateTime.UtcNow;
                Chat.Print($"[Slappy & Grabby] get closer to {NameOf(who)} to clip the leash on.");
            }
            return;
        }
        leashReachTo = who;
        leashReachT = 0;
        leashReachClipped = false;
        // (and they're your target - if they weren't)
        if(Targets.Target?.Address != who)
            foreach(var obj in Objects) if(obj.Address == who) { Targets.Target = obj; break; }
        // (the clip readied - a plug has none: it pops in when it's in)
        if(Objects.LocalPlayer is { } me && TypePart(leashCarrySkin) != "plug") PlaySound("clip_click", me.Position + Vector3.UnitY * 1.1f);
        // (where it goes is well below your hand - a minion on the ground: you kneel down to it - the game's own /kneel,
        // everyone sees it; moving gets you up)
        if(config.LeashKneel && Objects.LocalPlayer is { } kneeler && selfVelocity.Length() < 0.4f &&
           ClipSpot(who, TypePart(leashCarrySkin), out var clipAt) && FistPoint(kneeler.Address, 1 - LeashHandleSide, out var handAt, out _) &&
           clipAt.Y < handAt.Y - config.LeashKneelBelow) {
            Log.Warning($"[leash] kneeling to clip it on ({handAt.Y - clipAt.Y:0.00} m below the hand)");
            GameCommand("/kneel");
        }
    }

    private DateTime leashTooFarSaid;

    /// <summary>How far apart you and they are, on the ground (m).</summary>
    private static unsafe float LeashApart(Vector3 from, nint who) => Horizontal((Vector3)((GameObjectStruct*)who)->Position - from).Length();

    /// <summary>Every frame (UI): the reach goes on; there - clipped on.</summary>
    private unsafe void UpdateLeashReach() {
        if(leashReachTo == 0) { leashTurned.Clear(); return; }
        if(!leashCarry && !leashReachClipped || !ObjectAlive(leashReachTo)) { UnturnLeashed(); leashReachTo = 0; return; }
        if(!leashReachClipped) {
            var dt = Math.Clamp(Dalamud.Bindings.ImGui.ImGui.GetIO().DeltaTime, 0, 0.1f);
            // (they've walked off out of reach meanwhile: the hand comes back, nothing clipped on)
            if(Objects.LocalPlayer is { } reacher) {
                if(LeashApart(reacher.Position, leashReachTo) > config.LeashReach + 0.6f) { UnturnLeashed(); leashReachTo = 0; return; }
                // they turn to face you as you reach for their throat (clipped on from the side, or behind) - and you to them;
                // handcuffs: they turn their back to you, hands behind it for you
                TurnToFaceYou(leashReachTo, reacher.Position, dt, TypePart(leashCarrySkin) == "cuffs");
                TurnYouToward(leashReachTo, dt);
            }
            leashReachT += dt / LeashReachTime;
            if(leashReachT >= 1) { leashReachT = 1; leashReachClipped = true; AttachLeash(leashReachTo); leashTurned.Clear(); }
        } else if(Objects.LocalPlayer is not { } me || !carryWeight.ContainsKey(me.Address)) leashReachTo = 0;   // (the arm's back)
    }
    private readonly Dictionary<nint, float> leashTurned = new();   // (turned to face you while being clipped on: as they faced before)

    /// <summary>Someone being clipped on turned toward you (on your screen - an NPC, or anyone who isn't a pair: a pair's
    /// own game turns them).</summary>
    private unsafe void TurnToFaceYou(nint who, Vector3 you, float dt, bool away = false) {
        var obj = (GameObjectStruct*)who;
        if(obj->ObjectKind == FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind.Pc && IsPair(who)) return;
        if(obj->ObjectKind == FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind.Pc && obj->ObjectIndex < 200 && !led.ContainsKey(who)) return;   // (a real player: the server puts them back)
        if(!leashTurned.ContainsKey(who)) leashTurned[who] = obj->Rotation;
        var to = Horizontal(you - (Vector3)obj->Position);
        if(to.LengthSquared() < 1e-4f) return;
        var facing = TurnToward(obj->Rotation, MathF.Atan2(to.X, to.Z) + (away ? MathF.PI : 0), 5f * dt);
        obj->SetRotation(facing);
        if(led.TryGetValue(who, out var l)) l.Facing = facing;
    }

    /// <summary>You turned toward someone (standing still - walking, the game turns you the way you go).</summary>
    private unsafe void TurnYouToward(nint who, float dt) {
        if(Objects.LocalPlayer is not { } self || selfVelocity.Length() > 0.4f) return;
        var me = (GameObjectStruct*)self.Address;
        var to = Horizontal((Vector3)((GameObjectStruct*)who)->Position - (Vector3)me->Position);
        if(to.LengthSquared() < 1e-4f) return;
        me->SetRotation(TurnToward(me->Rotation, MathF.Atan2(to.X, to.Z), 6f * dt));
    }

    /// <summary>A clip-on that didn't happen: they face the way they did before.</summary>
    private unsafe void UnturnLeashed() {
        foreach(var (who, rotation) in leashTurned)
            if(ObjectAlive(who) && !MyLeashOn(who)) ((GameObjectStruct*)who)->SetRotation(rotation);
        leashTurned.Clear();
    }

    private const int LeashHandleSide = 1;
    private const float LeashClickRange = 12f;       // (how far off a throat can be clicked to clip the leash on)            // the handle's hand (the clip's in the other while carried)

    /// <summary>Your leash is on someone now.</summary>
    private bool LeashAttached() => leashLines.Count > 0;

    /// <summary>The spot (0..5: left hand's three, then the right's) - its angle round from behind (radians, toward that
    /// hand's side) and distance.</summary>
    private (float Angle, float Distance) LeashSpot(int side, int slot) {
        var i = Math.Clamp(side, 0, 1) * LeashesPerHand + Math.Clamp(slot, 0, LeashesPerHand - 1);
        var front = LeashFront;
        var angles = front ? config.LeashFrontAngle : config.LeashSpotAngle;
        var distances = front ? config.LeashFrontDistance : config.LeashSpotDistance;
        var angle = angles is { Length: 6 } ? angles[i] : (front ? 20f + slot * 25f : 28f + slot * 30f);
        var distance = distances is { Length: 6 } ? distances[i] : (front ? 1f : 1.15f);
        return (angle * MathF.PI / 180, Math.Clamp(distance * Math.Clamp(config.LeashDistanceScale, 0.3f, 1f), 0.3f, 4f));
    }

    private bool LeashFront => config.LeashMode == 1;
    private bool LeashFree => config.LeashMode == 2;   // (free: nobody's walked, pulled or slowed - and it stays on however far apart you get)

    /// <summary>/slappy cpose: the pose of what you're doing changed - on a leash: them pulled along behind you, or walked
    /// in front of you.</summary>
    private void ChangePose() {
        // carrying (or carried): the next way of carrying (Carry.cs)
        if(NextCarryPose()) return;
        // (handcuffs go with it: pulled along behind you - cuffed in front of them; walked in front of you - behind their back)
        if(leashLines.Count > 0 || leashCarry) {
            config.LeashMode = config.LeashMode switch { 0 => 1, 1 => 2, _ => 0 };
            Save();
            if(LeashFree) {
                Chat.Print("[Slappy & Grabby] leash: free mode - nobody's walked along or slowed down.");
                Log.Warning("[leash] mode free");
                return;
            }
            var cuffs = leashLines.Exists(l => TypePart(l.Skin) == "cuffs")
                ? (LeashFront ? " (cuffed behind their back)" : " (cuffed in front)") : string.Empty;
            Chat.Print((LeashFront ? "[Slappy & Grabby] leash: you walk them in front of you." : "[Slappy & Grabby] leash: you pull them along behind you.") + cuffs);
            Log.Warning($"[leash] mode {(LeashFront ? "in front" : "behind")}");
            return;
        }
        // holding hands: the next way of holding them (HoldPoses.cs)
        if(NextHoldPose()) return;
        Chat.Print("[Slappy & Grabby] nothing to change the pose of right now (/slappy cpose works with a leash out, or holding hands).");
    }

    /// <summary>Which way from you that spot is (flat, unit) - you at this facing.</summary>
    private Vector3 LeashSpotWay(float rotation, int side, int slot) {
        var yaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, rotation);
        var left = Vector3.Transform(Vector3.UnitX, yaw);
        var back = Vector3.Transform(Vector3.UnitZ, yaw) * (LeashFront ? 1 : -1);   // (from straight ahead, walking them in front)
        var (angle, _) = LeashSpot(side, slot);
        return Vector3.Normalize(back * MathF.Cos(angle) + left * (MathF.Sin(angle) * (side == 0 ? 1 : -1)));
    }

    /// <summary>Dev: the six spots drawn on the ground round you (the taken ones bright, with who's there).</summary>
    private unsafe void DrawLeashSpots() {
        if(!config.LeashShowSpots || Objects.LocalPlayer is not { } self || Client.IsGPosing) return;
        var draw = Dalamud.Bindings.ImGui.ImGui.GetForegroundDrawList();
        var at = self.Position;
        var ring = config.LeashKeepApart * 0.5f;
        for(var side = 0; side < 2; side++)
            for(var slot = 0; slot < LeashesPerHand; slot++) {
                var way = LeashSpotWay(self.Rotation, side, slot);
                LeashLine? taken = null;
                foreach(var line in leashLines) if(line.Side == side && line.Slot == slot) taken = line;
                var spot = at + way * (LeashSpot(side, slot).Distance * (taken != null ? LeashBodyScaleKnown(taken.Actor) * taken.Length : 1));
                var hue = side == 0 ? new Vector4(0.35f, 0.75f, 1f, 1f) : new Vector4(1f, 0.55f, 0.35f, 1f);
                if(taken == null) hue.W = 0.45f;
                if(leashSpotHovered == side * LeashesPerHand + slot) hue = new Vector4(1f, 1f, 0.3f, 1f);
                var colour = Dalamud.Bindings.ImGui.ImGui.GetColorU32(hue);
                // the ring (keep-apart size), the line out to it from you, an arrow for which way they'd face
                Vector2? first = null, last = null;
                for(var k = 0; k <= 24; k++) {
                    var a = k / 24f * MathF.PI * 2;
                    if(!GameGui.WorldToScreen(spot + new Vector3(MathF.Cos(a), 0, MathF.Sin(a)) * ring, out var q)) { last = null; continue; }
                    if(last is { } p) draw.AddLine(p, q, colour, taken != null ? 3f : 1.5f);
                    first ??= q;
                    last = q;
                }
                if(GameGui.WorldToScreen(at, out var me) && GameGui.WorldToScreen(spot, out var there)) {
                    draw.AddLine(me, there, colour, 1f);
                    draw.AddCircleFilled(there, 3, colour);
                    var label = $"{(side == 0 ? "L" : "R")}{slot + 1}";
                    if(taken != null) label += " " + NameOf(taken.Actor);
                    draw.AddText(there + new Vector2(8, -8), colour, label);
                }
                // (where they really stand now, if on this one: a dot joined to the spot)
                if(taken != null && led.TryGetValue(LedKey(taken.Actor), out var l) &&
                   GameGui.WorldToScreen(l.At, out var now) && GameGui.WorldToScreen(spot, out var target))
                    draw.AddLine(now, target, Dalamud.Bindings.ImGui.ImGui.GetColorU32(new Vector4(1, 1, 1, 0.5f)), 1f);
            }
    }

    private int leashSpotHovered = -1;   // (dev window: the spot whose controls the mouse is over - drawn yellow)

    private LeashLine? LeashLineOf(nint actor) {
        var real = PairOfCopy(actor) is var r and not 0 ? r : actor;
        foreach(var line in leashLines) if(line.Actor == real || line.Actor == actor) return line;
        // (GPose: the leash is drawn on their GPose copy - still theirs)
        if(Client.IsGPosing) foreach(var line in leashLines) if(InGPose(line.Actor) == actor) return line;
        return null;
    }

    /// <summary>In GPose: a character's GPose copy (the one drawn there - the same name, among the GPose objects), or 0
    /// if they have none. Outside GPose: themselves.</summary>
    private nint InGPose(nint actor) {
        if(!Client.IsGPosing || actor == 0) return actor;
        string? name = null;
        foreach(var obj in Objects)
            if(obj.Address == actor) {
                if(obj.ObjectIndex >= 200) return actor;
                name = obj.Name.TextValue;
                break;
            }
        if(string.IsNullOrEmpty(name)) return 0;
        foreach(var obj in Objects)
            if(obj.ObjectIndex >= 200 && obj is Dalamud.Game.ClientState.Objects.Types.ICharacter && obj.Name.TextValue == name) return obj.Address;
        return 0;
    }

    /// <summary>This one's leash unclipped (back in your hands as the free one).</summary>
    private void UnclipLeash(nint actor) {
        if(LeashLineOf(actor) is not { } line) return;
        leashLines.Remove(line);
        RenumberLeashes();
        leashCarry = true;
        leashCarrySkin = line.Skin;
        Log.Warning($"[leash] unclipped - {NameOf(actor)}");
    }

    /// <summary>Each leash on a spot of its own (spots can be left empty - one leash can be on a hand's 3rd): any on a
    /// spot that's taken, or off the end, put on that hand's first free one.</summary>
    private void RenumberLeashes() {
        for(var side = 0; side < 2; side++) {
            var taken = new bool[LeashesPerHand];
            var loose = new List<LeashLine>();
            foreach(var line in leashLines) {
                if(line.Side != side) continue;
                if(line.Slot >= 0 && line.Slot < LeashesPerHand && !taken[line.Slot]) taken[line.Slot] = true;
                else loose.Add(line);
            }
            foreach(var line in loose) {
                var free = Array.IndexOf(taken, false);
                if(free < 0) break;
                line.Slot = free;
                taken[free] = true;
            }
        }
    }

    /// <summary>/slappy leash: a leash out, carried in both hands, to clip on (the hold hands key, or Ctrl / Alt + click on
    /// a throat) - holding hands with someone: straight onto them. Carrying one: put away. Leashes on people already: another
    /// one out (up to 6).</summary>
    private unsafe void ToggleLeash() => ToggleLeash(null);

    /// <summary>/slappy leash: carrying one - put away; else the skins to pick from (picked: <see cref="TakeLeashOut"/>).
    /// "/slappy leash gold": that one, no picking.</summary>
    private void LeashCommand(string? skin) {
        // (GPose: the leashes window - who holds one and who's on it picked there)
        if(Client.IsGPosing) { leashWindow.IsOpen = true; return; }
        if(carries.Count > 0 && !leashCarry) { Chat.Print("[Slappy & Grabby] no leash while you carry someone - put them down first (/slappy carry)."); return; }
        if(leashCarry) { ToggleLeash(null); return; }
        if(skin != null) {
            foreach(var (id, name, _) in LeashSkins)
                if(id.Equals(skin, StringComparison.OrdinalIgnoreCase) || name.Equals(skin, StringComparison.OrdinalIgnoreCase)) { ToggleLeash(id); return; }
            Chat.Print($"[Slappy & Grabby] no leash called {skin} - there's {string.Join(", ", Array.ConvertAll(LeashSkins, k => k.Id))}.");
            return;
        }
        leashPickWindow.IsOpen = true;   // (the picker, every time)
    }

    /// <summary>A leash taken out (or put away) - in this skin (null: the last one picked).</summary>
    private unsafe void ToggleLeash(string? skin) {
        if(Objects.LocalPlayer is not { } self) return;
        if(skin != null && !leashCarry) { config.LeashSkin = skin; Save(); }
        if(!leashCarry) PutPhoneAway();   // (the leash in both hands: the phone put away)
        if(leashCarry) {
            HideMyLeashNow();   // (gone first - then the hands let go)
            leashCarry = false;
            leashReachTo = 0;
            Chat.Print(leashLines.Count > 0 ? "[Slappy & Grabby] spare leash put away." : "[Slappy & Grabby] leash put away.");
            if(Chainy(TypePart(leashCarrySkin))) PlaySoundOf("chain_rattle", 2, self.Position + Vector3.UnitY, 0.7f);
            Log.Warning("[leash] put away");
            return;
        }
        if(leashLines.Count >= LeashesPerHand * 2) { Chat.Print("[Slappy & Grabby] six leashes is all your hands can hold."); return; }
        if(leashLines.Count == 0) {
            // your hand holds someone's hand: that hand takes a leash - they're on it
            foreach(var h in hands) {
                if(h is not { Releasing: false } || h.Actor == self.Address || ZoneDef.All[h.Zone].Kind != ZoneKind.Hand) continue;
                AttachLeash(h.Actor, h.Side);
                return;
            }
            // a pair holds your hand: on your leash (their hand lets go of yours when they hear it)
            foreach(var remote in remotes.Values) {
                if(remote.Owner == 0 || !HoldsMyHandOnly(remote, self.Address) || !HandsAgreed(remote)) continue;
                AttachLeash(PairOfCopy(remote.Owner) is var r and not 0 ? r : remote.Owner);
                return;
            }
        }
        // a free one in your hands, ready to clip on
        leashCarry = true;
        leashCarrySkin = PickedLook();
        if(Chainy(TypePart(leashCarrySkin))) PlaySoundOf("chain_rattle", 2, self.Position + Vector3.UnitY, 0.8f);
        foreach(var h in hands) if(h is { Releasing: false }) h.Releasing = true;
        Chat.Print(leashLines.Count > 0 ? $"[Slappy & Grabby] another leash in hand ({leashLines.Count} on) - clip it on someone too."
            : "[Slappy & Grabby] leash in hand - hold the hold hands key, or Ctrl / Alt + click someone's throat, to clip it on.");
        SayIfNoLeashMinion(self.Address, 0);
        Log.Warning("[leash] out - carried");
    }

    /// <summary>A leash clipped onto someone - its handle in the hand with the fewest leashes (the right, if even), or the
    /// one asked for.</summary>
    private unsafe void AttachLeash(nint who, int side = -1) {
        if(who == 0 || Objects.LocalPlayer is not { } self || LeashLineOf(who) != null) return;
        if(!IsCompanion(who) && DrawnLalafell(who)) return;   // (left out - like grabs)
        if(!IsCompanion(who) && SelfLalafell) { Chat.Print("[Slappy & Grabby] your leash only goes on a minion."); return; }
        // (other players: your pairs only - the dev test aside; and not one who just said no)
        if(IsPlayer(who) && !IsPair(who) && !StrangersTest) { Chat.Print("[Slappy & Grabby] leashes only go on your synced pairs."); return; }
        if(RemoteFor(who) is { LeashDeniesMe: true }) { Chat.Print($"[Slappy & Grabby] {NameOf(who)} said no just now - give it a moment."); return; }
        int left = 0, right = 0;
        foreach(var line in leashLines) if(line.Side == 0) left++; else right++;
        if(side < 0 || (side == 0 ? left : right) >= LeashesPerHand) side = right <= left ? 1 : 0;
        if((side == 0 ? left : right) >= LeashesPerHand) { Chat.Print("[Slappy & Grabby] six leashes is all your hands can hold."); return; }
        foreach(var h in hands) if(h is { Releasing: false }) h.Releasing = true;
        var added = new LeashLine { Actor = who, Side = side, Slot = -1, Skin = leashCarry ? leashCarrySkin : PickedLook() };   // (-1: the hand's first free spot)
        // (a nipple chain whose clamps' spot was picked before clipping it on: there)
        if(nipplePicked is { } picked && picked.Actor == who && TypePart(added.Skin) == "nipple") added.NippleRest = picked.Spot;
        nipplePicked = null;
        if(crotchPicked == who && ThroatType(TypePart(added.Skin))) added.Crotch = true;
        if(minionPicked is { } onMinion && onMinion.Actor == who) added.MinionRest = onMinion.Spot;
        minionPicked = null;
        crotchPicked = 0;
        leashLines.Add(added);
        Count(ref config.StatLeashesClipped);
        if(TypePart(added.Skin) == "plug") PlaySound("plug_pop", (Vector3)((GameObjectStruct*)who)->Position + Vector3.UnitY * 0.9f);   // (in it goes)
        leashPickWindow.IsOpen = false;   // (the picker's done with: it's on someone)
        RenumberLeashes();
        leashCarry = false;
        if(RemoteFor(who) != null && !LeashAcceptedBy(who)) SayLeashWaiting(who);   // (a pair: asked first - LeashConsent.cs)
        else Chat.Print($"[Slappy & Grabby] {NameOf(who)} is on your leash ({leashLines.Count} on) - /slappy leash for another one.");
        SayIfNoLeashMinion(self.Address, who);
        Log.Warning($"[leash] clipped on - {NameOf(who)} ({(side == 0 ? "left" : "right")} hand)");
    }

    /// <summary>Every frame (UI): carrying the leash, Ctrl / Alt held - the throats in reach are marked; a click on one
    /// clips it on.</summary>
    private unsafe bool UpdateLeashClick() {
        if(!leashCarry || Objects.LocalPlayer is not { } self || Client.IsGPosing) return false;
        // (Ctrl / Alt: read both ways - the game's key state and ImGui's - Alt didn't always show in the game's)
        var io = Dalamud.Bindings.ImGui.ImGui.GetIO();
        var modifier = io.KeyCtrl || io.KeyAlt || KeyDown(Dalamud.Game.ClientState.Keys.VirtualKey.CONTROL) || KeyDown(Dalamud.Game.ClientState.Keys.VirtualKey.MENU) ||
            KeyDown(Dalamud.Game.ClientState.Keys.VirtualKey.LMENU) || KeyDown(Dalamud.Game.ClientState.Keys.VirtualKey.RMENU) ||
            (GetAsyncKeyState(0x12) & 0x8000) != 0 || (GetAsyncKeyState(0x11) & 0x8000) != 0;
        if(!modifier) return false;
        var mouse = Dalamud.Bindings.ImGui.ImGui.GetMousePos();
        nint best = 0;
        var bestDistance = 110f * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;   // (round the throat - nothing drawn)
        var bestStart = bestDistance;
        foreach(var obj in Objects) {
            // (event NPCs are the game's own client-side objects - their indices are past 200, so no index limit here)
            if(obj.Address == self.Address || obj is not Dalamud.Game.ClientState.Objects.Types.ICharacter || LeashLineOf(obj.Address) != null) continue;
            if(obj.ObjectKind is not (ObjectKind.Pc or ObjectKind.EventNpc or ObjectKind.BattleNpc)) continue;
            if(Vector3.Distance(obj.Position, self.Position) > LeashClickRange || !Allowed(obj) || !Leashable(obj)) continue;   // (players: pairs only - LeashConsent.cs)
            if(Horizontal(obj.Position - self.Position).Length() > config.LeashReach) continue;   // (only someone close enough to reach)
            // anywhere on them: over their body (its bones, as thick as the body / the limbs are) - or round the throat
            var distance = BodyUnderMouse(obj.Address, mouse) * bestStart;
            if(CollarPoint(obj.Address, out var throat, out _) && GameGui.WorldToScreen(throat, out var onScreen))
                distance = MathF.Min(distance, Vector2.Distance(onScreen, mouse));
            if(distance < bestDistance) { bestDistance = distance; best = obj.Address; }
        }
        if(best == 0) return false;
        // (the click: ImGui's, or the mouse button itself going down - the game window had it, not ImGui)
        var down = GameInFront() && (GetAsyncKeyState(0x01) & 0x8000) != 0;   // (a click in another window isn't one here)
        var clicked = Dalamud.Bindings.ImGui.ImGui.IsMouseClicked(Dalamud.Bindings.ImGui.ImGuiMouseButton.Left) || (down && !leashMouseWas);
        leashMouseWas = down;
        if(!clicked) return false;
        // (clicked on them, not on a spot: a nipple chain's clamps on the tips - but not while already reaching: the
        // button still down from picking the spot read as a new click here, and lost the spot)
        if(leashReachTo != 0 && !leashReachClipped) return true;
        nipplePicked = null;
        // (a throat leash clicked on their crotch: clipped on there - the chastity cage)
        crotchPicked = ThroatType(TypePart(leashCarrySkin)) && CrotchPoint(best, out var crotchAt, out _) && GameGui.WorldToScreen(crotchAt, out var crotchOn) &&
            Vector2.Distance(crotchOn, mouse) < 45f * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale ? best : 0;
        StartLeashReach(best);
        return true;   // (the click is the leash's - not a grab)
    }

    // (the body's bones, two by two, and how thick round them it is: the torso / head, the arms, the legs)
    private static readonly (string A, string B, float Thick)[] BodyBones = {
        ("j_kao", "j_kubi", 0.13f), ("j_kubi", "j_sebo_c", 0.12f), ("j_sebo_c", "j_sebo_b", 0.17f), ("j_sebo_b", "j_sebo_a", 0.16f),
        ("j_sebo_a", "j_kosi", 0.17f), ("j_kosi", "j_asi_a_l", 0.15f), ("j_kosi", "j_asi_a_r", 0.15f),
        ("j_asi_a_l", "j_asi_b_l", 0.09f), ("j_asi_b_l", "j_asi_c_l", 0.07f), ("j_asi_c_l", "j_asi_d_l", 0.06f),
        ("j_asi_a_r", "j_asi_b_r", 0.09f), ("j_asi_b_r", "j_asi_c_r", 0.07f), ("j_asi_c_r", "j_asi_d_r", 0.06f),
        ("j_sebo_c", "j_ude_a_l", 0.07f), ("j_ude_a_l", "j_ude_b_l", 0.06f), ("j_ude_b_l", "j_te_l", 0.05f),
        ("j_sebo_c", "j_ude_a_r", 0.07f), ("j_ude_a_r", "j_ude_b_r", 0.06f), ("j_ude_b_r", "j_te_r", 0.05f),
    };

    /// <summary>How far the mouse is from someone's body on screen, in body thicknesses (under 1: on them).</summary>
    private unsafe float BodyUnderMouse(nint actor, Vector2 mouse) {
        var pose = Pose(actor, out _);
        if(pose == null || !Root(actor, out var rootAt, out var rootTurn, out var rootScale) || !CameraPosition(out var camera)) return float.MaxValue;
        var body = HandBody(actor);
        var best = float.MaxValue;
        foreach(var (a, b, thick) in BodyBones) {
            if(!Read(pose, BoneIndex(body, pose, a), out var am, out _) || !Read(pose, BoneIndex(body, pose, b), out var bm, out _)) continue;
            var aw = rootAt + Vector3.Transform(am * rootScale, rootTurn);
            var bw = rootAt + Vector3.Transform(bm * rootScale, rootTurn);
            if(!GameGui.WorldToScreen(aw, out var asn) || !GameGui.WorldToScreen(bw, out var bsn)) continue;
            // (how thick that is on screen: the middle, and a point that far off it across the view)
            var mid = (aw + bw) / 2;
            var across = SafeNormal(Vector3.Cross(Vector3.UnitY, mid - camera), Vector3.UnitX) * thick * rootScale.Y;
            if(!GameGui.WorldToScreen(mid, out var midOn) || !GameGui.WorldToScreen(mid + across, out var sideOn)) continue;
            var pixels = MathF.Max(Vector2.Distance(midOn, sideOn), 6f);
            best = MathF.Min(best, DistanceToSegment(mouse, asn, bsn) / pixels);
        }
        return best;
    }

    private void SayIfNoLeashMinion(nint holder, nint leashed) {
        if(!LeashOwnFailed) return;   // (the plugin brings its own leash)
        if(LeashMinion(holder, leashed) != 0) return;
        Chat.Print("[Slappy & Grabby] Penumbra isn't there to show the leash - one of you summons the Wind-Up Leviathan with the Slappy Leash mod on instead.");
    }

    /// <summary>This pair has you on one of their leashes.</summary>
    private bool LeashedBy(nint actor) {
        if(Objects.LocalPlayer is not { } self || RemoteFor(actor) is not { } remote) return false;
        if(CarriesMe(remote)) return true;   // (carried by them: led just the same - Carry.cs)
        if(remote.LeashMode == 2) return false;   // (free mode: on it, but not led by it)
        foreach(var line in remote.LeashLines) if(line.Actor == self.Address) return true;
        return false;
    }

    /// <summary>Your leash is on this one.</summary>
    private bool MyLeashOn(nint actor) => LeashLineOf(actor) != null;

    // ------------------------------------------------------------------ the minion

    /// <summary>The leash minion out with these two (either one's): a companion whose skeleton has the leash bones.</summary>
    private unsafe nint LeashMinion(nint holder, nint leashed) {
        // the plugin's own leash for the holder (no minion needed) - asked for here, made on the UI thread
        if(holder != 0) {
            WantLeashActor(holder, leashed, LeashSkinOf(holder, leashed));
            var own = LeashActorOf(holder, leashed);
            if(own != 0 && MinionPose(own, out _) is var ownPose && ownPose != null && LeashBone(ownPose, "j_leash_00") >= 0) return own;
            if(!LeashOwnFailed) return 0;   // (being made - a moment)
        }
        uint a = holder != 0 ? ((GameObjectStruct*)holder)->EntityId : 0, b = leashed != 0 ? ((GameObjectStruct*)leashed)->EntityId : 0;
        foreach(var obj in Objects) {
            if(obj.ObjectKind != ObjectKind.Companion) continue;
            // (whose it is: the minion's owner id - or the owner's own minion pointer; your own minion's owner id
            // didn't match the plain one)
            var c = (GameCharacter*)obj.Address;
            var owner = c->CompanionOwnerId;
            var plain = ((GameObjectStruct*)obj.Address)->OwnerId;
            var theirs = (a != 0 && (owner == a || plain == a)) || (b != 0 && (owner == b || plain == b)) ||
                (holder != 0 && (nint)((GameCharacter*)holder)->CompanionData.CompanionObject == obj.Address) ||
                (leashed != 0 && (nint)((GameCharacter*)leashed)->CompanionData.CompanionObject == obj.Address);
            if(!theirs) continue;
            if(MinionPose(obj.Address, out _) is var pose && pose != null && LeashBone(pose, "j_leash_00") >= 0) return obj.Address;
        }
        return 0;
    }

    private static unsafe hkaPose* MinionPose(nint actor, out Skeleton* skeleton) {
        skeleton = null;
        var draw = ((GameCharacter*)actor)->GameObject.DrawObject;
        if(draw == null || draw->Object.GetObjectType() != ObjectType.CharacterBase) return null;
        skeleton = ((CharacterBase*)draw)->Skeleton;
        if(skeleton == null || skeleton->PartialSkeletons == null || skeleton->PartialSkeletonCount < 1) return null;
        var pose = skeleton->PartialSkeletons[0].GetHavokPose(0);
        if(pose == null || pose->Skeleton == null || pose->Skeleton->Bones.Length > 512) return null;
        return pose;
    }

    private static unsafe int LeashBone(hkaPose* pose, string name) {
        var bones = pose->Skeleton->Bones;
        for(var i = 0; i < bones.Length; i++)
            if(string.Equals(bones[i].Name.String, name, StringComparison.Ordinal)) return i;
        return -1;
    }

    // ------------------------------------------------------------------ every frame (bone update)

    /// <summary>Every frame, after the hands: each leash's bones - the clip at the throat, the handle in the fist.</summary>
    private unsafe void ApplyLeashes() {
        var now = DateTime.UtcNow;
        leashCancelled.Clear();
        leashFistPosed.Clear();
        var posed = new HashSet<nint>();
        void One(nint holder, int side, nint leashed, int slot = 0) {
            if(holder == 0) return;
            var minion = LeashMinion(holder, leashed);
            if(minion == 0) return;
            posed.Add(minion);
            if(((GameObjectStruct*)minion)->DrawObject is var shown && shown != null && !shown->IsVisible) shown->IsVisible = true;
            if(!ropes.TryGetValue((holder, leashed), out var rope)) {
                // (an NPC's copy taking over on the leash - or the real one back: the same leash carries on, no click)
                var other = leashed != 0 && CloneOf(leashed) is { Original: not 0 } copyOf ? copyOf.Original : 0;
                if(other == 0 && leashed != 0) foreach(var c in npcClones) if(c.Original == leashed) { other = c.Clone; break; }
                if(other != 0 && ropes.Remove((holder, other), out var carried)) {
                    ropes[(holder, leashed)] = rope = carried;
                    rope.SeenAt = now;
                    PoseLeash(rope, holder, side, leashed, minion, slot);
                    return;
                }
                ropes[(holder, leashed)] = rope = new LeashRope();
                var reached = SelfActor() is { } me && me.Address == holder && leashReachTo == leashed;
                if(leashed != 0 && !reached) {
                    var popped = TypePart(LeashSkinOf(holder, leashed)) == "plug";
                    if(!popped || SelfActor() is not { } popper || popper.Address != holder)   // (yours popped as it went on)
                    PlaySound(popped ? "plug_pop" : "clip_click", (Vector3)((GameObjectStruct*)leashed)->Position + Vector3.UnitY * (popped ? 0.9f : 1.4f), 1, popped ? 0 : 0.75f);
                    BendOnce(leashed, holder, side);
                }
            }
            rope.SeenAt = now;
            PoseLeash(rope, holder, side, leashed, minion, slot);
        }
        var carrying = new List<nint>();
        var fists = new List<(nint Who, bool Left, bool Right)>();
        if(SelfActor() is { } self) {
            bool left = false, right = false;
            foreach(var line in leashLines) {
                if(!ObjectAlive(line.Actor)) continue;
                if(line.Side == 0) left = true; else right = true;
            }
            if(leashCarry) carrying.Add(self.Address);
            else if(left || right) fists.Add((self.Address, left, right));
        }
        foreach(var remote in remotes.Values) {
            if(remote.Owner == 0) continue;
            bool left = false, right = false;
            foreach(var line in remote.LeashLines) { if(line.Side == 0) left = true; else right = true; }
            if(remote.LeashOut) carrying.Add(remote.Owner);
            else if(left || right) fists.Add((remote.Owner, left, right));
        }
        // (GPose: whoever holds one put between two there)
        if(Client.IsGPosing)
            foreach(var (poser, line) in poseLeashesNow) {
                if(!ObjectAlive(poser) || !ObjectAlive(line.Actor)) continue;
                var held = fists.FindIndex(f => f.Who == poser);
                if(held < 0) fists.Add((poser, line.Side == 0, line.Side == 1));
                else fists[held] = (poser, fists[held].Left || line.Side == 0, fists[held].Right || line.Side == 1);
            }
        // the hands holding leashes (not carrying one): closed round the handles - the arms as animated, or (walking
        // them in front of you) reaching forward a little
        foreach(var (who, left, right) in fists) {
            var front = SelfActor() is { } meNow && meNow.Address == who ? LeashFront : RemoteFor(who) is { LeashFrontMode: true };
            var was = frontArmWeight.TryGetValue(who, out var known) ? known : 0;
            var w = Math.Clamp(was + (front ? lastDt : -lastDt) / 0.4f, 0, 1);
            frontArmWeight[who] = w;
            LeashFists(who, left, right, SmoothStep(w), was > 0 && w <= 0);
        }
        foreach(var who in new List<nint>(frontArmWeight.Keys)) {
            var stillHeld = false;
            foreach(var f in fists) if(f.Who == who) stillHeld = true;
            if(!stillHeld) { if(frontArmWeight[who] > 0) LeashFists(who, true, true, 0, true, false); frontArmWeight.Remove(who); }
        }
        // (test) the tall bending down to the hand clipping a leash on them - before the arms reach and the leashes are posed
        // (the hand reaches for, and the clip goes to, where the neck ended up)
        UpdateLeashBends();
        // handcuffs: the cuffed ones' hands behind their backs (or in front) - before the leashes go on their wrists
        if(SelfActor() is { } cuffer)
            foreach(var line in leashLines) {
                line.CuffFront = !LeashFront;   // (pulled along behind you: cuffed in front - walked in front of you: behind their back)
                if(ObjectAlive(line.Actor) && TypePart(line.Skin) == "cuffs") WantCuffs(line.Actor, line.CuffFront);
            }
        foreach(var remote in remotes.Values)
            if(remote.Owner != 0)
                foreach(var line in remote.LeashLines) if(line.Actor != 0 && ObjectAlive(line.Actor) && TypePart(line.Skin) == "cuffs") WantCuffs(line.Actor, line.CuffFront);
        // (being cuffed: their hands behind their back, held out to you, as your hand comes)
        if(leashReachTo != 0 && !leashReachClipped && leashCarry && TypePart(leashCarrySkin) == "cuffs" && ObjectAlive(leashReachTo)) WantCuffs(leashReachTo, false);
        UpdateCuffs();
        // carried: both forearms out in front, the handle in one hand, the clip in the other
        foreach(var who in carrying) if(!carryWeight.ContainsKey(who)) carryWeight[who] = 0;
        foreach(var who in new List<nint>(carryWeight.Keys)) {
            var wanted = carrying.Contains(who);
            var w = Math.Clamp(carryWeight[who] + (wanted ? lastDt : -lastDt) / 0.35f, 0, 1);
            carryWeight[who] = w;
            if(!ObjectAlive(who)) { carryWeight.Remove(who); continue; }
            // (yours: the clip hand reaching to a throat - and once clipped on, only that arm eases back, the other
            // has the handle now)
            var mine = SelfActor() is { } me && me.Address == who;
            var reachTo = mine ? leashReachTo : 0;
            var reach = !mine || reachTo == 0 ? 0 : leashReachClipped ? 1 : SmoothStep(Math.Clamp(leashReachT, 0, 1));
            if(mine && reachTo != 0 && !leashReachClipped) BendWithReach(reachTo, who, 1 - LeashHandleSide, SmoothStep(Math.Clamp(leashReachT, 0, 1)));
            var onlyClipArm = false;   // (both arms ease back together - the handle hand closes again as it settles)
            PoseCarryArms(who, SmoothStep(w), w <= 0, onlyClipArm, reachTo, reach);
            if(w <= 0 && !wanted) carryWeight.Remove(who);
            else if(wanted) One(who, LeashHandleSide, 0);
        }
        // the leashes on people (after the arms: the handles go where the fists ended up)
        if(SelfActor() is { } me2)
            // (GPose: between the GPose copies - yours and theirs: the ones drawn and posed there)
            foreach(var line in leashLines) if(ObjectAlive(line.Actor) && InGPose(line.Actor) is var shownAs and not 0) One(me2.Address, line.Side, shownAs, line.Slot);
        // (GPose: the ones put between two there)
        if(Client.IsGPosing)
            foreach(var (poser, line) in poseLeashesNow) if(ObjectAlive(poser) && ObjectAlive(line.Actor)) One(poser, line.Side, line.Actor, line.Slot);
        foreach(var remote in remotes.Values)
            if(remote.Owner != 0 && !Client.IsGPosing)   // (GPose: only your own leashes - the others' holders have no say there)
                foreach(var line in remote.LeashLines)
                    if(line.Actor != 0 && ObjectAlive(line.Actor)) One(remote.Owner, line.Side, line.Actor, line.Slot);
        // (where the hands are now, posed: what the bending ones bend toward next frame)
        foreach(var state in leashBends.Values)
            if(ObjectAlive(state.Holder) && FistPoint(state.Holder, state.Side, out var bendHand, out _)) state.Toward = bendHand;
        foreach(var yank in yanks.Values)
            if(ObjectAlive(yank.Holder) && FistPoint(yank.Holder, yank.Side, out var yankHand, out _)) yank.Toward = yankHand;
        // the arms holding leashes: as we leave them, recorded - next frame, what Customize+ did to them is measured
        // against it (and undone)
        var withLeash = new List<nint>();
        foreach(var (who, _, _) in fists) withLeash.Add(who);
        foreach(var who in carryWeight.Keys) if(!withLeash.Contains(who)) withLeash.Add(who);
        // (and whoever has a clip / clamps on a spot of their skin: where that skin's drawn - after Customize+ & co have
        // sized them - is what the clip goes on, not where it was before that)
        foreach(var line in leashLines) if((line.SpotRest != null || line.NippleRest != null) && !withLeash.Contains(line.Actor)) withLeash.Add(line.Actor);
        if(Client.IsGPosing) foreach(var (_, line) in poseLeashesNow) if(line.SpotRest != null && !withLeash.Contains(line.Actor)) withLeash.Add(line.Actor);
        foreach(var remote in remotes.Values)
            foreach(var line in remote.LeashLines) if((line.SpotRest != null || line.NippleRest != null) && line.Actor != 0 && !withLeash.Contains(line.Actor)) withLeash.Add(line.Actor);
        if(withLeash.Count > 0) {
            var all = new List<nint>(deltaActors);
            foreach(var who in withLeash) {
                if(!ObjectAlive(who)) continue;
                RecordPre(who);
                if(!all.Contains(who)) all.Add(who);
            }
            deltaActors = all.ToArray();
        }
        ApplySigns();
        ApplyPhones(posed);
        // the plugin's own leashes no longer held this frame: hidden at once (not dropped to lie as modelled for the
        // moment till they're taken away)
        // (and put far under the ground, tiny: hidden alone, a phone put away still showed for a moment - as modelled,
        // out in front of whoever had it - before it was taken away)
        lock(leashActorsLock)
            foreach(var a in leashActors.Values) {
                if(a.Stage != 2 || posed.Contains(a.Address)) continue;
                var unheld = (GameObjectStruct*)a.Address;
                var hide = unheld->DrawObject;
                if(hide != null && hide->IsVisible) hide->IsVisible = false;
                var where = (Vector3)unheld->Position;
                if(where.Y > -500f && float.IsFinite(where.X + where.Y + where.Z)) {
                    MinionPose(a.Address, out var under);
                    PlaceStandIn(a.Address, under, new Vector3(where.X, where.Y - 1000f, where.Z), 0.01f);
                }
            }
        if(ropes.Count > 0) {
            List<(nint, nint)>? old = null;
            foreach(var (key, rope) in ropes) if((now - rope.SeenAt).TotalSeconds > 2) (old ??= new()).Add(key);
            if(old != null) foreach(var key in old) ropes.Remove(key);
        }
    }

    // How each type's 16 bones hang together (the models are made to match: make_leash's leashtypes.py). Each bone points
    // at its Next; Runs are the stretches turned on from one to the next (no twisting flips); Pinned ends are put where
    // they go (the throat, the plug, nipples, wrists - and 15, the handle, in the fist).
    private sealed class LeashTopology {
        public int[] Next = new int[LeashBones];
        public bool[] Pinned = new bool[LeashBones];
        public int[][] Runs = Array.Empty<int[]>();
        public (int A, int B)[] Edges = Array.Empty<(int, int)>();
        public bool Simple;                 // (one straight chain: pulled tight, it's laid out straight)
        public int Tail;                    // (where its one chain to the handle starts: from there on, links can be taken up into the hand)
        public int[] Ends = Array.Empty<int>();
        public bool[] NoBody = new bool[LeashBones];   // (kept off the body: not these, by the ends on it)
    }

    private static LeashTopology MakeTopology(string type) {
        var t = new LeashTopology();
        var edges = new List<(int, int)>();
        void Chain(int from, int to) { for(var i = from; i < to; i++) { t.Next[i] = i + 1; edges.Add((i, i + 1)); } }
        switch(type) {
            case "nipple":
                Chain(0, 2); t.Next[2] = 6; edges.Add((2, 6));
                Chain(3, 5); t.Next[5] = 6; edges.Add((5, 6));
                Chain(6, 15);
                t.Pinned[0] = t.Pinned[3] = true;
                t.Runs = new[] { new[] { 0, 1, 2 }, new[] { 3, 4, 5 }, Enumerable.Range(6, 9).ToArray() };
                t.Tail = 6;
                t.Ends = new[] { 0, 3 };
                for(var i = 0; i <= 7; i++) t.NoBody[i] = true;
                break;
            case "cuffs":
                t.Next[0] = t.Next[1] = 2;
                Chain(2, 15);
                t.Pinned[0] = t.Pinned[1] = t.Pinned[2] = true;
                t.Runs = new[] { Enumerable.Range(2, 13).ToArray() };
                t.Tail = 2;
                t.Ends = new[] { 0, 1, 2 };
                for(var i = 0; i <= 4; i++) t.NoBody[i] = true;
                break;
            default:
                Chain(0, 15);
                t.Pinned[0] = true;
                t.Runs = new[] { Enumerable.Range(0, 15).ToArray() };
                t.Ends = new[] { 0 };
                t.Simple = type is not ("plug" or "cockring");
                if(type is "plug" or "cockring") {
                    // (the plug: bone 0 all of it, in along its own way - its eye at bone 1, held there too: the chain
                    // hangs from the eye, never pulled off it)
                    t.Pinned[1] = true;
                    t.Tail = 1;
                    t.Ends = new[] { 0, 1 };
                    for(var i = 0; i <= 3; i++) t.NoBody[i] = true;
                }
                break;
        }
        t.Pinned[LeashBones - 1] = true;
        t.Edges = edges.ToArray();
        return t;
    }

    private readonly Dictionary<string, LeashTopology> topologies = new();
    private LeashTopology TopologyOf(string type) {
        if(!topologies.TryGetValue(type, out var t)) topologies[type] = t = MakeTopology(type);
        return t;
    }

    /// <summary>The types that are metal links (their sounds: a chain's) - not leather, not a cord.</summary>
    private static bool Chainy(string type) => type is not ("leather" or "retract");

    private unsafe void PoseLeash(LeashRope rope, nint holder, int side, nint leashed, nint minion, int slot = 0) {
        var pose = MinionPose(minion, out var skeleton);
        // (not skipped when the pose is out of sync: a skipped frame drew the leash as modelled, at the minion - gone)
        if(pose == null || skeleton == null) return;
        if(rope.Skeleton != (nint)pose->Skeleton) {
            rope.Skeleton = (nint)pose->Skeleton;
            for(var i = 0; i < LeashBones; i++) rope.Index[i] = LeashBone(pose, $"j_leash_{i:00}");
        }
        foreach(var index in rope.Index) if(index < 0) return;
        var type = TypePart(LeashSkinOf(holder, leashed));
        var topo = TopologyOf(type);
        if(rope.Type != type) { rope.Type = type; rope.Started = false; }
        if(!FistPoint(holder, side, out var grip, out var strapWay)) return;
        // the ends: where each goes - and the way each faces ("up" for its bone), and for some their own way to point
        var endAt = new Vector3[LeashBones];
        var endFacing = new Vector3[LeashBones];
        var endTurn = new Quaternion?[LeashBones];
        var collarFacing = Vector3.UnitZ;
        Vector3 collar;
        if(leashed == 0) {
            // (carried: every end in the other fist)
            if(!FistPoint(holder, 1 - side, out collar, out _)) return;
            collarFacing = Vector3.Transform(Vector3.UnitZ, Quaternion.CreateFromAxisAngle(Vector3.UnitY, ((GameObjectStruct*)holder)->Rotation));
            foreach(var e in topo.Ends) { endAt[e] = collar; endFacing[e] = collarFacing; }
        } else if(type == "plug") {
            if(!PlugPoint(leashed, out collar, out var outWay, out var leftWay)) return;
            collarFacing = outWay;
            endAt[0] = collar;
            endFacing[0] = outWay;
            endTurn[0] = Basis(leftWay, Vector3.Cross(outWay, leftWay), outWay);   // (the plug along its own way in: its bone's z, out)
        } else if(type == "cockring") {
            // the ring round the shaft, its eye on the side the chain hangs from (down, off the shaft)
            if(!ShaftRing(leashed, out collar, out var ringShaft, TuneFor(holder))) return;
            var ringRim = SafeNormal(-Vector3.UnitY - ringShaft * Vector3.Dot(-Vector3.UnitY, ringShaft), SafeNormal(Vector3.Cross(ringShaft, Vector3.UnitY), Vector3.UnitX));
            var ringAcross = SafeNormal(Vector3.Cross(ringShaft, ringRim), Vector3.UnitX);
            collarFacing = ringRim;
            endAt[0] = collar;
            endFacing[0] = ringRim;
            endTurn[0] = Basis(ringAcross, Vector3.Cross(ringRim, ringAcross), ringRim);   // (its z the way to the eye, its y along the shaft)
        } else if(type == "nipple") {
            if(!NippleEnd(holder, leashed, 0, out var left, out var leftOut) || !NippleEnd(holder, leashed, 1, out var right, out var rightOut)) return;
            endAt[0] = left; endFacing[0] = leftOut;
            endAt[3] = right; endFacing[3] = rightOut;
            collar = (left + right) / 2;
            collarFacing = SafeNormal(leftOut + rightOut, Vector3.UnitZ);
        } else if(type == "cuffs") {
            if(!WristPoint(leashed, 0, out var left, out var leftAlong) || !WristPoint(leashed, 1, out var right, out var rightAlong)) return;
            var across = SafeNormal(right - left, Vector3.UnitX);
            Quaternion Cuff(Vector3 along) {
                var x = SafeNormal(across - along * Vector3.Dot(across, along), Vector3.UnitX);
                return Basis(x, Vector3.Cross(along, x), along);
            }
            endAt[0] = left; endTurn[0] = Cuff(leftAlong);
            endAt[1] = right; endTurn[1] = Cuff(rightAlong);
            collar = endAt[2] = (left + right) / 2;
            collarFacing = endFacing[2] = SafeNormal(Vector3.Cross(across, Vector3.UnitY), Vector3.UnitZ);
        } else {
            // (clipped to the crotch - the chastity cage: there; else the throat)
            var leashedLine = LeashLineFor(holder, leashed);
            if(leashedLine is { MinionRest: { } minionSpot }) { if(!MinionSpotNow(leashed, minionSpot, out collar, out collarFacing, TuneFor(holder))) return; }   // (a minion: its spot)
            // (a spot of its own on their skin: there - if their skin's read; else where it'd be without one)
            else if(leashedLine is { SpotRest: { } ownSpot } && LeashSpotNow(leashed, ownSpot, leashedLine.SpotOut, out collar, out collarFacing)) { }
            else if(leashedLine is { Crotch: true }) { if(!CrotchPoint(leashed, out collar, out collarFacing, TuneFor(holder))) return; }
            else if(!CollarPoint(leashed, out collar, out collarFacing, rope, grip)) return;
            endAt[0] = collar;
            endFacing[0] = collarFacing;
        }
        // (several in one hand: each handle a little further along the fist, so the loops don't sit inside each other)
        if(slot > 0) grip += strapWay * (slot * 0.018f * (side == 0 ? -1 : 1));
        var dt = Math.Clamp(lastDt, 0.001f, 1f / 30);
        var at = rope.At;
        var was = rope.Was;
        var last = LeashBones - 1;
        // the handle hangs from the fist toward the chain (and a little up into the hand)
        var toChain = rope.Started ? at[last - 1] - grip : collar - grip;
        var handleZ = SafeNormal(-SafeNormal(toChain, -Vector3.UnitY) + Vector3.UnitY * 0.5f, Vector3.UnitY);
        var handleX = SafeNormal(strapWay - handleZ * Vector3.Dot(strapWay, handleZ), SafeNormal(Vector3.Cross(Vector3.UnitY, handleZ), Vector3.UnitX));
        if(config.LeashHandleTwist != 0) handleX = Vector3.Transform(handleX, Quaternion.CreateFromAxisAngle(handleZ, config.LeashHandleTwist * MathF.PI / 180));
        // (the fist's across is mirrored between the hands: a reel turned round in the right one - its case and brake
        // button on the thumb's side in both)
        if(type == "retract" && side == 1) handleX = -handleX;
        var handleTurn = Basis(handleX, Vector3.Cross(handleZ, handleX), handleZ);
        // (the chain sized to the one on it - or, carried, to you; the handle to the hand holding it)
        var holderTune = TuneFor(holder);   // (theirs, for a pair's leash - drawn as on their screen)
        // (and the holder's own "chain scale" on top of that: the links bigger / smaller - not the handle)
        var chainScale = Client.IsGPosing || (SelfActor() is { } meScaling && meScaling.Address == holder) ? config.LeashChainScale
            : RemoteFor(holder) is { } scaler && float.IsFinite(scaler.LeashChainScale) ? scaler.LeashChainScale : 1f;
        var size = Math.Clamp(holderTune.Size * LeashBodyScale(leashed != 0 ? leashed : holder) * Math.Clamp(chainScale, 0.5f, 2f), 0.1f, 8f);
        var handSize = Math.Clamp(holderTune.Size * LeashBodyScale(holder), 0.2f, 4f);
        var link = LeashLink * size;
        var ringSize = Math.Clamp(holderTune.RingSize, 0.3f, 3f);
        if(type == "cockring" && leashed != 0) {
            // the ring's bone: its middle on the shaft (bone 0's head that far back from its eye, as modelled, sized)
            var rimWay = Vector3.Transform(Vector3.UnitZ, endTurn[0] ?? Quaternion.Identity);
            var eye = endAt[0] + rimWay * (RingEyeOut * size * ringSize);
            endAt[1] = eye; endFacing[1] = endFacing[0];
            endAt[0] = eye - rimWay * (link * ringSize);
        }
        if((type == "plug" || type == "cockring") && leashed == 0) {
            // carried: held upright in the other fist by its neck - the bulb (the ring) up out of the top of the fist, its
            // eye under the fist and the chain hanging from it (bone 0's z: down)
            var down = -Vector3.UnitY;
            var across = SafeNormal(Vector3.Cross(collarFacing, down), Vector3.UnitX);
            var eyeAt = collar + down * ((type == "plug" ? 0.026f : 0.012f) * size);
            endAt[1] = eyeAt; endFacing[1] = collarFacing;
            endAt[0] = eyeAt - down * link;
            endTurn[0] = Basis(across, Vector3.Cross(down, across), down);
        } else if(type == "plug") {
            // the plug's bone from deep in to its eye (the flange where the plug point is, the eye just past it)
            var way = endTurn[0] is { } plugTurn ? Vector3.Transform(Vector3.UnitZ, plugTurn) : SafeNormal(collarFacing, Vector3.UnitZ);
            var eye = endAt[0] + way * (PlugEyeOut * size);
            endAt[1] = eye; endFacing[1] = endFacing[0];
            endAt[0] = eye - way * link;
            if(endTurn[0] == null) endTurn[0] = Basis(SafeNormal(Vector3.Cross(Vector3.UnitY, way), Vector3.UnitX), Vector3.Cross(way, SafeNormal(Vector3.Cross(Vector3.UnitY, way), Vector3.UnitX)), way);
        }
        // (the reel case isn't a loop: its own size, not the loop's shorter / wider)
        var loopHandle = type != "retract";
        var handleLong = loopHandle ? Math.Clamp(config.LeashHandleLength, 0.3f, 1.5f) : 1f;
        var reel = Math.Clamp(config.LeashReelSize, 0.3f, 3f);
        var ring = grip - handleZ * (loopHandle ? LeashGrip * handleLong : LeashReelGrip * reel) * handSize;
        var span = Vector3.Distance(collar, ring);
        // a reel: the cord as long as it needs to be (up to as far as it goes) - nearly straight, never a heap of slack
        if(type == "retract") link = Math.Clamp(span / last * 1.03f, 0.015f * size, Math.Max(config.LeashRetractMax, 0.5f) / last);
        endAt[last] = ring;
        // free mode: the chain shortened - its hand end taken up into the holder's hand, what's left of it hanging free
        // from the handle
        var pinned = topo.Pinned;
        var free = last;   // (how many links hang free)
        var freeEnd = ring;
        {
            // (GPose: nobody walks anywhere - as short as free mode's)
            var holderFree = Client.IsGPosing || (SelfActor() is { } meHolding && meHolding.Address == holder ? LeashFree : RemoteFor(holder) is { LeashMode: 2 });
            var wound = 0;
            // (every type but the reel, which winds itself in: from the handle back along its one chain - two links of
            // that always left, past where it forks or meets what it's clipped to)
            // (every mode: free - as short as 10%; walking them - no shorter than the 30% they walk at)
            if(leashed != 0 && type != "retract" && LeashLineFor(holder, leashed) is { } woundLine)
                wound = Math.Clamp((int)MathF.Round((1 - Math.Clamp(woundLine.Length, holderFree ? 0.1f : 0.3f, 1f)) * (last - 1)), 0, Math.Max(last - topo.Tail - 2, 0));
            if(wound > 0) {
                pinned = (bool[])topo.Pinned.Clone();
                free = last - wound;
                // (taken up into the hand: those links all at the handle's ring, shrunk away to nothing - the chain
                // just comes out of the hand shorter. Wound round the fist they showed as a few stiff straight pieces)
                for(var i = free; i < last; i++) { endAt[i] = ring; pinned[i] = true; }
                freeEnd = endAt[free];
            }
        }
        var freeSpan = Vector3.Distance(collar, freeEnd);
        // (new, or a jump - a teleport, a redraw: laid out straight between the ends)
        var far = !rope.Started || Vector3.Distance(at[last], ring) > 3;
        foreach(var e in topo.Ends) if(Vector3.Distance(at[e], endAt[e]) > 3) far = true;
        if(far) {
            for(var i = 0; i < LeashBones; i++) {
                var steps = 0;
                for(var k = i; k != last && steps < LeashBones; k = topo.Next[k]) steps++;
                var f = 1 - steps / (float)last;
                at[i] = was[i] = Vector3.Lerp(collar, ring, f) - Vector3.UnitY * 0.05f * MathF.Sin(MathF.PI * f);
            }
            rope.Started = true;
        }
        for(var i = 0; i < LeashBones; i++) if(pinned[i]) at[i] = was[i] = endAt[i];
        var floor = (leashed != 0 ? MathF.Min(((GameObjectStruct*)holder)->Position.Y, ((GameObjectStruct*)leashed)->Position.Y) : ((GameObjectStruct*)holder)->Position.Y) + 0.006f;
        // (the real ground under the chain - stairs, ramps: looked up on the UI thread along the line between its ends)
        if(!ropeGrounds.TryGetValue((holder, leashed), out var ground)) ropeGrounds[(holder, leashed)] = ground = new RopeGround();
        ground.A = collar;
        ground.B = ring;
        ground.SeenAt = DateTime.UtcNow;
        var samples = ground.Samples;
        // the minion kept between the two: the game culls it by where it stands - wandered off (or off screen while
        // the leash isn't), the whole leash vanished with it
        if(IsStandIn(minion)) {
            // (the plugin's own: held up in the middle of the leash and made big - the game culls it by where it stands and
            // how big its model is. Pinned on the floor (and minion-sized), looking at the hand or the neck from close up
            // the leash vanished. Its bones are posed against its size, so it's drawn the same)
            var middle = (collar + grip) / 2;
            var reachOfIt = Vector3.Distance(collar, grip);
            PlaceStandIn(minion, skeleton, middle, Math.Clamp(1 + reachOfIt * 1.5f, 2f, 25f));
        } else PinMinion(minion, new Vector3((collar.X + grip.X) / 2, floor - 0.006f, (collar.Z + grip.Z) / 2));
        // the leashed one's body: the chain kept off it (a round shape from the chest down to the hips)
        Vector3 chestAt = default, hipAt = default;
        var bodyScale = 1f;
        var body = leashed != 0 && TorsoLine(leashed, out chestAt, out hipAt, out bodyScale);
        // (how far off it: the holder's own setting - a pair's leash drawn as on their screen)
        var keepsOff = Client.IsGPosing || (SelfActor() is { } meKeeping && meKeeping.Address == holder) ? config.LeashClearance
            : RemoteFor(holder) is { } keeper && float.IsFinite(keeper.LeashClearance) ? keeper.LeashClearance : config.LeashClearance;
        var clearance = keepsOff * bodyScale;
        for(var i = 0; i < LeashBones; i++) rope.Before[i] = at[i];
        if(topo.Simple && freeSpan >= link * free * 0.999f) {
            // pulled tight (or further than it reaches): straight, the links spread evenly
            for(var i = 1; i < free; i++) { at[i] = Vector3.Lerp(collar, freeEnd, i / (float)free); was[i] = at[i]; }
        } else {
            var gravity = new Vector3(0, -9.8f * dt * dt, 0);
            for(var i = 0; i < LeashBones; i++) {
                if(pinned[i]) continue;
                var moved = (at[i] - was[i]) * 0.97f;
                was[i] = at[i];
                at[i] += moved + gravity;
            }
            // (the last few rounds: the links' lengths only - a link pushed off the body further than it reaches came
            // apart from the one before it: the chain off its clip. Held together comes first; kept off, as far as that allows)
            for(var round = 0; round < 30; round++) {
                foreach(var (a, b) in topo.Edges) {
                    var d = at[b] - at[a];
                    var length = d.Length();
                    if(length < 1e-6f) continue;
                    var fix = d * ((length - link) / length);
                    bool pa = pinned[a], pb = pinned[b];
                    if(pa && pb) continue;
                    if(pa) at[b] -= fix;
                    else if(pb) at[a] += fix;
                    else { at[a] += fix * 0.5f; at[b] -= fix * 0.5f; }
                }
                for(var i = 0; i < LeashBones; i++) {
                    if(pinned[i]) continue;
                    var under = samples != null ? GroundAlong(ground, samples, at[i]) + 0.006f : floor;
                    if(at[i].Y < under) at[i].Y = under;
                    if(body && round < 24 && !topo.NoBody[i]) at[i] = OutOfBody(at[i], chestAt, hipAt, clearance, collarFacing);
                }
            }
        }
        // the sounds: links jingling as the chain moves, a snap as it's pulled tight (a chain's - not leather, not a cord)
        {
            var moved = 0f;
            for(var i = 0; i < last; i++) moved += Vector3.Distance(at[i], rope.Before[i]);
            var speed = moved / last / dt;
            rope.Motion += (Math.Clamp(speed, 0, 5) - rope.Motion) * (1 - MathF.Exp(-dt * 6));
            var nowSeconds = clock.Elapsed.TotalSeconds;
            var tight = freeSpan >= link * free * 0.97f;
            var middle = at[LeashBones / 2];
            if(Chainy(type)) {
                if(tight && !rope.WasTight && nowSeconds - rope.TautAt > 1.2) { rope.TautAt = nowSeconds; PlaySoundOf("chain_taut", 2, middle, 0.8f); }
                if(rope.Motion > 0.25f && nowSeconds >= rope.NextJingle) {
                    rope.NextJingle = nowSeconds + 0.3 + random.NextDouble() * 0.35;
                    PlaySoundOf("chain_soft", 5, middle, Math.Clamp(rope.Motion / 1.5f, 0.25f, 0.8f));
                }
            }
            rope.WasTight = tight;
        }
        // the bones: each run's links from their heads toward the next (turned on from the one before - no twisting
        // flips); a run's first turned by its end's facing (or the end's own turn: the plug, the cuffs)
        var root = skeleton->Transform;
        var rootAt = (Vector3)root.Position;
        Quaternion rootTurn = root.Rotation;
        var rootScale = MathF.Max(root.Scale.Y, 0.01f);
        var toModel = Quaternion.Inverse(rootTurn);
        var turns = new Quaternion[LeashBones];
        var done = new bool[LeashBones];
        foreach(var run in topo.Runs) {
            Quaternion turn = default;
            var dir = Vector3.UnitZ;
            for(var n = 0; n < run.Length; n++) {
                var i = run[n];
                var next = SafeNormal(at[topo.Next[i]] - at[i], n == 0 ? -endFacing[i] : dir);
                if(n == 0) {
                    if(endTurn[i] is { } own) { turn = own; next = Vector3.Transform(Vector3.UnitZ, own); }
                    else {
                        var facing = endFacing[i] == Vector3.Zero ? collarFacing : endFacing[i];
                        var side0 = SafeNormal(Vector3.Cross(facing, next), SafeNormal(Vector3.Cross(Vector3.UnitY, next), Vector3.UnitX));
                        turn = Basis(side0, Vector3.Cross(next, side0), next);
                    }
                } else turn = Quaternion.Normalize(FromTo(dir, next) * turn);
                dir = next;
                turns[i] = turn;
                done[i] = true;
            }
        }
        for(var i = 0; i < last; i++) if(!done[i]) turns[i] = endTurn[i] ?? Quaternion.Identity;
        turns[last] = handleTurn;
        for(var i = 0; i < LeashBones; i++) {
            var bone = BoneAt(pose, rope.Index[i], hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) continue;
            var t = Vector3.Transform(at[i] - rootAt, toModel) / rootScale;
            var q = Quaternion.Normalize(toModel * turns[i]);
            var k = (i == last ? handSize : size) / rootScale;   // (real size - times the size setting - however big the minion's drawn)
            var thick = i == last ? k : k * Math.Clamp(config.LeashThickness, 0.2f, 4f);   // (the chain's links: thicker / thinner)
            bone->Translation.X = t.X; bone->Translation.Y = t.Y; bone->Translation.Z = t.Z; bone->Translation.W = 1;
            bone->Rotation.X = q.X; bone->Rotation.Y = q.Y; bone->Rotation.Z = q.Z; bone->Rotation.W = q.W;
            if(i == last) {
                // the hand loop: shorter and wider than modelled (a hand fits in it), the strap thicker across
                if(loopHandle) {
                    bone->Scale.X = k * Math.Clamp(config.LeashHandleWidth, 0.5f, 3f);
                    bone->Scale.Y = k * Math.Clamp(config.LeashHandleThick, 0.5f, 6f);
                    bone->Scale.Z = k * handleLong;
                } else { bone->Scale.X = bone->Scale.Y = bone->Scale.Z = k * reel; }   // (the reel: its own size, round the grip)
            } else {
                // (taken up into the hand: not there to see)
                if(i >= free) { bone->Scale.X = bone->Scale.Y = bone->Scale.Z = 0.0001f; bone->Scale.W = 1; continue; }
                bone->Scale.X = thick; bone->Scale.Y = thick;
                if(i == 0 && type == "cockring" && leashed != 0) { bone->Scale.X = bone->Scale.Y = bone->Scale.Z = k * ringSize; bone->Scale.W = 1; continue; }   // (the ring: its own size)
                // (a reel's cord stretched to its links' length now)
                bone->Scale.Z = type == "retract" ? link / LeashLink / rootScale : k;
            }
            bone->Scale.W = 1;
        }
    }

    // ---- handcuffs: the cuffed one's arms - wrists together behind the back (or in front), eased in and out
    private sealed class CuffState { public float Weight; public bool Front, Seen; }
    private readonly Dictionary<nint, CuffState> cuffs = new();

    private void WantCuffs(nint who, bool front) {
        if(!cuffs.TryGetValue(who, out var state)) cuffs[who] = state = new CuffState();
        state.Front = front;
        state.Seen = true;
    }

    private void UpdateCuffs() {
        List<nint>? gone = null;
        foreach(var (who, state) in cuffs) {
            var was = state.Weight;
            state.Weight = Math.Clamp(state.Weight + (state.Seen ? lastDt : -lastDt) / 0.5f, 0, 1);
            var done = state.Weight <= 0;
            if(ObjectAlive(who) && (state.Weight > 0 || was > 0)) CuffArms(who, SmoothStep(state.Weight), state.Front, done);
            if(done && !state.Seen) (gone ??= new()).Add(who);
            state.Seen = false;
        }
        if(gone != null) foreach(var who in gone) cuffs.Remove(who);
    }

    /// <summary>The arms: both wrists brought together (a cuff's width apart) at the small of the back, or in front of
    /// the hips - the elbows out - blended with the animation by <paramref name="weight"/>.</summary>
    private unsafe void CuffArms(nint actor, float weight, bool front, bool done) {
        var pose = Pose(actor, out _);
        if(pose == null || pose->ModelInSync == 0) return;
        var body = HandBody(actor);
        var touched = new HashSet<int>();
        var starts = new Dictionary<int, hkQsTransformf>();
        var uppers = new int[2];
        for(var side = 0; side < 2; side++) {
            uppers[side] = BoneIndex(body, pose, $"j_ude_a_{SideName[side]}");
            if(uppers[side] < 0) return;
            foreach(var index in Subtree(body, pose, uppers[side])) {
                var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
                if(bone == null) continue;
                var start = StartOf(body, index, *bone);
                *bone = start;
                starts[index] = start;
            }
        }
        if(done) {
            foreach(var index in starts.Keys) body.Last.Remove(index);
            return;
        }
        if(!Read(pose, BoneIndex(body, pose, "j_kosi"), out var hips, out _) || !Read(pose, BoneIndex(body, pose, "j_kubi"), out var neck, out _)) return;
        var scale = Math.Clamp(Vector3.Distance(hips, neck) / 0.55f, 0.4f, 2f);
        var centre = front ? hips + new Vector3(0, config.LeashCuffFrontUp, config.LeashCuffFrontOut) * scale
                           : hips + new Vector3(0, config.LeashCuffBackUp, -config.LeashCuffBackOut) * scale;
        for(var side = 0; side < 2; side++) {
            var s = SideName[side];
            var outward = side == 0 ? 1f : -1f;   // (model +X: their left)
            int fore = BoneIndex(body, pose, $"j_ude_b_{s}"), hand = BoneIndex(body, pose, $"j_te_{s}");
            if(fore < 0 || hand < 0) continue;
            var goal = centre + new Vector3(outward * 0.07f * scale, 0, 0);
            var pole = front ? new Vector3(outward, -0.4f, -0.3f) : new Vector3(outward, -0.2f, -0.8f);
            ReachArm(body, pose, uppers[side], fore, hand, goal, pole, touched);
        }
        foreach(var (index, start) in starts) {
            var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) continue;
            if(weight < 0.999f && touched.Contains(index)) *bone = Blend(start, *bone, weight);
            if(touched.Contains(index)) body.Last[index] = new Written { Valid = true, Base = start, Result = *bone };
            else body.Last.Remove(index);
        }
    }

    /// <summary>Where the clip hand reaches to put a leash of this type on (world): the throat; the breasts, between the
    /// nipples; the plug's place; their wrists (behind their back, held out).</summary>
    private bool ClipSpot(nint actor, string type, out Vector3 point) {
        point = default;
        if(crotchPicked == actor && CrotchPoint(actor, out point, out _)) return true;
        if(minionPicked is { } onMinion && onMinion.Actor == actor && MinionSpotNow(actor, onMinion.Spot, out point, out _)) return true;
        switch(type) {
            case "cockring":
                if(!ShaftRing(actor, out point, out _)) break;
                return true;
            case "nipple":
                // (the spot picked for the clamps - or the tips)
                if(nipplePicked is { } picked && picked.Actor == actor && NippleSpotNow(actor, picked.Spot, 0, out var pl, out _) &&
                   NippleSpotNow(actor, picked.Spot, 1, out var pr, out _)) { point = (pl + pr) / 2; return true; }
                if(!NipplePoint(actor, 0, out var l, out _) || !NipplePoint(actor, 1, out var r, out _)) break;
                point = (l + r) / 2;
                return true;
            case "plug":
                if(!PlugPoint(actor, out point, out _, out _)) break;
                return true;
            case "cuffs":
                if(!WristPoint(actor, 0, out var lw, out _) || !WristPoint(actor, 1, out var rw, out _)) break;
                point = (lw + rw) / 2;
                return true;
        }
        return CollarPoint(actor, out point, out _);
    }

    private nint crotchPicked;   // (clipping a throat leash on: clicked on their crotch - it goes there)

    /// <summary>The body's front (model space: out of the belly), its up, and the point between the hips' tops.</summary>
    private unsafe bool HipFrame(nint actor, hkaPose* pose, out Vector3 between, out Vector3 front, out Vector3 up) {
        between = front = up = default;
        var body = HandBody(actor);
        if(!Read(pose, BoneIndex(body, pose, "j_asi_a_l"), out var l, out _) || !Read(pose, BoneIndex(body, pose, "j_asi_a_r"), out var r, out _) ||
           !Read(pose, BoneIndex(body, pose, "j_kosi"), out var hips, out _)) return false;
        var left = SafeNormal(l - r, Vector3.UnitX);
        up = SafeNormal(hips - (l + r) / 2, Vector3.UnitY);
        front = SafeNormal(Vector3.Cross(up, left), Vector3.UnitZ);   // (model: up x left = front)
        if(Vector3.Dot(front, Vector3.UnitZ) < 0) front = -front;
        between = (l + r) / 2;
        return true;
    }

    /// <summary>A chain (penis bones) as it shows: from its first bone to its last (false: not there, or folded away to
    /// nothing - the other one shows).</summary>
    private unsafe bool ShowingChain(nint actor, hkaPose* pose, string[] bones, out Vector3 start, out Vector3 end) {
        start = end = default;
        var body = HandBody(actor);
        if(!Read(pose, BoneIndex(body, pose, bones[0]), out start, out _)) return false;
        var found = false;
        for(var i = bones.Length - 1; i > 0 && !found; i--) found = Read(pose, BoneIndex(body, pose, bones[i]), out end, out _);
        return found && Vector3.Distance(start, end) > 0.015f;
    }

    private static readonly string[] ErectBones = { "iv_ochinko_a", "iv_ochinko_b", "iv_ochinko_c", "iv_ochinko_d", "iv_ochinko_e", "iv_ochinko_f" };
    private static readonly string[] FlaccidBones = { "iv_funyachin_phy_a", "iv_funyachin_phy_b", "iv_funyachin_phy_c", "iv_funyachin_phy_d" };

    /// <summary>The crotch, for a leash clipped there (world) - the chastity cage: the flaccid penis's base (its bone)
    /// if it has one, else between the hips - out in front by / down by the settings; and the way out (front).</summary>
    private unsafe bool CrotchPoint(nint actor, out Vector3 point, out Vector3 outWay, LeashTune? tuned = null) {
        var tune = tuned ?? MyTune;
        point = outWay = default;
        var pose = Pose(actor, out _);
        if(pose == null || !Root(actor, out var rootAt, out var rootTurn, out var rootScale) || !HipFrame(actor, pose, out var between, out var front, out var up)) return false;
        var body = HandBody(actor);
        var at = Read(pose, BoneIndex(body, pose, FlaccidBones[0]), out var base0, out _) ? base0 : between - up * 0.04f;
        var local = at + front * tune.CrotchOut - up * tune.CrotchDown;
        point = rootAt + Vector3.Transform(local * rootScale, rootTurn);
        outWay = Vector3.Normalize(Vector3.Transform(front, rootTurn));
        return float.IsFinite(point.X);
    }

    /// <summary>Where the penis ring goes (world) - on the erect shaft, a little way along from its base (or the flaccid
    /// one, or the crotch) - and the way along the shaft there.</summary>
    private unsafe bool ShaftRing(nint actor, out Vector3 point, out Vector3 shaft, LeashTune? tuned = null) {
        var tune = tuned ?? MyTune;
        point = shaft = default;
        var pose = Pose(actor, out _);
        if(pose == null || !Root(actor, out var rootAt, out var rootTurn, out var rootScale)) return false;
        Vector3 local, way;
        if(ShowingChain(actor, pose, ErectBones, out var a, out var b) || ShowingChain(actor, pose, FlaccidBones, out a, out b)) {
            way = Vector3.Normalize(b - a);
            local = a + (b - a) * Math.Clamp(tune.RingAlong, 0f, 1f);
        } else {
            if(!HipFrame(actor, pose, out var between, out var front, out var up)) return false;
            way = SafeNormal(front - up, Vector3.UnitZ);
            local = between - up * 0.04f + front * tune.CrotchOut;
        }
        point = rootAt + Vector3.Transform(local * rootScale, rootTurn);
        shaft = Vector3.Normalize(Vector3.Transform(way, rootTurn));
        return float.IsFinite(point.X);
    }

    /// <summary>Where the plug sits (world), the way out of the body there, and the body's left.</summary>
    private unsafe bool PlugPoint(nint actor, out Vector3 point, out Vector3 outWay, out Vector3 leftWay) {
        point = outWay = leftWay = default;
        var pose = Pose(actor, out _);
        if(pose == null || !Root(actor, out var rootAt, out var rootTurn, out var rootScale)) return false;
        var body = HandBody(actor);
        if(!Read(pose, BoneIndex(body, pose, "j_asi_a_l"), out var l, out _) || !Read(pose, BoneIndex(body, pose, "j_asi_a_r"), out var r, out _) ||
           !Read(pose, BoneIndex(body, pose, "j_kosi"), out var hips, out _)) return false;
        var left = SafeNormal(l - r, Vector3.UnitX);
        var up = SafeNormal(hips - (l + r) / 2, Vector3.UnitY);
        var back = SafeNormal(Vector3.Cross(left, up), -Vector3.UnitZ);   // (model: left x up = back)
        if(Vector3.Dot(back, -Vector3.UnitZ) < 0) back = -back;
        var local = (l + r) / 2 + back * config.LeashPlugBack - up * config.LeashPlugDown;
        var inWay = SafeNormal(-back + up * config.LeashPlugTilt, Vector3.UnitZ);
        point = rootAt + Vector3.Transform(local * rootScale, rootTurn);
        outWay = Vector3.Normalize(Vector3.Transform(-inWay, rootTurn));
        leftWay = Vector3.Normalize(Vector3.Transform(left, rootTurn));
        return float.IsFinite(point.X);
    }

    /// <summary>A nipple (world: 0 left, 1 right) - the breast's tip bone if there is one, a little out on from it - and
    /// the way out there.</summary>
    private unsafe bool NipplePoint(nint actor, int side, out Vector3 point, out Vector3 outWay) {
        point = outWay = default;
        var pose = Pose(actor, out _);
        if(pose == null || !Root(actor, out var rootAt, out var rootTurn, out var rootScale)) return false;
        var body = HandBody(actor);
        var s = SideName[side];
        if(!Read(pose, BoneIndex(body, pose, $"j_mune_{s}"), out var baseAt, out _)) return false;
        var way = Vector3.UnitZ;
        var tipAt = baseAt;
        if(Read(pose, BoneIndex(body, pose, $"iv_c_mune_{s}"), out var tip, out _)) { tipAt = tip; way = SafeNormal(tip - baseAt, Vector3.UnitZ); }
        if(Vector3.Dot(way, Vector3.UnitZ) < 0.2f) way = SafeNormal(way + Vector3.UnitZ, Vector3.UnitZ);
        var hasTip = tipAt != baseAt;
        var local = tipAt + way * (config.LeashNippleOut + (hasTip ? 0 : 0.06f)) - Vector3.UnitY * config.LeashNippleDown;
        point = rootAt + Vector3.Transform(local * rootScale, rootTurn);
        outWay = Vector3.Normalize(Vector3.Transform(way, rootTurn));
        return float.IsFinite(point.X);
    }

    /// <summary>A wrist (world: 0 left, 1 right) and the way along the forearm to it.</summary>
    private unsafe bool WristPoint(nint actor, int side, out Vector3 point, out Vector3 along) {
        point = along = default;
        var pose = Pose(actor, out _);
        if(pose == null || !Root(actor, out var rootAt, out var rootTurn, out var rootScale)) return false;
        var body = HandBody(actor);
        var s = SideName[side];
        if(!Read(pose, BoneIndex(body, pose, $"j_te_{s}"), out var wrist, out _) || !Read(pose, BoneIndex(body, pose, $"j_ude_b_{s}"), out var elbow, out _)) return false;
        var way = SafeNormal(wrist - elbow, -Vector3.UnitY);
        point = rootAt + Vector3.Transform((wrist - way * 0.01f) * rootScale, rootTurn);
        along = Vector3.Normalize(Vector3.Transform(way, rootTurn));
        return float.IsFinite(point.X);
    }

    /// <summary>Carrying the leash: upper arms down at the sides, forearms straight out in front (elbows at 90), the
    /// hands closed - blended with the animation by <paramref name="weight"/>. <paramref name="done"/>: eased right out -
    /// what was written is forgotten.</summary>
    private unsafe void PoseCarryArms(nint actor, float weight, bool done, bool onlyClipArm = false, nint reachTo = 0, float reach = 0) {
        var pose = Pose(actor, out _);
        if(pose == null || pose->ModelInSync == 0) return;
        var body = HandBody(actor);
        var touched = new HashSet<int>();
        var starts = new Dictionary<int, hkQsTransformf>();
        var uppers = new int[2];
        var clipSide = 1 - LeashHandleSide;
        var sides = onlyClipArm ? 1 : 2;
        for(var k = 0; k < sides; k++) {
            var side = onlyClipArm ? clipSide : k;
            uppers[side] = BoneIndex(body, pose, $"j_ude_a_{SideName[side]}");
            if(uppers[side] < 0) return;
            foreach(var index in Subtree(body, pose, uppers[side])) {
                var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
                if(bone == null) continue;
                var start = StartOf(body, index, *bone);
                *bone = start;
                starts[index] = start;
            }
        }
        if(done) {
            foreach(var index in starts.Keys) body.Last.Remove(index);
            return;
        }
        for(var k = 0; k < sides; k++) {
            var side = onlyClipArm ? clipSide : k;
            var s = SideName[side];
            int upper = uppers[side], fore = BoneIndex(body, pose, $"j_ude_b_{s}"), hand = BoneIndex(body, pose, $"j_te_{s}");
            var outward = side == 0 ? 1f : -1f;   // (model +X: the character's left)
            if(!Read(pose, upper, out var shoulder, out _) || !Read(pose, fore, out var elbow, out _)) continue;
            static float Tan(float degrees) => MathF.Tan(Math.Clamp(degrees, -85f, 85f) * MathF.PI / 180);
            var hand01 = side == LeashHandleSide ? 0 : 1;   // (the settings: [0] the handle hand, [1] the clip hand)
            float At(float[] values, float fallback) => values is { Length: 2 } ? values[hand01] : fallback;
            var upperWay = Vector3.Normalize(new Vector3(outward * Tan(config.CarryUpperOut), -1f, Tan(config.CarryUpperForward)));
            RotateSubtree(body, pose, upper, shoulder, FromTo(elbow - shoulder, upperWay), touched);
            if(!Read(pose, fore, out elbow, out _) || !Read(pose, hand, out var wrist, out _)) continue;
            var foreWay = Vector3.Normalize(new Vector3(-outward * Tan(config.CarryForeIn), Tan(config.CarryForeUp), 1f));   // (straight out: the hands a shoulder width apart)
            RotateSubtree(body, pose, fore, elbow, FromTo(wrist - elbow, foreWay), touched);
            // clipping it on: this hand goes to their throat (stopping just short of it - the clip's in the fist)
            if(side == clipSide && reachTo != 0 && reach > 0 && ClipSpot(reachTo, TypePart(leashCarrySkin), out var throatWorld) &&
               Root(actor, out var rootAt, out var rootTurn, out var rootScale) && Read(pose, upper, out shoulder, out _) && Read(pose, hand, out wrist, out _)) {
                var throat = Vector3.Transform(throatWorld - rootAt, Quaternion.Inverse(rootTurn)) / rootScale;
                var goal = throat - SafeNormal(throat - shoulder, Vector3.UnitZ) * 0.07f;
                ReachArm(body, pose, upper, fore, hand, Vector3.Lerp(wrist, goal, reach), new Vector3(outward * 0.6f, -1f, -0.2f), touched);
                foreWay = Read(pose, fore, out elbow, out _) && Read(pose, hand, out wrist, out _) ? SafeNormal(wrist - elbow, foreWay) : foreWay;
            }
            // the hand: fingers on forward, the palm turned in (toward the other hand) and a little up
            if(PalmNormal(body, pose, side, out var palm, out var fingers, out _) && Read(pose, hand, out wrist, out _)) {
                var wantFingers = Vector3.Normalize(foreWay + new Vector3(-outward * Tan(At(config.CarryWristIn, hand01 == 0 ? -29f : -22f)), Tan(At(config.CarryWristUp, hand01 == 0 ? -53f : 0f)), 0));
                // (the palm: facing the other hand, turned up by the roll - about the way the fingers point)
                var roll = At(config.CarryPalmRoll, hand01 == 0 ? 77f : -16f) * MathF.PI / 180;
                var inward = new Vector3(-outward, 0, 0);
                var inwardFlat = SafeNormal(inward - wantFingers * Vector3.Dot(inward, wantFingers), inward);
                var upFlat = SafeNormal(Vector3.Cross(wantFingers, inwardFlat) * -outward, Vector3.UnitY);
                if(Vector3.Dot(upFlat, Vector3.UnitY) < 0) upFlat = -upFlat;
                var wantPalm = Vector3.Normalize(inwardFlat * MathF.Cos(roll) + upFlat * MathF.Sin(roll));
                RotateSubtree(body, pose, hand, wrist, TurnFrame(fingers, palm, wantFingers, wantPalm), touched);
            }
            LeashGripFingers(body, pose, side, touched);
            if(config.CancelArmChanges && BodyFor(actor).LocalDelta != null) CancelLeashArm(actor, body, pose, side, touched);
        }
        foreach(var (index, start) in starts) {
            var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) continue;
            if(weight < 0.999f && touched.Contains(index)) *bone = Blend(start, *bone, weight);
            if(touched.Contains(index)) body.Last[index] = new Written { Valid = true, Base = start, Result = *bone };
            else body.Last.Remove(index);
        }
    }

    /// <summary>A hand closed tight round a leash's strap: the fist round a handle, the fingers curled on in further
    /// (a strap's much thinner than what that grip was made for).</summary>
    private unsafe void LeashGripFingers(Body body, hkaPose* pose, int side, HashSet<int> touched) {
        GripFingersPose(body, pose, side, touched, 0);
        if(!HandFrame(body, pose, side, out var f, out var n, out _)) return;
        var s = SideName[side];
        // the thumb: each joint bent on toward the palm side (about its own crosswise axis)
        var thumbCurl = config.LeashThumbCurl * MathF.PI / 180;
        if(MathF.Abs(thumbCurl) > 0.001f)
            foreach(var (part, next, share) in new[] { ("j_oya_a", "j_oya_b", 0.45f), ("j_oya_b", "iv_oya_c", 0.55f) }) {
                int index = BoneIndex(body, pose, $"{part}_{s}"), nextIndex = BoneIndex(body, pose, $"{next}_{s}");
                if(index < 0 || !Read(pose, index, out var at, out _)) continue;
                var along = nextIndex >= 0 && Read(pose, nextIndex, out var nextAt, out _) ? SafeNormal(nextAt - at, f) : f;
                var bendAxis = SafeNormal(Vector3.Cross(along, n), Vector3.UnitX);
                RotateSubtree(body, pose, index, at, Quaternion.CreateFromAxisAngle(bendAxis, thumbCurl * share), touched);
            }
        var curl = config.LeashGripCurl * MathF.PI / 180;
        if(MathF.Abs(curl) < 0.001f) return;
        var axis = SafeNormal(Vector3.Cross(f, n), Vector3.UnitX);   // (turning the fingers toward the palm)
        foreach(var finger in new[] { "j_hito", "j_naka", "j_kusu", "j_ko" })
            foreach(var (part, share) in new[] { ("a", 0.4f), ("b", 0.6f) }) {
                var index = BoneIndex(body, pose, $"{finger}_{part}_{s}");
                if(index >= 0 && Read(pose, index, out var at, out _))
                    RotateSubtree(body, pose, index, at, Quaternion.CreateFromAxisAngle(axis, curl * share), touched);
            }
    }

    /// <summary>Customize+ & co's turns on this arm (down to the fingers) undone, so it's drawn just as posed here.</summary>
    private unsafe void CancelLeashArm(nint actor, Body body, hkaPose* pose, int side, HashSet<int> touched) {
        var s = SideName[side];
        int upper = BoneIndex(body, pose, $"j_ude_a_{s}"), hand = BoneIndex(body, pose, $"j_te_{s}");
        if(upper < 0) return;
        // (where the fist is as posed - read now: once Customize+'s turns are undone the bones are set off the other way
        // (it turns them back into place after us), and the handle went where the hand isn't drawn)
        var fist = FistPoint(actor, side, out var fistAt, out var strap);
        if(!CancelAfterUs(BodyFor(actor), body, pose, upper, hand, out _, fingers: false)) return;
        if(fist) leashFistPosed[(actor, side)] = (fistAt, strap);
        foreach(var index in Subtree(body, pose, upper)) touched.Add(index);
        leashCancelled.Add(actor);
    }

    private readonly HashSet<nint> leashCancelled = new();
    private readonly Dictionary<(nint, int), (Vector3 At, Vector3 Strap)> leashFistPosed = new();   // (this frame: fists as posed, before Customize+ was undone)   // (this frame: whose arms had Customize+ undone - measured again next frame)

    private readonly Dictionary<nint, float> frontArmWeight = new();   // (walking them in front: how far the arms are forward, eased)

    /// <summary>Hands holding leash handles: closed in fists - the arms as animated, or swung forward a little (by
    /// <paramref name="forward"/>: walking them in front of you).</summary>
    private unsafe void LeashFists(nint actor, bool left, bool right, float forward = 0, bool done = false, bool grip = true) {
        if(!ObjectAlive(actor)) return;
        var pose = Pose(actor, out _);
        if(pose == null || pose->ModelInSync == 0) return;
        var body = HandBody(actor);
        var touched = new HashSet<int>();
        var starts = new Dictionary<int, hkQsTransformf>();
        // (Customize+'s own turns on the arm / hand undone - as for hands holding hands - else a profile turning the hand
        // swings the fist away from the handle after we've put it there)
        var cancel = !done && config.CancelArmChanges && BodyFor(actor).LocalDelta != null;
        float jerkLeft = left ? YankArmNow(actor, 0) : 0, jerkRight = right ? YankArmNow(actor, 1) : 0;
        var arms = forward > 0 || done || cancel || jerkLeft > 0 || jerkRight > 0;
        if(arms)
            for(var side = 0; side < 2; side++) {
                if(side == 0 ? !left : !right) continue;
                var upper = BoneIndex(body, pose, $"j_ude_a_{SideName[side]}");
                if(upper < 0) continue;
                foreach(var index in Subtree(body, pose, upper)) {
                    var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
                    if(bone == null) continue;
                    var start = StartOf(body, index, *bone);
                    *bone = start;
                    starts[index] = start;
                }
            }
        if(done) {
            // (back as animated: nothing of ours left on the arms)
            foreach(var index in starts.Keys) body.Last.Remove(index);
            arms = false;
            forward = 0;
        }
        for(var side = 0; side < 2; side++) {
            if(side == 0 ? !left : !right) continue;
            var jerk = side == 0 ? jerkLeft : jerkRight;
            if(forward > 0 || jerk > 0) {
                // the arm swung forward at the shoulder, the forearm on up a bit more (turned about the body's side to side);
                // a yank: the arm jerked back, the elbow bending (the hand pulled up and back)
                var s = SideName[side];
                int upper = BoneIndex(body, pose, $"j_ude_a_{s}"), fore = BoneIndex(body, pose, $"j_ude_b_{s}");
                var upperAngle = -config.LeashFrontArm * forward + config.LeashYankArm * jerk;
                var foreAngle = -config.LeashFrontForearm * forward - config.LeashYankArm * 1.4f * jerk;
                if(upper >= 0 && Read(pose, upper, out var shoulder, out _))
                    RotateSubtree(body, pose, upper, shoulder, Quaternion.CreateFromAxisAngle(Vector3.UnitX, upperAngle * MathF.PI / 180), touched);
                if(fore >= 0 && Read(pose, fore, out var elbow, out _))
                    RotateSubtree(body, pose, fore, elbow, Quaternion.CreateFromAxisAngle(Vector3.UnitX, foreAngle * MathF.PI / 180), touched);
            }
            if(grip) LeashGripFingers(body, pose, side, touched);
        }
        if(cancel)
            for(var side = 0; side < 2; side++)
                if(side == 0 ? left : right) CancelLeashArm(actor, body, pose, side, touched);
        if(!arms) return;
        foreach(var (index, start) in starts) {
            var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) continue;
            if(touched.Contains(index)) body.Last[index] = new Written { Valid = true, Base = start, Result = *bone };
            else body.Last.Remove(index);
        }
    }

    /// <summary>Two-bone reach: the upper arm and forearm turned so the wrist gets to <paramref name="goal"/> (as near as
    /// the arm goes), the elbow bending toward <paramref name="pole"/> (model space).</summary>
    private static unsafe void ReachArm(Body body, hkaPose* pose, int upper, int fore, int hand, Vector3 goal, Vector3 pole, HashSet<int> touched) {
        if(!Read(pose, upper, out var shoulder, out _) || !Read(pose, fore, out var elbow, out _) || !Read(pose, hand, out var wrist, out _)) return;
        float a = Vector3.Distance(shoulder, elbow), b = Vector3.Distance(elbow, wrist);
        if(a < 1e-4f || b < 1e-4f) return;
        var toGoal = goal - shoulder;
        var dir = SafeNormal(toGoal, Vector3.UnitZ);
        var d = Math.Clamp(toGoal.Length(), MathF.Abs(a - b) + 1e-3f, a + b - 1e-3f);
        var cos = Math.Clamp((a * a + d * d - b * b) / (2 * a * d), -1f, 1f);
        var sin = MathF.Sqrt(1 - cos * cos);
        var bendWay = SafeNormal(pole - dir * Vector3.Dot(pole, dir), SafeNormal(Vector3.Cross(dir, Vector3.UnitX), -Vector3.UnitY));
        var newElbow = shoulder + dir * a * cos + bendWay * a * sin;
        RotateSubtree(body, pose, upper, shoulder, FromTo(elbow - shoulder, newElbow - shoulder), touched);
        if(!Read(pose, fore, out elbow, out _) || !Read(pose, hand, out wrist, out _)) return;
        RotateSubtree(body, pose, fore, elbow, FromTo(wrist - elbow, shoulder + dir * d - elbow), touched);
    }

    /// <summary>The leashed one's chest and hips (world) - the chain kept round them.</summary>
    private unsafe bool TorsoLine(nint actor, out Vector3 chest, out Vector3 hips, out float scale) {
        chest = hips = default; scale = 1;
        var pose = Pose(actor, out _);
        if(pose == null || !Root(actor, out var rootAt, out var rootTurn, out var rootScale)) return false;
        var body = HandBody(actor);
        if(!Read(pose, BoneIndex(body, pose, "j_sebo_c"), out var c, out _) || !Read(pose, BoneIndex(body, pose, "j_kosi"), out var h, out _)) return false;
        chest = rootAt + Vector3.Transform(c * rootScale, rootTurn);
        hips = rootAt + Vector3.Transform(h * rootScale, rootTurn);
        scale = rootScale.Y;
        return true;
    }

    /// <summary>A point pushed out of the round shape round the line a-b (radius r), if it's inside. Past a (the chest's
    /// end - the neck, the head above it) the shape carries straight on, as far again: there a point's pushed out
    /// sideways, level - not up over a rounded top, which sent a chain clipped at the throat (and its clip) up into the
    /// chin as it was kept further off the chest.</summary>
    private static Vector3 OutOfBody(Vector3 p, Vector3 a, Vector3 b, float r, Vector3 outward) {
        var ab = b - a;
        var t = ab.LengthSquared() > 1e-8f ? Math.Clamp(Vector3.Dot(p - a, ab) / ab.LengthSquared(), -1, 1) : 0;
        var c = a + ab * t;
        var d = p - c;
        var length = d.Length();
        if(length >= r) return p;
        return c + (length > 1e-5f ? d / length : outward) * r;
    }

    /// <summary>One of the plugin's own stand-ins (a leash, a phone) - not a real minion.</summary>
    private bool IsStandIn(nint obj) {
        lock(leashActorsLock) foreach(var a in leashActors.Values) if(a.Address == obj) return true;
        return false;
    }

    /// <summary>A stand-in put where what it draws is, at this size (its culling: where it stands, its model times the
    /// size) - this frame's skeleton placed with it, so its bones are posed against where it is now.</summary>
    private static unsafe void PlaceStandIn(nint obj, Skeleton* skeleton, Vector3 at, float size) {
        var o = (GameObjectStruct*)obj;
        o->Position = at;
        var draw = o->DrawObject;
        if(draw != null) {
            draw->Object.Position = at;
            draw->Object.Scale = new Vector3(size);
        }
        if(skeleton != null) {
            skeleton->Transform.Position = at;
            skeleton->Transform.Scale = new Vector3(size);
        }
    }

    private static unsafe void PinMinion(nint minion, Vector3 at) {
        var obj = (GameObjectStruct*)minion;
        obj->Position = at;
        var draw = obj->DrawObject;
        if(draw != null) draw->Object.Position = at;
    }

    /// <summary>The front of the throat, where a collar's ring would be (world), and the way the body faces.</summary>
    /// <summary>The collar's ring (world) - at the front of the throat; or, with a rope given, slid round the neck toward
    /// <paramref name="pulledTo"/> (walked from behind: the back of the neck - not the chain back through them) - and the
    /// way it faces out.</summary>
    private unsafe bool CollarPoint(nint actor, out Vector3 point, out Vector3 facing, LeashRope? rope = null, Vector3 pulledTo = default) {
        point = facing = default;
        var pose = Pose(actor, out _);
        if(pose == null || !Root(actor, out var rootAt, out var rootTurn, out var rootScale)) return false;
        var body = HandBody(actor);
        if(!Read(pose, BoneIndex(body, pose, "j_kubi"), out var neck, out _)) return false;
        var up = Read(pose, BoneIndex(body, pose, "j_sebo_c"), out var chest, out _) ? SafeNormal(neck - chest, Vector3.UnitY) : Vector3.UnitY;
        var forward = SafeNormal(Vector3.UnitZ - up * up.Z, Vector3.UnitZ);
        var way = forward;
        var radius = config.LeashClipForward;
        if(rope != null && config.LeashRingSlides) {
            // toward the hand pulling, round the neck (flat to it); eased - the ring slides, it doesn't jump
            var toHand = Vector3.Transform(pulledTo - rootAt, Quaternion.Inverse(rootTurn)) / rootScale - neck;
            var wanted = SafeNormal(toHand - up * Vector3.Dot(toHand, up), forward);
            if(rope.RingWay == Vector3.Zero) rope.RingWay = wanted;
            var dt = Math.Clamp(lastDt, 0.001f, 0.1f);
            rope.RingWay = SafeNormal(Vector3.Lerp(rope.RingWay, wanted, 1 - MathF.Exp(-dt * 6)), wanted);
            rope.RingWay = SafeNormal(rope.RingWay - up * Vector3.Dot(rope.RingWay, up), forward);
            way = rope.RingWay;
            // (the neck's wider front to back than it's deep at the front: the back further out)
            var behind = (1 - Vector3.Dot(way, forward)) / 2;
            radius = config.LeashClipForward + (config.LeashClipBack - config.LeashClipForward) * behind;
        }
        var local = neck + way * radius - up * config.LeashClipDown;
        point = rootAt + Vector3.Transform(local * rootScale, rootTurn);
        facing = Vector3.Normalize(Vector3.Transform(way, rootTurn));
        return float.IsFinite(point.X);
    }

    /// <summary>Inside the closed hand (world) and the way the strap runs through it (across the palm).</summary>
    private unsafe bool FistPoint(nint actor, int side, out Vector3 point, out Vector3 strapWay) {
        if(leashFistPosed.TryGetValue((actor, side), out var posed)) { point = posed.At; strapWay = posed.Strap; return true; }
        point = strapWay = default;
        var pose = Pose(actor, out _);
        if(pose == null || !Root(actor, out var rootAt, out var rootTurn, out var rootScale)) return false;
        var body = HandBody(actor);
        if(!PalmNormal(body, pose, side, out var normal, out var fingers, out var palm)) return false;
        var across = Vector3.Normalize(Vector3.Cross(normal, fingers));
        var local = palm + Vector3.Normalize(normal) * config.LeashGripOut + Vector3.Normalize(fingers) * config.LeashGripAlong +
                    across * (config.LeashGripSide * (side == 0 ? -1 : 1));
        point = rootAt + Vector3.Transform(local * rootScale, rootTurn);
        strapWay = SafeNormal(Vector3.Transform(Vector3.Cross(normal, fingers), rootTurn), Vector3.UnitX);
        return float.IsFinite(point.X);
    }

    /// <summary>The turn taking the axes X, Y, Z onto these three (orthonormal) ones.</summary>
    private static Quaternion Basis(Vector3 x, Vector3 y, Vector3 z) {
        var m = new Matrix4x4(x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, 0, 0, 0, 1);
        return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(m));
    }
}
