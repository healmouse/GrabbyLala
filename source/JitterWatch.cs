using System;
using System.Collections.Generic;
using System.Numerics;
using FFXIVClientStructs.Havok.Animation.Rig;

namespace GrabbySlappy;

// (Debug logging on) fingers shaking: each posed character's fingers, against their own hand, watched frame to frame as
// we leave them. Going back and forth (a move one way, then back the other way, over and over) is logged now and then
// with what posed that character this frame - to find which part of the plugin fights which.
public sealed partial class Plugin {
    private sealed class FingerTrack {
        public readonly Vector3[] Last = new Vector3[6], Move = new Vector3[6];
        public readonly bool[] Known = new bool[6];
        public int Frames, Flips, FrozenFrames, FrozenAfterOthers, Cancelled;
        public float Size;
        public string Posed = string.Empty;
    }

    private readonly Dictionary<nint, FingerTrack> fingerTracks = new();
    private DateTime fingerTracksSaidAt = DateTime.UtcNow;
    private static int frozenStartsNow;   // (this frame: bones put back as the game had them, its pose not renewed)
    private static int frozenAfterOthersNow;   // (the same, the bone changed after us last frame - Customize+ & co)

    // ---- (debug logging on) legs shaking, carrying or carried: the knees and ankles against the hips, frame to frame
    private sealed class LegTrack {
        public readonly Vector3[] Last = new Vector3[4], Move = new Vector3[4];
        public readonly bool[] Known = new bool[4];
        public int Frames, Flips, Frozen, Walking;
        public float Size;
        public string Posed = string.Empty;
        public Vector3 At;
    }

    private readonly Dictionary<nint, LegTrack> legTracks = new();
    private DateTime legTracksSaidAt = DateTime.UtcNow;
    private static readonly string[] WatchedLegs = { "j_asi_b_l", "j_asi_d_l", "j_asi_b_r", "j_asi_d_r" };

    // (...and once they're seen shaking: six frames written out, the hips and a leg after each part of the bone update -
    // which part moves them, and whether it's every other frame)
    private int legTraceLeft;
    private nint legTraceWho;
    private readonly System.Text.StringBuilder legTraceLine = new();

    private unsafe void LegTrace(string stage) {
        if(legTraceLeft <= 0) return;
        if(!LoggingOn || !ObjectAlive(legTraceWho)) { legTraceLeft = 0; legTraceLine.Clear(); return; }
        var pose = Pose(legTraceWho, out _);
        if(pose == null) return;
        var body = HandBody(legTraceWho);
        int hara = BoneIndex(body, pose, "n_hara"), kosi = BoneIndex(body, pose, "j_kosi"), knee = BoneIndex(body, pose, "j_asi_b_l"), ankle = BoneIndex(body, pose, "j_asi_d_l");
        if(!Read(pose, hara, out var hAt, out var hTurn) || !Read(pose, kosi, out _, out var kTurn) || !Read(pose, knee, out var kAt, out _) || !Read(pose, ankle, out var aAt, out _)) return;
        string Kept(int index) => body.Last.TryGetValue(index, out var last) && last.Valid ? "*" : "";
        legTraceLine.Append(FormattableString.Invariant(
            $" | {stage}: hips {hAt.X:0.000},{hAt.Y:0.000},{hAt.Z:0.000} q {hTurn.X:0.000},{hTurn.Y:0.000},{hTurn.Z:0.000},{hTurn.W:0.000}{Kept(hara)} kosi q {kTurn.X:0.000},{kTurn.Y:0.000},{kTurn.Z:0.000},{kTurn.W:0.000}{Kept(kosi)} knee {kAt.X:0.000},{kAt.Y:0.000},{kAt.Z:0.000}{Kept(knee)} ankle {aAt.X:0.000},{aAt.Y:0.000},{aAt.Z:0.000}{Kept(ankle)}"));
    }

    private void LegTraceEnd() {
        if(legTraceLeft <= 0) return;
        if(legTraceLine.Length > 0) Log.Warning($"[legs] frame {renderFrame}{legTraceLine}");
        legTraceLine.Clear();
        legTraceLeft--;
    }

    private unsafe void WatchLegs(int frozen) {
        if(!LoggingOn) { if(legTracks.Count > 0) legTracks.Clear(); return; }
        var seen = new HashSet<nint>(carryCarriers);
        seen.UnionWith(carryPosed);
        foreach(var actor in seen) {
            if(!ObjectAlive(actor)) continue;
            var pose = Pose(actor, out _);
            if(pose == null) continue;
            var body = HandBody(actor);
            if(!Read(pose, BoneIndex(body, pose, "n_hara"), out var hips, out var hipsTurn) || !Root(actor, out var rootAt, out _, out _)) continue;
            if(!legTracks.TryGetValue(actor, out var track)) legTracks[actor] = track = new LegTrack { At = rootAt };
            track.Frames++;
            if(frozen > 0) track.Frozen++;
            if(Vector3.Distance(rootAt, track.At) > 0.002f) track.Walking++;
            track.At = rootAt;
            track.Posed = (carryCarriers.Contains(actor) ? "carrying " : "") + (carryPosed.Contains(actor) ? "carried " : "") + (kissStances.ContainsKey(actor) ? "legs-stance " : "") +
                (kissWeight.ContainsKey(actor) ? "kissing " : "") + (handsBowLast.ContainsKey(actor) ? "hands-bow " : "") + (CrouchLevelOf(actor) > 0.001f ? "crouch-key " : "") +
                (handsPosedNow.ContainsKey(actor) ? "hands " : "") + (phoneWeight.ContainsKey(actor) ? "phone " : "") + (BodyFor(actor).LocalDelta != null ? "C+ " : "");
            var undo = Quaternion.Inverse(hipsTurn);
            for(var k = 0; k < WatchedLegs.Length; k++) {
                if(!Read(pose, BoneIndex(body, pose, WatchedLegs[k]), out var at, out _)) { track.Known[k] = false; continue; }
                var local = Vector3.Transform(at - hips, undo);
                if(track.Known[k]) {
                    var move = local - track.Last[k];
                    if(move.Length() > 0.001f && track.Move[k].Length() > 0.001f && Vector3.Dot(move, track.Move[k]) < 0) { track.Flips++; track.Size += move.Length(); }
                    track.Move[k] = move;
                }
                track.Last[k] = local;
                track.Known[k] = true;
            }
        }
        if((DateTime.UtcNow - legTracksSaidAt).TotalSeconds < 3) return;
        legTracksSaidAt = DateTime.UtcNow;
        foreach(var (actor, track) in legTracks)
            if(track.Frames > 30 && track.Flips > track.Frames / 2) {
                if(legTraceLeft <= 0) { legTraceWho = actor; legTraceLeft = 6; }
                Log.Warning($"[legs] shaking: {track.Flips} reversals in {track.Frames} frames, {track.Size / Math.Max(track.Flips, 1) * 1000:0.0} mm each - {track.Posed.Trim()}; moving in {track.Walking} of them; frames with a frozen start {track.Frozen}; you {(SelfActor() is { } me && me.Address == actor)}");
            }
        legTracks.Clear();
    }

    private static readonly string[] WatchedFingers = { "j_hito_b", "j_naka_b", "j_oya_b" };

    /// <summary>End of the bone update: the fingers of everyone posed, against their hands.</summary>
    private unsafe void WatchFingers() {
        var frozen = frozenStartsNow;
        var frozenAfter = frozenAfterOthersNow;
        frozenStartsNow = frozenAfterOthersNow = 0;
        LegTraceEnd();
        WatchLegs(frozen);
        if(!LoggingOn) { if(fingerTracks.Count > 0) fingerTracks.Clear(); return; }
        var seen = new HashSet<nint>();
        foreach(var actor in deltaActors) {
            if(!seen.Add(actor) || !ObjectAlive(actor)) continue;
            var pose = Pose(actor, out _);
            if(pose == null) continue;
            var body = HandBody(actor);
            if(!fingerTracks.TryGetValue(actor, out var track)) fingerTracks[actor] = track = new FingerTrack();
            track.Frames++;
            if(frozen > 0) track.FrozenFrames++;
            if(frozenAfter > 0) track.FrozenAfterOthers++;
            if(leashCancelled.Contains(actor)) track.Cancelled++;
            var posed = (handsPosedNow.ContainsKey(actor) ? "hands " : "") + (leashFistPosed.ContainsKey((actor, 0)) || leashFistPosed.ContainsKey((actor, 1)) ? "leash-fists " : "") +
                (phoneWeight.ContainsKey(actor) ? "phone " : "") + (carryWeight.ContainsKey(actor) ? "carrying " : "");
            if(posed.Length > 0) track.Posed = posed;
            for(var side = 0; side < 2; side++) {
                if(!Read(pose, BoneIndex(body, pose, $"j_te_{SideName[side]}"), out var wrist, out var wristTurn)) continue;
                var undo = Quaternion.Inverse(wristTurn);
                for(var f = 0; f < WatchedFingers.Length; f++) {
                    var k = side * WatchedFingers.Length + f;
                    if(!Read(pose, BoneIndex(body, pose, $"{WatchedFingers[f]}_{SideName[side]}"), out var at, out _)) { track.Known[k] = false; continue; }
                    var local = Vector3.Transform(at - wrist, undo);
                    if(track.Known[k]) {
                        var move = local - track.Last[k];
                        // (back the way it just came, both moves more than half a millimetre)
                        if(move.Length() > 0.0005f && track.Move[k].Length() > 0.0005f && Vector3.Dot(move, track.Move[k]) < 0) {
                            track.Flips++;
                            track.Size += move.Length();
                        }
                        track.Move[k] = move;
                    }
                    track.Last[k] = local;
                    track.Known[k] = true;
                }
            }
        }
        if((DateTime.UtcNow - fingerTracksSaidAt).TotalSeconds < 3) return;
        fingerTracksSaidAt = DateTime.UtcNow;
        foreach(var (actor, track) in fingerTracks) {
            // (shaking: fingers reversing more often than every other frame - a hand slid about reverses now and then)
            if(track.Frames > 30 && track.Flips > track.Frames / 2)
                Log.Warning($"[fingers] shaking on {NameOf(actor)}: {track.Flips} reversals in {track.Frames} frames, {track.Size / Math.Max(track.Flips, 1) * 1000:0.0} mm each - posed by: {track.Posed.Trim()}; " +
                    $"frames with a frozen start {track.FrozenFrames} (changed after us {track.FrozenAfterOthers}), arm C+ undone by the leash {track.Cancelled}, C+ measured {(BodyFor(actor).LocalDelta != null)}");
        }
        fingerTracks.Clear();
    }
}
