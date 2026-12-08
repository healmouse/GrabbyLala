using System;
using System.Collections.Generic;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using CharacterStruct = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace GrabbySlappy;

// On a mount, hand holding and leashes end - for good, not "for now": you on a mount let go of every other player's hand
// and take every leash you hold off; one you hold by the hand (or have on your leash) getting on a mount is let go of /
// unclipped too. (Their own plugin lets go of theirs the same way - each side ends its own.)
public sealed partial class Plugin {
    private static unsafe bool Mounted(nint actor) {
        if(actor == 0) return false;
        var obj = (GameObjectStruct*)actor;
        return obj->ObjectKind == ObjectKind.Pc && ((CharacterStruct*)actor)->Mount.MountId != 0;
    }

    /// <summary>(UI thread, every frame - UpdateLead) hand holding and leashes ended for whoever's on a mount.</summary>
    private void LetGoOnMounts(nint self) {
        var selfMounted = Mounted(self);
        var ended = new List<string>();
        // (the real one behind a copy of them)
        nint Real(nint actor) => CloneOf(actor) is { Original: not 0 } c ? c.Original : actor;

        foreach(var h in hands) {
            if(h is not { Releasing: false } || h.Actor == self || ZoneDef.All[h.Zone].Kind != ZoneKind.Hand) continue;
            var real = Real(h.Actor);
            if(!selfMounted && !Mounted(real)) continue;
            h.Releasing = true;
            if(led.TryGetValue(h.Actor, out var l)) l.Releasing = true;
            retakes.RemoveAll(r => r.Real == real);   // (not taken again by itself on dismounting)
            if(holdHandsWith == real) { holdHandsMode.On = false; holdHandsWith = 0; }
            ended.Add(NameOf(real));
        }
        foreach(var line in new List<LeashLine>(leashLines)) {
            if(IsCompanion(line.Actor)) { if(!selfMounted) continue; }
            else if(!selfMounted && !Mounted(Real(line.Actor))) continue;
            ended.Add(NameOf(line.Actor));
            TakeLeashOff(line, quiet: true);
        }
        if(ended.Count == 0) return;
        var names = string.Join(", ", new HashSet<string>(ended));
        Chat.Print(selfMounted
            ? $"[Slappy & Grabby] You got on a mount - let go of {names}."
            : $"[Slappy & Grabby] {names} got on a mount - let go.");
        Log.Warning($"[mount] let go on a mount ({(selfMounted ? "you" : "them")}): {string.Join(", ", ended)}");
    }
}
