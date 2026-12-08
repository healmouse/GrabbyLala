using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Hooking;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using GameCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using ContainerInterface = FFXIVClientStructs.FFXIV.Client.Game.Character.ContainerInterface;

namespace GrabbySlappy;

// The eyes on the phone: the game's own look-at (what turns characters' eyes toward things) told to look at the phone,
// for whoever has one up - the eyes move as the game moves them (the eye bones turned by hand were put back by it).
// Found as Brio finds it (its GPose "look at camera"): the look-at update, and the loop that runs it for each character.
public sealed partial class Plugin {
    private const string LookAtUpdateSignature = "E8 ?? ?? ?? ?? 8B D7 48 8B CB E8 ?? ?? ?? ?? 41 ?? ?? 8B D7 48 ?? ?? 48 ?? ?? ?? ?? 48 83 ?? ?? 5F";
    private const string LookAtLoopSignature = "E8 ?? ?? ?? ?? 48 83 C3 08 48 83 EF 01 75 CF 48 ?? ?? ?? ?? 48";

    private unsafe delegate nint LookAtLoopDelegate(ContainerInterface* container);
    private Hook<LookAtLoopDelegate>? lookAtHook;
    private unsafe delegate* unmanaged<CharacterLookAtController*, byte*, uint, nint, void> lookAtUpdate;

    // where each phone holder's eyes look (world) - this frame's and the next being filled (bone update -> game update)
    private Dictionary<nint, Vector3> eyeTargets = new(), eyeTargetsNext = new();
    private readonly object eyeTargetsLock = new();
    private DateTime lookAtFailedAt;
    // (whose eyes we aimed - once the phone's down, their target's cleared a few frames running: else the game kept our
    // last place and the eyes stayed looking off to the side till the character was redrawn)
    private readonly Dictionary<nint, int> eyesAimed = new();

    private unsafe void StartLookAtHook() {
        // (off: for some characters the game's own look-at, told where their eyes should look, wrote into the game's
        // code and crashed it - theirs and everyone's who saw them take a phone out. Which ones can't be told from
        // here, so nobody's eyes are aimed through it: they're turned by hand instead, as when it isn't found)
        if(!config.PhoneEyesByGame) { lookAtHook = null; return; }
        try {
            lookAtUpdate = (delegate* unmanaged<CharacterLookAtController*, byte*, uint, nint, void>)Scanner.ScanText(LookAtUpdateSignature);
            lookAtHook = Interop.HookFromAddress<LookAtLoopDelegate>(Scanner.ScanText(LookAtLoopSignature), LookAtDetour);
            lookAtHook.Enable();
        } catch(Exception ex) {
            lookAtHook = null;
            Log.Warning($"[phone] the game's look-at wasn't found - the eyes are turned by hand ({ex.Message})");
        }
    }

    private static unsafe bool LookAtSafe(nint owner) {
        var obj = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)owner;
        if(obj->ObjectKind != FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind.Pc || obj->ObjectIndex >= 200) return false;
        // (hidden or still being put together - just arrived, being redrawn: its look-at isn't its own yet. Told to
        // look then, the game wrote into its own code and crashed)
        if(*(int*)&obj->RenderFlags != 0) return false;
        var draw = obj->DrawObject;
        if(draw == null || draw->Object.GetObjectType() != FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.CharacterBase) return false;
        if(((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase*)draw)->GetModelType() != FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase.ModelType.Human) return false;
        // (and its skeleton there, posed)
        var pose = Pose(owner, out var skeleton);
        return pose != null && skeleton != null;
    }

    // (who was just found drawn and whole: aimed only once they've been so a little while - not the frame they appear)
    private readonly Dictionary<nint, int> lookAtReadyFor = new();
    private const int LookAtReadyFrames = 30;

    private void StopLookAtHook() {
        lookAtHook?.Disable();
        lookAtHook?.Dispose();
        lookAtHook = null;
    }

    private unsafe nint LookAtDetour(ContainerInterface* container) {
        try {
            var owner = container != null ? (nint)container->OwnerObject : 0;
            Vector3 at = default;
            bool found;
            lock(eyeTargetsLock) found = owner != 0 && eyeTargets.TryGetValue(owner, out at);
            // (only a real player, drawn as a human: a copy / stand-in made by a plugin (index 200 up), or one not drawn
            // yet, hasn't its look-at set up as the game's own players have - asking it to look crashed the game)
            if(owner != 0 && (found || eyesAimed.ContainsKey(owner))) {
                var safe = LookAtSafe(owner);
                lookAtReadyFor.TryGetValue(owner, out var ready);
                ready = safe ? Math.Min(ready + 1, LookAtReadyFrames) : 0;
                if(lookAtReadyFor.Count > 256) lookAtReadyFor.Clear();
                lookAtReadyFor[owner] = ready;
                if(!safe || ready < LookAtReadyFrames) {
                    eyesAimed.Remove(owner);
                    return lookAtHook!.Original(container);
                }
            }
            if(found && float.IsFinite(at.X)) {
                // (a look-at target: its mode at 0x08 - 3, a place - and the place at 0x10; room round it, zeroed)
                var buffer = stackalloc byte[0x80];
                for(var i = 0; i < 0x80; i++) buffer[i] = 0;
                var target = buffer + 0x30;
                *(int*)(target + 0x08) = 3;
                *(Vector3*)(target + 0x10) = at;
                lookAtUpdate(&((GameCharacter*)owner)->LookAt.Controller, target, 2, 0);   // (2: the eyes)
                eyesAimed[owner] = 3;
            } else if(owner != 0 && eyesAimed.TryGetValue(owner, out var left)) {
                // (the phone's down: the eyes' target cleared - mode 0, nothing - so the game's own look-at takes over again)
                var buffer = stackalloc byte[0x80];
                for(var i = 0; i < 0x80; i++) buffer[i] = 0;
                lookAtUpdate(&((GameCharacter*)owner)->LookAt.Controller, buffer + 0x30, 2, 0);
                if(--left <= 0) eyesAimed.Remove(owner); else eyesAimed[owner] = left;
            }
        } catch(Exception ex) {
            if((DateTime.UtcNow - lookAtFailedAt).TotalSeconds > 10) { lookAtFailedAt = DateTime.UtcNow; Log.Warning($"[phone] eye look-at failed ({ex.Message})"); }
        }
        return lookAtHook!.Original(container);
    }
}
