using System;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Hooking;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using CharacterStruct = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;

namespace GrabbySlappy;

// Test (dev): can another player's movement be stopped on your screen? "/slappy freeze" on your target: the game's own
// "set position" / "set rotation" for them are blocked. Every 2 s chat says how many were blocked and how far they
// moved anyway - blocked and not moving: the game moves them that way (and we could place them ourselves); moving with
// nothing blocked: it writes their position some other way.
public sealed partial class Plugin {
    private unsafe delegate void SetPositionDelegate(GameObjectStruct* obj, float x, float y, float z);
    private unsafe delegate void SetRotationDelegate(GameObjectStruct* obj, float value);
    private Hook<SetPositionDelegate>? setPositionHook;
    private Hook<SetRotationDelegate>? setRotationHook;
    private nint frozen;
    private string frozenName = string.Empty;
    private Vector3 frozenAt, frozenLastSaid;
    private int blockedMoves, blockedTurns, blockedMovesAll, blockedTurnsAll;
    private DateTime frozenSaidAt;
    private float frozenRotation, frozenTurned, frozenModelTurned;
    // (their walk: the game still plays it, from what the server says - swapped for their standing animation while frozen)
    private readonly LedOne frozenAnim = new();
    private ushort frozenStanding;
    private bool frozenAnimHeld;   // (their facing when frozen; how much the game turned them anyway, in 2 s)

    private unsafe void ToggleFreezeTest() {
        if(frozen != 0) { StopFreezeTest("off"); return; }
        if(Targets.Target is not IPlayerCharacter target || Objects.LocalPlayer is not { } me || target.Address == me.Address) {
            Chat.Print("[Slappy & Grabby] freeze test: target another player first");
            return;
        }
        try {
            setPositionHook ??= Interop.HookFromAddress<SetPositionDelegate>((nint)GameObjectStruct.Addresses.SetPosition.Value, SetPositionDetour);
            setRotationHook ??= Interop.HookFromAddress<SetRotationDelegate>((nint)GameObjectStruct.Addresses.SetRotation.Value, SetRotationDetour);
        } catch(Exception ex) {
            Log.Error(ex, "Freeze test: couldn't hook set position / rotation.");
            Chat.Print("[Slappy & Grabby] freeze test: couldn't find the game's set position / rotation");
            return;
        }
        frozen = target.Address;
        frozenName = target.Name.TextValue;
        frozenAt = frozenLastSaid = target.Position;
        frozenRotation = target.Rotation;
        frozenTurned = 0;
        blockedMoves = blockedTurns = blockedMovesAll = blockedTurnsAll = 0;
        frozenSaidAt = DateTime.UtcNow;
        setPositionHook.Enable();
        setRotationHook.Enable();
        var character = (CharacterStruct*)frozen;
        var standing = character->Timeline.TimelineSequencer.GetSlotTimeline(0);
        frozenStanding = standing != 0 && !MovementTimeline(standing) ? standing : Idle;
        LockAnim(character, frozenAnim);
        character->Timeline.BaseOverride = frozenStanding;
        character->Timeline.TimelineSequencer.PlayTimeline(frozenStanding);
        frozenAnimHeld = true;
        Chat.Print($"[Slappy & Grabby] freeze test: {frozenName} frozen - tell them to walk around (/slappy freeze again to stop)");
    }

    private unsafe void StopFreezeTest(string why) {
        if(held.Count == 0) { setPositionHook?.Disable(); setRotationHook?.Disable(); }
        if(frozenAnimHeld && frozen != 0 && ObjectAlive(frozen)) {
            var character = (CharacterStruct*)frozen;
            character->Timeline.BaseOverride = 0;
            UnlockAnim(character, frozenAnim);
        }
        frozenAnimHeld = false;
        if(frozen != 0) Chat.Print($"[Slappy & Grabby] freeze test {why}: {blockedMovesAll} position and {blockedTurnsAll} rotation updates blocked in all");
        frozen = 0;
    }

    // (the game's own thread: an error of ours here would crash the game - caught, and the game's own done instead)
    private unsafe void SetPositionDetour(GameObjectStruct* obj, float x, float y, float z) {
        try {
            if((nint)obj == frozen && frozen != 0) { blockedMoves++; blockedMovesAll++; return; }
            if(HeldSetPosition(obj, x, y, z)) return;
        } catch(Exception ex) { HookFailed("set position", ex); }
        setPositionHook!.Original(obj, x, y, z);
    }

    private unsafe void SetRotationDetour(GameObjectStruct* obj, float value) {
        try {
            if((nint)obj == frozen && frozen != 0) { blockedTurns++; blockedTurnsAll++; return; }
            if(HeldSetRotation(obj, value)) return;
        } catch(Exception ex) { HookFailed("set rotation", ex); }
        setRotationHook!.Original(obj, value);
    }

    private DateTime hookFailedSaidAt;

    /// <summary>One of our hooks on the game's own thread failed: said (once in a while), never passed on to the game.</summary>
    private void HookFailed(string which, Exception ex) {
        if((DateTime.UtcNow - hookFailedSaidAt).TotalSeconds < 10) return;
        hookFailedSaidAt = DateTime.UtcNow;
        Log.Error(ex, $"[hook] {which} failed - the game's own used instead");
    }

    /// <summary>Every frame (while testing): their facing held where it was (the game turns them some other way too -
    /// writing it straight), and every 2 s how it's going - in chat.</summary>
    private unsafe void UpdateFreezeTest() {
        if(frozen == 0) return;
        if(!ObjectAlive(frozen)) { StopFreezeTest("ended - they're gone"); return; }
        var obj = (GameObjectStruct*)frozen;
        frozenTurned += MathF.Abs(WrapAngle(obj->Rotation - frozenRotation));
        if(obj->Rotation != frozenRotation) {
            obj->Rotation = frozenRotation;
            setRotationHook!.Original(obj, frozenRotation);   // (and their model with it)
        }
        if((DateTime.UtcNow - frozenSaidAt).TotalSeconds < 2) return;
        var now = (Vector3)((GameObjectStruct*)frozen)->Position;
        var moved = Vector3.Distance(now, frozenLastSaid);
        var fromStart = Vector3.Distance(now, frozenAt);
        Chat.Print($"[Slappy & Grabby] freeze test: {blockedMoves} position / {blockedTurns} rotation updates blocked, " +
                   $"moved {moved:0.00} m in 2 s ({fromStart:0.00} m from where frozen), turned back {frozenTurned * 57.3f:0}° (+{frozenModelTurned * 57.3f:0}° before drawing)");
        frozenTurned = 0;
        frozenModelTurned = 0;
        Log.Warning($"[freeze] {frozenName}: blocked {blockedMoves} moves {blockedTurns} turns in 2 s, moved {moved:0.00} m ({fromStart:0.00} m in all)");
        blockedMoves = blockedTurns = 0;
        frozenLastSaid = now;
        frozenSaidAt = DateTime.UtcNow;
    }

    /// <summary>Just before the game draws (the render hook): their facing - and their model's - held again, as the game
    /// turns them after our frame update too.</summary>
    private unsafe void HoldFrozenFacing() {
        if(frozen == 0) return;
        var obj = (GameObjectStruct*)frozen;
        if(obj->Rotation != frozenRotation) { frozenModelTurned += MathF.Abs(WrapAngle(obj->Rotation - frozenRotation)); obj->Rotation = frozenRotation; }
        var model = (FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object*)obj->DrawObject;
        if(model != null) model->Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, frozenRotation);
    }

    private void DisposeFreezeTest() {
        LetGoAllHeld();
        setPositionHook?.Dispose();
        setRotationHook?.Dispose();
        setPositionHook = null;
        setRotationHook = null;
        frozen = 0;
    }
}
