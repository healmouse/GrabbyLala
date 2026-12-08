using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace GrabbySlappy;

// Finding where the game keeps what you're standing on (road / shallow water: the footstep sound). "/slappy floor"
// turns a watch on (and off): small numbers in the movement / emote part of the character that change and then stay
// are logged - yours, and a pair's real one and their copy. Walk in and out of shallow water a few times.
public sealed partial class Plugin {
    // What's under you, as the game keeps it in the movement part of a character (found with the watch below): in
    // shallow water 0x598 goes 7004 -> 3C0D, 0x5A8 is the water's surface height and 0x5AC is 1. A copy has no movement
    // of its own, so it kept what it had where it was made (road footsteps in water) - given the real one's every frame.
    private static readonly int[] FloorWords = { 0x598, 0x5A8, 0x5AC };

    private unsafe void CopyFloorToCopies() {
        var self = Objects.LocalPlayer;
        foreach(var c in npcClones) {
            if(c.Clone == 0) continue;
            // beside you (walking together): from you - it steps in when you do (the real one, another player, is drawn
            // where the server last said - a second or so behind); further off: from the real one, if there is one
            var copyAt = ((GameObjectStruct*)c.Clone)->Position;
            var besideYou = self != null && MathF.Sqrt(MathF.Pow(copyAt.X - self.Position.X, 2) + MathF.Pow(copyAt.Z - self.Position.Z, 2)) < 2f;
            var from = besideYou ? self!.Address : c.Pair && c.Original != 0 && OriginalAlive(c) ? c.Original : self?.Address ?? 0;
            if(from == 0) continue;
            foreach(var offset in FloorWords) *(uint*)(c.Clone + offset) = *(uint*)(from + offset);
        }
    }

    private const int WatchFrom = 0x1F0, WatchTo = 0x6D8;   // (MoveController, EmoteController)
    private bool floorWatch;
    private sealed class FloorWatch {
        public uint[] Logged = Array.Empty<uint>();
        public uint[] Last = Array.Empty<uint>();
        public int[] SameFor = Array.Empty<int>();
        public int[] Changes = Array.Empty<int>();
    }
    private readonly Dictionary<string, FloorWatch> floorWatches = new();

    private void StartFloorProbe() {
        floorWatch = !floorWatch;
        floorWatches.Clear();
        Log.Warning($"[floor] watch {(floorWatch ? "on - walk in and out of shallow water a few times, stopping a moment each time" : "off")}");
    }

    private unsafe void UpdateFloorProbe() {
        if(!floorWatch || Objects.LocalPlayer is not { } me) return;
        Watch("you", me.Address);
        foreach(var c in npcClones)
            if(c.Pair && c.Original != 0 && OriginalAlive(c)) { Watch("pair (real)", c.Original); Watch("pair (copy)", c.Clone); }
    }

    private unsafe void Watch(string who, nint address) {
        if(address == 0) return;
        const int words = (WatchTo - WatchFrom) / 4;
        if(!floorWatches.TryGetValue(who, out var w)) {
            floorWatches[who] = w = new FloorWatch { Logged = new uint[words], Last = new uint[words], SameFor = new int[words], Changes = new int[words] };
            for(var i = 0; i < words; i++) w.Logged[i] = w.Last[i] = *(uint*)(address + WatchFrom + i * 4);
            Log.Warning($"[floor] {who}: watching");
            return;
        }
        StringBuilder? text = null;
        for(var i = 0; i < words; i++) {
            var now = *(uint*)(address + WatchFrom + i * 4);
            if(now != w.Last[i]) { w.Last[i] = now; w.SameFor[i] = 0; continue; }
            if(++w.SameFor[i] != 8 || now == w.Logged[i]) continue;   // (changed, then stayed 8 frames)
            var was = w.Logged[i];
            w.Logged[i] = now;
            if(++w.Changes[i] > 40) continue;   // (keeps changing: not it)
            if(was > 0xFFFF && now > 0xFFFF && !(was >> 24 == 0 && now >> 24 == 0)) continue;   // (big numbers - floats, pointers: not it)
            (text ??= new StringBuilder()).Append($" 0x{WatchFrom + i * 4:X}:{was:X}->{now:X}");
        }
        if(text != null) Log.Warning($"[floor] {who} at Y {((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)address)->Position.Y:0.00}:{text}");
    }
}
