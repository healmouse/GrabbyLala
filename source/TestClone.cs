using System;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using CharacterStruct = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace GrabbySlappy;

// Dev test: a copy of you, standing where you put it - an NPC on your screen only (nothing's sent anywhere), with your
// look and your mods (linked to you in Penumbra). Grab it, hold its hand, leash it, film it with the phone - to try
// things out without a second player.
public sealed partial class Plugin {
    internal nint testClone;
    private ushort testCloneIndex = ushort.MaxValue;
    private bool testCloneDrawn;
    internal string testCloneNote = string.Empty;
    internal float TestCloneDistance = 0.6f;
    internal int TestCloneSpot;   // 0 in front facing you, 1 in front facing away, 2 on your left facing you, 3 on your right facing you
    internal static readonly string[] TestCloneSpots = { "In front, facing you", "In front, back to you", "On your left, facing you", "On your right, facing you" };

    internal unsafe void SpawnTestClone() {
        RemoveTestClone();
        if(Objects.LocalPlayer is not { } self) { testCloneNote = "no character"; return; }
        var com = ClientObjectManager.Instance();
        if(com == null) { testCloneNote = "no client object manager"; return; }
        var index = com->CreateBattleCharacter();
        if(index == 0xFFFFFFFF) { testCloneNote = "no free slot for a copy"; return; }
        cloneIndices.Add((ushort)index);   // (taken away with every other copy of ours, whatever happens)
        var clone = com->GetObjectByIndex((ushort)index);
        if(clone == null) { testCloneNote = $"copy #{index} made but not found"; DeleteCloneIndex((ushort)index); return; }
        var source = (CharacterStruct*)self.Address;
        // (not your name: a copy of ours with your name is taken for your GPose self)
        clone->CharacterSetup.CopyFromCharacter(source, CharacterSetupContainer.CopyFlags.Position);
        ApplyLook((CharacterStruct*)clone, LookOf(source));
        var copy = (GameObjectStruct*)clone;
        LinkCopy(copy->ObjectIndex, ((GameObjectStruct*)self.Address)->ObjectIndex);   // (your mods on it too)
        testClone = (nint)clone;
        testCloneIndex = (ushort)index;
        testCloneDrawn = false;
        PlaceTestClone();
        testCloneNote = $"copy #{index} made (object {copy->ObjectIndex})";
    }

    /// <summary>The copy put where it's set to stand, from where you are now.</summary>
    internal unsafe void PlaceTestClone() {
        if(testClone == 0 || Objects.LocalPlayer is not { } self) return;
        var copy = (GameObjectStruct*)testClone;
        var turn = self.Rotation;
        var forward = new Vector3(MathF.Sin(turn), 0, MathF.Cos(turn));
        var left = new Vector3(forward.Z, 0, -forward.X);   // (the game: + rotation is to the left)
        var d = Math.Clamp(TestCloneDistance, 0.2f, 5f);
        var (spot, facing) = TestCloneSpot switch {
            1 => (forward * d, turn),
            2 => (left * d, turn - MathF.PI / 2),
            3 => (-left * d, turn + MathF.PI / 2),
            _ => (forward * d, turn + MathF.PI),
        };
        var at = self.Position + spot;
        copy->SetPosition(at.X, at.Y, at.Z);
        copy->SetRotation(facing);
    }

    internal void RemoveTestClone() {
        if(testCloneIndex != ushort.MaxValue) DeleteCloneIndex(testCloneIndex);
        testClone = 0;
        testCloneIndex = ushort.MaxValue;
    }

    /// <summary>Every frame: drawn once it's set up; gone (a zone change, the game cleared it): forgotten.</summary>
    private unsafe void UpdateTestClone() {
        if(testClone == 0) return;
        var com = ClientObjectManager.Instance();
        if(com == null || (nint)com->GetObjectByIndex(testCloneIndex) != testClone) {
            testClone = 0; testCloneIndex = ushort.MaxValue; testCloneNote = "the copy's gone";
            return;
        }
        if(!testCloneDrawn) { ((GameObjectStruct*)testClone)->EnableDraw(); testCloneDrawn = true; }
    }
}
