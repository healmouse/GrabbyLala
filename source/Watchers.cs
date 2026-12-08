using System;
using System.Collections.Generic;
using System.Numerics;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace GrabbySlappy;

// Watching two others walk hand in hand: a pair of yours who leads someone by the hand sends where they are and where
// they want them (the same as they tell the one they lead) - so on your screen both are copies too, placed by that,
// walking together smoothly (the real ones hidden underneath, as for the two of them).
public sealed partial class Plugin {
    private readonly HashSet<nint> watchedNow = new();

    private unsafe void UpdateWatchers() {
        watchedNow.Clear();
        if((config.PairCopies || config.RealPairs) && Objects.LocalPlayer is { } self && !Client.IsGPosing) {
            var now = DateTime.UtcNow;
            // every two walking hand in hand (or on a leash) that pairs tell you of: who leads, who's led, how
            var links = new List<(RemotePlayer Remote, nint Leader, nint Follower, LeadInfo W)>();
            foreach(var remote in remotes.Values) {
                if(remote.Owner == 0 || remote.Watching is not { } watching) continue;
                var leaderReal = PairOfCopy(remote.Owner) is var r and not 0 ? r : remote.Owner;
                foreach(var w in watching) {
                    if((now - w.At).TotalSeconds > 1.5 || float.IsNaN(w.Leader.X)) continue;
                    if(!byIdent.TryGetValue(w.To, out var follower) || follower == 0 || follower == self.Address) continue;
                    if(!ObjectAlive(follower) || follower == leaderReal) continue;
                    links.Add((remote, leaderReal, follower, w));
                }
            }
            // a chain (three or more hand in hand / on leashes): placed link by link from whoever's placed already - one
            // walking with you on your screen first, then each placed here in turn - so the whole line moves together
            // however long it is (each placed once a frame, by one link only)
            var placed = new Dictionary<nint, Vector3>();
            foreach(var (_, leader, follower, _) in links) {
                if(PlacedByYou(leader, out var la)) placed[leader] = la;
                if(PlacedByYou(follower, out var fa)) placed[follower] = fa;
            }
            var done = new bool[links.Count];
            while(true) {
                var progress = false;
                for(var i = 0; i < links.Count; i++) {
                    if(done[i]) continue;
                    var (_, leader, follower, w) = links[i];
                    var leaderIn = placed.TryGetValue(leader, out var leaderAt);
                    var followerIn = placed.TryGetValue(follower, out var followerAt);
                    if(leaderIn && followerIn) { done[i] = true; continue; }
                    if(leaderIn) { placed[follower] = WatchPlace(follower, leaderAt + (w.Spot - w.Leader), w, false); done[i] = progress = true; }
                    else if(followerIn) { placed[leader] = WatchPlace(leader, followerAt + (w.Leader - w.Spot), w, true); done[i] = progress = true; }
                }
                if(progress) continue;
                // (none left touching anyone placed: the first of the rest placed where the sender has them - then on
                // from there)
                var started = false;
                for(var i = 0; i < links.Count && !started; i++) {
                    if(done[i]) continue;
                    done[i] = true;
                    var (remote, leader, follower, w) = links[i];
                    // (hands with you, not placed yet: about to walk with you - left be)
                    if(IHoldHandOf(leader) || HoldsMyHand(remote, self.Address) || IHoldHandOf(follower) ||
                       (RemoteFor(follower) is { } theirs && HoldsMyHand(theirs, self.Address))) continue;
                    // (what's sent is a moment old: carried on by how they move)
                    var ahead = (float)Math.Min((now - w.At).TotalSeconds, 0.3);
                    var going = new Vector3(w.Velocity.X, 0, w.Velocity.Y) * ahead;
                    placed[leader] = WatchPlace(leader, w.Leader + going, w, true);
                    placed[follower] = WatchPlace(follower, w.Spot + going, w, false);
                    started = true;
                }
                if(!started) break;
            }
        }
        // (no longer walking together, or out of sight: let go of - they go back to the real ones)
        foreach(var (key, l) in led) {
            if(!l.Watch || l.Releasing) continue;
            var real = PairOfCopy(key) is var r and not 0 ? r : key;
            if(watchedNow.Contains(real)) continue;
            l.Releasing = true;
            l.Watch = false;
            l.WatchEased = null;
        }
    }

    /// <summary>Walking with you on your screen (led by you, or leading you) - and where you have them.</summary>
    private bool PlacedByYou(nint real, out Vector3 at) {
        at = default;
        if(!led.TryGetValue(LedKey(real), out var l) || l.Watch || l.Releasing) return false;
        at = l.At;
        return true;
    }

    /// <summary>Placed (eased toward <paramref name="want"/>) - returns where they are now on your screen.</summary>
    private unsafe Vector3 WatchPlace(nint real, Vector3 want, LeadInfo w, bool isLeader) {
        var key = LedKey(real);
        if(led.TryGetValue(key, out var l)) {
            if(!l.Watch && !(l.External && l.Releasing)) return l.At;   // (yours to lead, or leading you: not this)
        } else {
            if(key != real) return want;
            var obj = (GameObjectStruct*)real;
            l = new LedOne {
                Side = 1, Apart = 0.7f, BaseApart = 0.7f,
                At = obj->Position, LastReal = obj->Position, Origin = obj->Position,
                StartRotation = obj->Rotation, Facing = obj->Rotation, UsePosition = false,
            };
            led[key] = l;
            if(config.RealPairs && HoldReal(real)) { l.UsePosition = true; CloneSay($"watching object {obj->ObjectIndex} walk hand in hand - their real character"); }
            else { CloneSay($"watching object {obj->ObjectIndex} walk hand in hand - a copy of them"); StartClone(real, true); }
        }
        watchedNow.Add(real);
        l.Watch = true;
        l.External = true;
        l.Releasing = false;
        var hasCopy = held.ContainsKey(real);
        foreach(var c in npcClones) if(c.Original == real) { hasCopy = true; break; }
        if(!hasCopy && DateTime.UtcNow > l.WatchRetryAt) {
            l.WatchRetryAt = DateTime.UtcNow.AddSeconds(1);
            cloneTried.Remove(real);
            if(config.RealPairs && HoldReal(real)) l.UsePosition = true; else StartClone(real, true);
        }
        var dt = Math.Clamp(Dalamud.Bindings.ImGui.ImGui.GetIO().DeltaTime, 0.001f, 0.1f);
        // (it comes ~10 times a second: eased there every frame, not jumped)
        var eased = l.WatchEased is { } was && Vector3.Distance(was, want) < 2f ? Vector3.Lerp(was, want, 1 - MathF.Exp(-dt * 10)) : want;
        l.WatchEased = eased;
        var before = l.At;
        l.At = eased;
        l.Moved = Vector3.Lerp(l.Moved, Horizontal(l.At - before) / dt, 1 - MathF.Exp(-dt * 10));
        l.FaceToFace = w.FaceToFace;
        // both walk as the leader does (the one led is given the leader's walk on their screen too)
        l.MimicAnim = w.FaceToFace ? (ushort)0 : w.Anim;
        var face = l.MimicAnim != 0 && !float.IsNaN(w.DrawnFacing) ? w.DrawnFacing : w.Facing;
        if(w.FaceToFace && !isLeader && !float.IsNaN(face)) face = WrapAngle(face + MathF.PI);
        if(!float.IsNaN(face)) {
            var turn = WrapAngle(face - l.Facing);
            l.Facing = MathF.Abs(turn) > 2.5f ? face : WrapAngle(l.Facing + turn * (1 - MathF.Exp(-dt * 12)));
        }
        return l.At;
    }

    // ------------------------------------------------------------------ let go of everything

    private int letGoCount;
    private DateTime letGoUntil;
    private bool letGoWas;

    /// <summary>The let go key: every hand lets go, nobody led, no walking with anyone - and pairs holding yours let go too.</summary>
    private void UpdateLetGoKey() {
        var down = config.LetGoKey != 0 && CapturingKey == 0 && ComboDown(config.LetGoKey);
        var pressed = down && !letGoWas;
        letGoWas = down;
        if(pressed) LetGoOfEverything("let go key");
    }

    /// <summary>Every hand lets go, nobody led, no walking with anyone - and pairs are told (their hands on you let go,
    /// and their hold hands key, if it's on, goes off).</summary>
    private void LetGoOfEverything(string why) {
        if(handLock) Unlock();
        DpsStopAll();
        CarryStopAll();
        foreach(var h in hands) if(h != null) h.Releasing = true;
        handLock = false;
        foreach(var l in led.Values) if(!l.Watch) l.Releasing = true;
        holdHandsMode.On = false;
        holdHandsCommand = false;
        holdHandsWith = 0;
        // the leash: clipped on someone - unclipped, back in your hands; only carried - put away
        if(leashLines.Count > 0) { leashCarrySkin = leashLines[0].Skin; leashLines.Clear(); leashCarry = true; }
        else if(leashCarry) { HideMyLeashNow(); leashCarry = false; }
        leashReachTo = 0;
        SlipLeashes();                                  // (off pairs' leashes on your side at once - whatever theirs does)
        letGoCount++;                                   // (sent: pairs' hands on you let go)
        letGoUntil = DateTime.UtcNow.AddSeconds(2);     // (not walking with anyone meanwhile)
        Log.Warning($"[let go] let go of everything ({why})");
    }
}
