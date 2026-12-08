using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Hooking;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace GrabbySlappy;

// A pair walking with you - their real character, not a copy: the game's own moving and turning of them is held on your
// screen (what the server says is kept aside, for when you let go), and they're placed and turned by us instead, with
// the walk we choose. Their mods, outfit changes (Mare), Customize+, idle poses, emotes, footsteps, targeting: all their
// own, as nothing stands in for them.
public sealed partial class Plugin {
    private sealed class HeldOne {
        public Vector3 ServerAt;     // where the game would have put them (the server's) - eased back to as you let go
        public float Facing;         // how we turn them (held so, right up to drawing)
        public float ServerFacing;
    }
    private readonly Dictionary<nint, HeldOne> held = new();
    // (the game calls its set position / rotation on its own thread - our windows run on another: who's held is only
    // looked at / changed under this lock, or the dictionary breaks mid-change and the game crashes)
    private readonly object heldLock = new();
    private bool heldWriting;        // (our own placing / turning: let through)

    /// <summary>(Your hands' state, following someone:) where you really are - rounded to 10 cm, so it isn't a change
    /// every frame.</summary>
    private string SelfSpotState() {
        if(!followingPair || Objects.LocalPlayer is not { } self) return string.Empty;
        static string R(float v) => (MathF.Round(v * 10) / 10).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
        return $",\"me\":[{R(self.Position.X)},{R(self.Position.Y)},{R(self.Position.Z)}]";
    }

    /// <summary>Where a held one really is: what they say (sent while they follow), else what the game would have had.</summary>
    private Vector3 HeldTrueSpot(nint real, HeldOne h) {
        if(RemoteFor(real) is { SaysAt: { } says } remote && (DateTime.UtcNow - remote.SaysAtTime).TotalSeconds < 2) return says;
        return h.ServerAt;
    }

    /// <summary>Hold another player's real character on your screen (we place and turn them from now).</summary>
    private unsafe bool HoldReal(nint real) {
        lock(heldLock) if(held.ContainsKey(real)) return true;
        if(!EnsureHoldHooks()) return false;
        var obj = (GameObjectStruct*)real;
        lock(heldLock) held[real] = new HeldOne { ServerAt = obj->Position, Facing = obj->Rotation, ServerFacing = obj->Rotation };
        setPositionHook!.Enable();
        setRotationHook!.Enable();
        CloneSay($"holding object {obj->ObjectIndex} - their real character, placed by us");
        return true;
    }

    /// <summary>Back to the game (once they've been eased back to where the server has them).</summary>
    private unsafe void LetGoReal(nint real) {
        HeldOne? h;
        lock(heldLock) if(!held.Remove(real, out h)) return;
        if(ObjectAlive(real)) {
            var obj = (GameObjectStruct*)real;
            var to = HeldTrueSpot(real, h);
            setPositionHook!.Original(obj, to.X, to.Y, to.Z);
            setRotationHook!.Original(obj, h.ServerFacing);
        }
        int left;
        lock(heldLock) left = held.Count;
        if(left == 0 && frozen == 0) { setPositionHook?.Disable(); setRotationHook?.Disable(); }
        CloneSay("let go of a held real character - the game has them again");
    }

    private unsafe bool EnsureHoldHooks() {
        try {
            setPositionHook ??= Interop.HookFromAddress<SetPositionDelegate>((nint)GameObjectStruct.Addresses.SetPosition.Value, SetPositionDetour);
            setRotationHook ??= Interop.HookFromAddress<SetRotationDelegate>((nint)GameObjectStruct.Addresses.SetRotation.Value, SetRotationDetour);
            return true;
        } catch(Exception ex) {
            Log.Error(ex, "Couldn't hook set position / rotation - pairs shown as copies instead.");
            return false;
        }
    }

    /// <summary>The game's "set position": for one held, kept aside (unless it's us placing them).</summary>
    private unsafe bool HeldSetPosition(GameObjectStruct* obj, float x, float y, float z) {
        HeldOne? h;
        lock(heldLock) if(!held.TryGetValue((nint)obj, out h)) return false;
        if(heldWriting) return false;
        h.ServerAt = new Vector3(x, y, z);
        return true;
    }

    private unsafe bool HeldSetRotation(GameObjectStruct* obj, float value) {
        HeldOne? h;
        lock(heldLock) if(!held.TryGetValue((nint)obj, out h)) return false;
        if(heldWriting) { h.Facing = value; return false; }
        h.ServerFacing = value;
        return true;
    }

    /// <summary>Just before drawing: held ones turned as we turned them (the game writes facing straight, too).</summary>
    private unsafe void HoldHeldFacing() {
        foreach(var (real, h) in held) {
            var obj = (GameObjectStruct*)real;
            if(obj->Rotation != h.Facing) obj->Rotation = h.Facing;
            var model = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object*)obj->DrawObject;
            if(model != null) model->Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, h.Facing);
        }
    }

    /// <summary>Every frame: held ones gone (out of sight, zoned) dropped - and ones no longer led let go of.</summary>
    private void TidyHeld() {
        if(held.Count == 0) return;
        List<nint>? gone = null;
        foreach(var real in held.Keys) if(!ObjectAlive(real) || !led.ContainsKey(real)) (gone ??= new()).Add(real);
        if(gone != null) foreach(var real in gone) LetGoReal(real);
    }

    private void LetGoAllHeld() {
        foreach(var real in new List<nint>(held.Keys)) LetGoReal(real);
    }
}
