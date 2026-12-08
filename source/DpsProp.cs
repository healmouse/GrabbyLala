using System;
using System.Numerics;
using FFXIVClientStructs.Havok.Animation.Rig;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace GrabbySlappy;

// The DPS test prop: a shaft of its own, on your screen only, to see how your spots take one while you set them up -
// no second player needed. Its model is one of the plugin's own, like the leashes and the phone (LeashFiles/
// m8146b0001_dpsprop.mdl - on the leash's skeleton: j_leash_00 the base, j_leash_01..06 the shaft's six joints). It
// stands in front of you, moved with the DPS tab's sliders, and bends into the spot picked exactly as a pair's would.
public sealed partial class Plugin {
    internal const string DpsPropType = "dpsprop";
    private static readonly nint DpsPropSlot = 2;   // (kept with the leashes' stand-ins, as the phone's is)
    internal bool dpsPropOn;
    internal int dpsPropHole = 1;   // (as it comes: set up for the butthole - behind you, pointing up and in)
    internal float DpsPropFar = -0.07f, DpsPropHigh = 0.406f, DpsPropSide, DpsPropTilt = -46f, DpsPropTurn = -180f, DpsPropSize = 1.3f;
    // where it stands for each spot as it comes: in front / behind, height, left / right, tilt, turn, size
    private static readonly float[][] DpsPropPlaces = {
        new[] { 0.047f, 0.416f, 0f, -75f, 0f, 1.37f },      // pussy: under you, pointing up
        new[] { -0.07f, 0.406f, 0f, -46f, -180f, 1.30f },   // butthole: behind you, pointing up and in
        new[] { 0.105f, 0.982f, 0f, 0f, 0f, 1.16f },       // mouth: in front of your face
    };

    /// <summary>The prop put where it stands, as it comes, for the spot picked.</summary>
    internal void DpsPropPlaceFor(int hole) {
        dpsPropHole = hole;
        if(hole is < 0 or > 2) return;
        var p = DpsPropPlaces[hole];
        DpsPropFar = p[0]; DpsPropHigh = p[1]; DpsPropSide = p[2]; DpsPropTilt = p[3]; DpsPropTurn = p[4]; DpsPropSize = p[5];
    }

    // (where the shaft's six joints rest in the model, against the first - x left, y up, z forward - and its tip)
    private static readonly Vector3[] DpsPropJoints = {
        new(0f, 0f, 0f), new(0f, 0.00689f, 0.02991f), new(0f, 0.01378f, 0.05983f), new(0f, 0.02485f, 0.08987f), new(0f, 0.03593f, 0.11991f), new(0f, 0.04573f, 0.14294f),
    };
    private static readonly Vector3 DpsPropTip = new(0f, 0.06707f, 0.19309f);   // (where the model's skin ends: past the last joint)
    private string DpsPropLook => LookKey(DpsPropType, "silver", new Vector3(0.50f, 0.16f, 0.82f));   // (purple)

    /// <summary>Every frame (render): the prop where the sliders have it, bent into the spot picked.</summary>
    private unsafe void ApplyDpsProp() {
        if(!dpsPropOn || !config.DpsOn || SelfLalafell || SelfActor() is not { } self) return;
        var rest = DpsPropJoints;
        if(!Root(self.Address, out var at, out var turn, out _)) return;
        WantLeashActor(self.Address, DpsPropSlot, DpsPropLook);
        var prop = LeashActorOf(self.Address, DpsPropSlot);
        if(prop == 0) return;
        var pose = MinionPose(prop, out var skeleton);
        if(pose == null || skeleton == null) return;
        const float deg = MathF.PI / 180;
        var size = Math.Clamp(DpsPropSize, 0.3f, 3f);
        // where it stands: in front of you, pointing back at you - as the sliders have it
        var baseAt = at + Vector3.Transform(Vector3.UnitZ, turn) * DpsPropFar + Vector3.UnitY * DpsPropHigh + Vector3.Transform(Vector3.UnitX, turn) * DpsPropSide;
        var baseTurn = Quaternion.Normalize(turn * Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI + DpsPropTurn * deg) * Quaternion.CreateFromAxisAngle(Vector3.UnitX, DpsPropTilt * deg));
        var points = new Vector3[6];
        var turns = new Quaternion[6];
        var shrink = new float[] { 1, 1, 1, 1, 1, 1 };   // (each joint's own skin: smaller when pushed in past the point)
        for(var i = 0; i < 6; i++) { points[i] = baseAt + Vector3.Transform(rest[i] * size, baseTurn); turns[i] = baseTurn; }
        var tipAt = baseAt + Vector3.Transform(DpsPropTip * size, baseTurn);
        // the bend: the same as a body's shaft (Dps.cs), on these points
        if(dpsPropHole is >= 0 and <= 2 && MyHole(dpsPropHole) is { Set: true } hole && DpsHoleWorld(self.Address, dpsPropHole, hole, out var entry, out _, out var midAt, out var insideAt)) {
            var along = new float[6];
            for(var i = 1; i < 6; i++) along[i] = along[i - 1] + Vector3.Distance(points[i], points[i - 1]);
            var tip = Vector3.Distance(tipAt, points[5]);
            var length = along[5] + tip;
            var toEntry = entry - points[0];
            var far = toEntry.Length();
            if(length > 0.01f && far > 1e-4f && float.IsFinite(far)) {
                var weight = SmoothStep(Math.Clamp((2.2f * length - far) / (0.95f * length), 0f, 1f));
                var from = points[0];
                var line = new[] { from, entry, midAt, insideAt };
                Vector3 Path(float s) => DpsPath(line, length * 0.22f, s);
                // (what's past the point between: pushed into itself there and shrunk away, as a body's is)
                var room = far + Vector3.Distance(midAt, entry);
                float Pushed(float s) => s <= room ? s : s + (room + (s - room) * DpsPastStop - s) * weight;
                for(var i = 0; i < 6 && weight > 0.001f; i++) {
                    var end = i < 5 ? along[i + 1] : along[i] + tip;
                    var now = (i < 5 ? points[i + 1] : tipAt) - points[i];
                    var want = Path(Pushed(end)) - points[i];
                    if(now.LengthSquared() < 1e-10f || want.LengthSquared() < 1e-10f) continue;
                    var bend = Quaternion.Slerp(Quaternion.Identity, FromTo(now, want), weight);
                    for(var j = i + 1; j < 6; j++) points[j] = points[i] + Vector3.Transform(points[j] - points[i], bend);
                    tipAt = points[i] + Vector3.Transform(tipAt - points[i], bend);
                    for(var j = i; j < 6; j++) turns[j] = Quaternion.Normalize(bend * turns[j]);
                    var span = end - along[i];
                    if(span < 1e-5f || end <= room) continue;
                    var kept = Math.Clamp((Pushed(end) - Pushed(along[i])) / span, 0.02f, 1f);
                    var slide = ((i < 5 ? points[i + 1] : tipAt) - points[i]) * (kept - 1);
                    for(var j = i + 1; j < 6; j++) points[j] += slide;
                    tipAt += slide;
                    shrink[i] = MathF.Max(kept, DpsSmallest);
                }
            }
        }
        // onto the stand-in's bones: j_leash_00 the base, 01..06 the shaft
        if(((GameObjectStruct*)prop)->DrawObject is var shown && shown != null && !shown->IsVisible) shown->IsVisible = true;
        PlaceStandIn(prop, skeleton, baseAt, 2f);
        var root = skeleton->Transform;
        var rootAt = (Vector3)root.Position;
        Quaternion rootTurn = root.Rotation;
        var rootScale = MathF.Max(root.Scale.Y, 0.01f);
        var toModel = Quaternion.Inverse(rootTurn);
        for(var k = 0; k <= 6; k++) {
            var index = LeashBone(pose, $"j_leash_{k:00}");
            var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) return;
            var i = Math.Max(k - 1, 0);
            var jointAt = k == 0 ? baseAt : points[i];
            var jointTurn = k == 0 ? baseTurn : turns[i];
            var jointRest = k == 0 ? Vector3.Zero : rest[i];
            // (the mesh sits round the shaft's own joints; the stand-in's bones rest along its own line - the difference carried here)
            var boneRest = new Vector3(0, 0, -0.889f + 0.0876f * k);
            var grow = size * (k == 0 ? 1f : shrink[i]);
            var world = jointAt + Vector3.Transform((boneRest - jointRest) * grow, jointTurn);
            var t = Vector3.Transform(world - rootAt, toModel) / rootScale;
            var q = Quaternion.Normalize(toModel * jointTurn);
            if(!float.IsFinite(t.X) || !float.IsFinite(t.Y) || !float.IsFinite(t.Z) || !float.IsFinite(q.W)) return;
            bone->Translation.X = t.X; bone->Translation.Y = t.Y; bone->Translation.Z = t.Z; bone->Translation.W = 1;
            bone->Rotation.X = q.X; bone->Rotation.Y = q.Y; bone->Rotation.Z = q.Z; bone->Rotation.W = q.W;
            bone->Scale.X = bone->Scale.Y = bone->Scale.Z = grow / rootScale; bone->Scale.W = 1;
        }
    }
}
