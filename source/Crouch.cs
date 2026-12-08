using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text.Json;
using Dalamud.Bindings.ImGui;
using FFXIVClientStructs.Havok.Animation.Rig;

namespace GrabbySlappy;

// Crouching by hand: the crouch key held, the mouse wheel takes you down a notch at a time - knees bent, then down on
// both knees, then sat back on the heels - and back up. The same legs as a kiss's (KissLegs.cs), put where the wheel has
// them, glided to; walked off: up again. Pairs see it (how far down you are is sent).
public sealed partial class Plugin {
    private const float CrouchMost = 1.6f;     // (past 1: folded forward, sat on the heels)
    private float crouchLevel;                 // (0: standing - 1: sat right back on the heels)
    private KissLegs? kissLegsManual;          // (the legs asked for next: just these - nothing worked out)
    private readonly Dictionary<nint, DateTime> crouchSeen = new();   // (when each one was last down by hand: seen up again from there)

    /// <summary>Every frame (UI): the crouch key and the wheel.</summary>
    private void UpdateCrouch() {
        if(Objects.LocalPlayer is not { } self || !config.Enabled || Client.IsPvP) { crouchLevel = 0f; crouchWheelWanted = false; return; }
        // (the wheel: taken from the game's window itself while the key's held - never the camera's then)
        var held = CapturingKey == 0 && config.CrouchKey != 0 && ComboDown(config.CrouchKey);
        crouchWheelWanted = held;
        var notches = System.Threading.Interlocked.Exchange(ref crouchWheel, 0) / 120f;
        if(held && notches != 0f) crouchLevel = Math.Clamp(crouchLevel - notches * 0.1f, 0f, CrouchMost);   // (down: down)
        // (walked off: up, and standing once they stop)
        if(crouchLevel > 0f && kissMoves.TryGetValue(self.Address, out var move) && move.Moved > 0 && move.Moved >= renderFrame - 2) crouchLevel = 0f;
    }

    private float CrouchLevelOf(nint actor) =>
        SelfActor() is { } me && me.Address == actor ? crouchLevel : RemoteFor(actor)?.Crouch ?? 0f;

    private string CrouchState() => crouchLevel > 0.001f ? FormattableString.Invariant($",\"cr\":{crouchLevel:0.##}") : string.Empty;

    private static void ReceiveCrouch(RemotePlayer remote, JsonElement d) {
        remote.Crouch = d.TryGetProperty("cr", out var level) && level.ValueKind == JsonValueKind.Number && level.TryGetSingle(out var down) && float.IsFinite(down) ? Math.Clamp(down, 0f, CrouchMost) : 0f;
    }

    /// <summary>How far down, as legs: the knees bent more and more - then on both knees, upright, and sat back from there.</summary>
    private static KissLegs CrouchLegs(float level) {
        level = Math.Clamp(level, 0f, CrouchMost);
        if(level <= 0.4f) return new KissLegs { Ok = true, Drop = 0.28f * level / 0.4f };
        // (past sat on the heels: folded forward over the knees, little by little - right down, the face by the floor)
        var sat = MathF.Min(level, 1f);
        return new KissLegs { Ok = true, Kneel = true, KneeZ = 0.12f, Sit = (sat - 0.4f) / 0.6f * 68f * MathF.PI / 180f, Bow = MathF.Max(level - 1f, 0f) / (CrouchMost - 1f) * CrouchBowMost };
    }

    /// <summary>The bone update: everyone who's down by hand - you, your pairs - unless a kiss or a grab has their legs
    /// this frame; scrolled back up: seen up to standing.</summary>
    private unsafe void ApplyCrouch() {
        var now = DateTime.UtcNow;
        if(SelfActor() is { } self) CrouchOne(self.Address, crouchLevel, now);
        foreach(var remote in remotes.Values)
            if(remote.Owner != 0 && ObjectAlive(remote.Owner)) CrouchOne(remote.Owner, remote.Crouch, now);
        if(crouchSeen.Count > 64) crouchSeen.Clear();
    }

    private unsafe void CrouchOne(nint who, float level, DateTime now) {
        if(level > 0.001f) crouchSeen[who] = now;
        else if(!crouchSeen.TryGetValue(who, out var last)) return;
        else if((now - last).TotalSeconds > 2.0) { crouchSeen.Remove(who); return; }
        if(carryPosed.Contains(who) || carryCarriers.Contains(who)) return;
        if(kissStances.TryGetValue(who, out var stance) && stance.DoneFrame == renderFrame) {
            // (the legs were put where they are already this frame - under a kiss, a grab: where the wheel has them, for the next)
            if(level > 0.001f) { stance.From = stance.To = CrouchLegs(level); stance.KissedFrame = renderFrame; stance.Held = false; }
            return;
        }
        var pose = Pose(who, out _);
        if(pose == null || pose->ModelInSync == 0 || pose->Skeleton == null) return;
        var body = HandBody(who);
        var head = BoneIndex(body, pose, "j_kao");
        var count = Math.Min(Math.Min(pose->Skeleton->Bones.Length, pose->ModelPose.Length), Math.Min(pose->LocalPose.Length, pose->Skeleton->ReferencePose.Length));
        if(head < 0 || count <= 0 || count > 4096 || head >= count) return;
        var unit = KissUnit(body, pose, count);
        if(unit <= 0f) return;
        kissBefore.Clear();
        for(var i = 0; i < count; i++) {
            var bone = BoneAt(pose, i, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) return;
            kissBefore[i] = StartOf(body, i, *bone);
        }
        kissTouched.Clear();
        ArmsNote(body, pose, count);
        kissLegsManual = CrouchLegs(level);
        try { KissLegsApply(who, body, pose, count, unit, KissLipsOf(who, pose, head, RestTransform(pose, head).Turn, unit), default, default, 0f, true, out _); }
        finally { kissLegsManual = null; }
        ArmsPutBack(body, pose, count, SelfActor() is { } mine && mine.Address == who ? hands : RemoteFor(who)?.Hands);
        if(kissTouched.Count > 0) KissDone(who, body, pose, count);
    }
}
