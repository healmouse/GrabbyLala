using System;
using System.Collections.Generic;

namespace GrabbySlappy;

// Leashes in GPose: put between any two of the characters standing there (/slappy leash in GPose: the leashes window,
// with who holds it and who's on it picked by hand) - on your screen only, as all of GPose is. Each is a leash like any
// other: its type and look, the hand it's in, its length, where it's clipped on (Ctrl + click / drag on the one on it,
// Ctrl + the wheel: out of their skin / in closer).
public sealed partial class Plugin {
    private readonly List<(nint Holder, LeashLine Line)> poseLeashes = new();   // (each line's Actor: the one on it)
    private (nint Holder, LeashLine Line)[] poseLeashesNow = Array.Empty<(nint, LeashLine)>();   // (as the bone update reads them)

    /// <summary>(GPose) The leash put between these two there, if there is one.</summary>
    private LeashLine? PoseLeashLine(nint holder, nint leashed) {
        if(leashed == 0) return null;
        foreach(var (h, line) in poseLeashesNow) if(h == holder && line.Actor == leashed) return line;
        return null;
    }

    /// <summary>(GPose) A leash from this one's hand to that one - instead of the one between them, if there was one.</summary>
    private void PoseLeashAdd(nint holder, nint leashed, int side, string skin) {
        if(!Client.IsGPosing || holder == 0 || leashed == 0 || holder == leashed) return;
        LeashLine? kept = null;
        foreach(var (h, line) in poseLeashes) if(h == holder && line.Actor == leashed) kept = line;
        poseLeashes.RemoveAll(p => p.Holder == holder && p.Line.Actor == leashed);
        if(poseLeashes.Count >= 12) return;
        var added = kept ?? new LeashLine { Actor = leashed };
        added.Side = Math.Clamp(side, 0, 1);
        added.Skin = KnownSkin(skin);
        poseLeashes.Add((holder, added));
        PoseLeashesChanged();
    }

    /// <summary>(GPose) The leashes there numbered again (each hand's: first, second, third) and handed to the bone update.</summary>
    private void PoseLeashesChanged() {
        var taken = new Dictionary<(nint, int), int>();
        foreach(var (holder, line) in poseLeashes) {
            taken.TryGetValue((holder, line.Side), out var n);
            line.Slot = Math.Min(n, LeashesPerHand - 1);
            taken[(holder, line.Side)] = n + 1;
        }
        poseLeashesNow = poseLeashes.ToArray();
    }

    /// <summary>Every frame (UI): out of GPose - none of them; one of the two gone - that leash too.</summary>
    private void UpdatePoseLeashes() {
        if(poseLeashes.Count == 0) return;
        if(!Client.IsGPosing) { poseLeashes.Clear(); PoseLeashesChanged(); return; }
        if(poseLeashes.RemoveAll(p => !ObjectAlive(p.Holder) || !ObjectAlive(p.Line.Actor)) > 0) PoseLeashesChanged();
    }
}
