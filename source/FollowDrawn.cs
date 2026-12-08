using System;
using System.Numerics;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace GrabbySlappy;

// "Stay in their hand on my screen" (settings, Walking - only with "Delayed random following"): following a little late
// and a little off is what others see. On your own screen you're drawn where you'd be without it - at your spot beside
// the one leading you - so nothing looks any different to you. Only where your own character is drawn, here: where you
// really are (and what everyone else sees) is untouched.
public sealed partial class Plugin {
    private Vector3 selfShown, selfShownWritten, selfShownLastMe, selfShownLastLeader;
    private Vector3? selfShownBeside;
    private float selfShownWeight, selfShownMapAngle, selfShownWrittenFacing;
    private bool selfShownNow, selfShownTouched, selfShownMapKnown;
    private int selfShownMode, selfShownVotes;

    /// <summary>Draws you at your spot beside the one leading you (as they stand on your screen). Returns where that is.</summary>
    private unsafe Vector3 ShowSelfInHand(nint self, LeadInfo lead, Vector3 leaderAt) {
        var obj = (GameObjectStruct*)self;
        var me = (Vector3)obj->Position;
        var dt = Math.Clamp(Dalamud.Bindings.ImGui.ImGui.GetIO().DeltaTime, 0.001f, 0.1f);
        selfShownNow = true;
        // (what's written now is drawn next frame: where you and they will be by then)
        var meStep = Horizontal(me - selfShownLastMe);
        if(meStep.Length() > 0.6f) meStep = Vector3.Zero;
        selfShownLastMe = me;
        var leaderStep = Horizontal(leaderAt - selfShownLastLeader);
        if(leaderStep.Length() > 0.6f) leaderStep = Vector3.Zero;
        selfShownLastLeader = leaderAt;
        // your spot against them: it comes ~10 times a second - eased, every frame
        var beside = Horizontal(lead.Spot - lead.Leader);
        if(selfShownBeside is not { } eased || Vector3.Distance(eased, beside) > 2f) eased = beside;
        else eased = Vector3.Lerp(eased, beside, 1 - MathF.Exp(-dt * 8));
        selfShownBeside = eased;
        var wanted = Horizontal((leaderAt + leaderStep + eased) - (me + meStep));
        // (far off - left well behind, catching up: shown where you are)
        var far = wanted.Length() > 3f;
        selfShownWeight = Math.Clamp(selfShownWeight + (far ? -dt : dt) / 0.3f, 0, 1);
        if(!far) selfShown = wanted;
        WriteSelfShown(obj, me, meStep.Length());
        return me + selfShown * selfShownWeight;
    }

    /// <summary>(Every frame.) Not shown in their hand this frame: eased back to where you are.</summary>
    private unsafe void SelfShownTick() {
        var was = selfShownNow;
        selfShownNow = false;
        if(was || !selfShownTouched) return;
        if(Objects.LocalPlayer is not { } self) { selfShownTouched = false; selfShownWeight = 0; return; }
        var dt = Math.Clamp(Dalamud.Bindings.ImGui.ImGui.GetIO().DeltaTime, 0.001f, 0.1f);
        selfShownWeight = Math.Max(0, selfShownWeight - dt / 0.3f);
        selfShownBeside = null;
        WriteSelfShown((GameObjectStruct*)self.Address, self.Position, 0);
        if(selfShownWeight <= 0) selfShownTouched = false;
    }

    private unsafe void EndSelfShown() {
        if(selfShownTouched && Objects.LocalPlayer is { } self) {
            var obj = (GameObjectStruct*)self.Address;
            obj->SetDrawOffset(0, 0, 0);
        }
        selfShownTouched = false;
        selfShownWeight = 0;
    }

    private unsafe void WriteSelfShown(GameObjectStruct* obj, Vector3 me, float step) {
        // which way an offset comes out: plain world directions, or turned with your facing (learned from where the
        // last one put you; till then, as it was for the one leading you)
        if(selfShownMode == 0 && Root((nint)obj, out var drawnAt, out _, out _)) {
            var shown = Horizontal(drawnAt - me);
            var written = Horizontal(selfShownWritten);
            if(written.Length() > MathF.Max(0.15f, step * 8) && shown.Length() > written.Length() * 0.2f) {
                var angle = WrapAngle(MathF.Atan2(shown.X, shown.Z) - MathF.Atan2(written.X, written.Z));
                selfShownMapAngle = selfShownMapKnown ? selfShownMapAngle + WrapAngle(angle - selfShownMapAngle) * 0.3f : angle;
                selfShownMapKnown = true;
                var vote = MathF.Abs(angle) < 0.35f ? 1 : MathF.Abs(WrapAngle(angle - selfShownWrittenFacing)) < 0.35f ? 2 : 0;
                if(vote != 0 && ++selfShownVotes >= 3) selfShownMode = vote;
            }
        }
        var mode = selfShownMode != 0 ? selfShownMode : leaderMode;
        var facing = obj->Rotation;
        var turnBack = mode == 1 ? 0 : mode == 2 ? facing : selfShownMapKnown ? selfShownMapAngle : 0;
        var write = Vector3.Transform(selfShown * selfShownWeight, Quaternion.CreateFromAxisAngle(Vector3.UnitY, -turnBack));
        selfShownWrittenFacing = facing;
        // (up and down: none of ours. Never what's read back written again - a heels plugin adds its own on top of
        // whatever is set, each time, and you'd climb)
        obj->SetDrawOffset(write.X, 0, write.Z);
        selfShownWritten = write;
        selfShownTouched = true;
    }
}
