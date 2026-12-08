using System;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using Dalamud.Hooking;
using Dalamud.Game.ClientState.Objects.Types;
using CharacterStruct = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace GrabbySlappy;

// Walking with a pair who leads you by the hand (opt-in: "Walk with a pair who leads me"): their plugin sends the spot
// beside them (or in front, face to face) and how they move; yours walks you there - through the game's own movement
// input, the very thing your keys / stick feed (what navigation plugins use): never a position set, nothing sped up.
// Any key or stick of yours takes over at once (and for a couple of seconds after).
public sealed partial class Plugin {
    private sealed class LeadInfo {
        public Vector3 Spot;            // where they want you (world)
        public Vector2 Velocity;        // how they move (world XZ, per second)
        public bool Walking;            // walking, not running
        public bool Jumping;            // jumping (you jump with them)
        public float Facing = float.NaN; // the way they face (radians) - you face the same way (or them, face to face)
        public bool FaceToFace;
        public bool Calling;            // they hold their hold hands key: come over to their side (hands not joined yet)
        public string To = string.Empty; // who it's for (their ident)
        public bool Turning;            // turning on the spot (you turn with them, by as much)
        public bool Moving;             // walking / running (not just standing there)
        public bool Led;                // they're leading you off (not just holding your hand standing)
        public ushort Anim;             // their own movement animation now (a walk, run, strafe - 0: none)
        public float DrawnFacing = float.NaN;   // the way their model's drawn facing (turned from their facing in a diagonal strafe)
        public Vector3 Leader = new(float.NaN);   // where they are (on their screen) - you show them there, against you
        public DateTime At;
    }

    // the game's movement input: summed left / forward / turn (what the keys / stick give), worked out each frame
    private unsafe delegate void RmiWalkDelegate(void* self, float* sumLeft, float* sumForward, float* sumTurnLeft, byte* haveBackwardOrStrafe, byte* a6, byte bAdditiveUnk);
    private unsafe delegate byte RmiWalkIsInputEnabled(void* self);
    private const string RmiWalkSignature = "E8 ?? ?? ?? ?? 80 7B 3E 00 48 8D 3D";
    private const string RmiInputEnabled1Signature = "E8 ?? ?? ?? ?? 84 C0 75 10 38 43 3C";
    private const string RmiInputEnabled2Signature = "E8 ?? ?? ?? ?? 84 C0 75 03 88 47 3F";
    private Hook<RmiWalkDelegate>? walkHook;
    private RmiWalkIsInputEnabled? walkInput1, walkInput2;
    private string walkProblem = string.Empty;

    private Vector3? walkTarget;        // where to walk to now (world) - null: nothing to do
    private bool walkTargetWalking;
    private float walkFacing = float.NaN;   // keep facing this way while walking (strafing / backpedalling) - NaN: turn to run as usual
    private DateTime facingSaidAt;
    private DateTime userMovedAt;
    private bool walkSaid, steerSaid, blockedSaid, leadWasJumping, walkArrived, userInputWas;
    private DateTime userInputFrom, copyRetryAt;
    private bool heldSaid, mouseWalk, autoRunning;
    private DateTime additiveSaidAt, additiveLastAt, additiveFrom;
    private bool additiveWas;
    private float? turnOffset;   // turning on the spot with them: how you faced against them when it started
    private DateTime lastSteeredAt, stuckSince, lastJumpAt;
    private Vector3 stuckFrom;
    private int stuckJumps;
    private bool softJump;   // jumping to get up something (StuckJump): walking pace till landed
    private DateTime? softJumpAt;   // (slowed down to a walk first - then the jump)
    private string softJumpWhy = string.Empty;

    private enum JumpKind { None, Short, Long }
    private float longJumpReach = 3.5f;          // how far a running jump goes (measured as you jump, flat ones)
    private Vector3? jumpFrom;                   // (where the jump being measured took off)
    private bool jumpFromRunning;

    /// <summary>The ground height under a spot (the game's collision, straight down from above) - null: none near (a hole / a drop).</summary>
    private static unsafe float? GroundAt(Vector3 spot, float around) {
        var origin = new Vector3(spot.X, around + 3, spot.Z);
        if(!FFXIVClientStructs.FFXIV.Common.Component.BGCollision.BGCollisionModule.RaycastMaterialFilter(origin, new Vector3(0, -1, 0), out var hit, 8)) return null;
        return hit.Point.Y;
    }

    /// <summary>On the way to the point: a ledge right in front (a short hop up it) - or a gap with ground past it
    /// a running jump reaches (a long jump, from the edge)?</summary>
    private JumpKind PlanJump(Vector3 me, Vector3 target, out string why) {
        why = string.Empty;
        var way = target - me;
        way.Y = 0;
        var distance = way.Length();
        if(distance < 0.3f) return JumpKind.None;
        way /= distance;
        // a ledge right in front (~0.45 m - only once you're at the edge): a short hop up
        var near = GroundAt(me + way * MathF.Min(distance, 0.45f), me.Y);
        if(near is { } ground && ground - me.Y is > 0.5f and < 2.6f) { why = $"a ledge {ground - me.Y:0.0} m up right in front - short hop"; return JumpKind.Short; }
        // a gap: no ground (or far below) - and past it, ground again: jump from the edge, if a running jump gets there
        var gapStart = -1f;
        for(var d = 0.3f; d <= MathF.Min(distance + 0.6f, 6f); d += 0.3f) {
            var g = GroundAt(me + way * d, me.Y);
            var hole = g is not { } at || at < me.Y - 1.2f;
            if(gapStart < 0) {
                if(hole) gapStart = d;
                else if(d > 0.7f) return JumpKind.None;   // (solid ground right ahead: no gap here yet)
                continue;
            }
            if(hole || g!.Value - me.Y > 1.5f) continue;
            // ground again d ahead
            if(gapStart > 0.7f) return JumpKind.None;                  // (the edge isn't here yet: keep running)
            if(d > longJumpReach * 0.95f) { why = string.Empty; return JumpKind.None; }   // (too far to make it)
            why = $"a {d - gapStart:0.0} m gap - running jump to land {d:0.0} m ahead (reach {longJumpReach:0.0} m)";
            return JumpKind.Long;
        }
        return JumpKind.None;
    }

    /// <summary>A jump landed: how far a running one went (flat ones only) - so gaps are judged by your real reach.</summary>
    private unsafe void MeasureJump(Vector3 me, bool jumping) {
        if(jumpFrom is not { } from) return;
        if(jumping || (DateTime.UtcNow - lastJumpAt).TotalSeconds < 0.3) return;
        jumpFrom = null;
        if(!jumpFromRunning || MathF.Abs(me.Y - from.Y) > 0.5f) return;
        var went = FlatDistance(me, from);
        if(went is < 1f or > 8f) return;
        longJumpReach = longJumpReach * 0.6f + went * 0.4f;
        Log.Warning($"[walk] running jump went {went:0.0} m - reach now {longJumpReach:0.0} m");
    }

    private void StartWalkHook() {
        try {
            walkInput1 = Marshal.GetDelegateForFunctionPointer<RmiWalkIsInputEnabled>(Scanner.ScanText(RmiInputEnabled1Signature));
            walkInput2 = Marshal.GetDelegateForFunctionPointer<RmiWalkIsInputEnabled>(Scanner.ScanText(RmiInputEnabled2Signature));
            unsafe { walkHook = Interop.HookFromSignature<RmiWalkDelegate>(RmiWalkSignature, WalkDetour); }
            walkHook.Enable();
        } catch(Exception ex) {
            walkProblem = "Couldn't find the game's movement input (a game update may have moved it) - walking with a pair is off.";
            Log.Error(ex, "Movement input hook failed.");
        }
    }

    private void StopWalkHook() {
        walkHook?.Disable();
        walkHook?.Dispose();
        EndSelfShown();
        walkHook = null;
    }

    private unsafe void WalkDetour(void* self, float* sumLeft, float* sumForward, float* sumTurnLeft, byte* haveBackwardOrStrafe, byte* a6, byte bAdditiveUnk) {
        // (the second, "additive" pass: what it adds - your both-mouse-buttons walk, it seems - is seen against what it had before)
        float preLeft = *sumLeft, preForward = *sumForward, preTurn = *sumTurnLeft;
        walkHook!.Original(self, sumLeft, sumForward, sumTurnLeft, haveBackwardOrStrafe, a6, bAdditiveUnk);
        try {
            // (on a pair's leash: you don't move yourself - auto-run / the mouse walk's pass undone too)
            if(bAdditiveUnk != 0 && (leashedByPair || carriedLocked)) { *sumLeft = preLeft; *sumForward = preForward; *sumTurnLeft = preTurn; return; }
            if(bAdditiveUnk != 0) {
                var added = *sumLeft != preLeft || *sumForward != preForward || *sumTurnLeft != preTurn;
                if(added && (DateTime.UtcNow - additiveSaidAt).TotalSeconds > 2) {
                    additiveSaidAt = DateTime.UtcNow;
                    Log.Warning($"[walk] additive pass: before (forward {preForward:0.00} left {preLeft:0.00} turn {preTurn:0.00}) after (forward {*sumForward:0.00} left {*sumLeft:0.00} turn {*sumTurnLeft:0.00}) - mouse walk {mouseWalk}, auto-run {autoRunning}");
                }
                // what this pass adds is yours too (auto-run comes through here - the game's own "is auto-running" didn't
                // say so): turned on - you take the lead; on from before they took the lead - let go of while you follow
                var addsNow = MathF.Abs(*sumLeft - preLeft) > 0.01f || MathF.Abs(*sumForward - preForward) > 0.01f || MathF.Abs(*sumTurnLeft - preTurn) > 0.01f;
                if(addsNow) additiveLastAt = DateTime.UtcNow;
                // (on: added in the last half second - it needn't add every frame)
                var addingOn = (DateTime.UtcNow - additiveLastAt).TotalSeconds < 0.5;
                if(addingOn && !additiveWas) {
                    additiveFrom = DateTime.UtcNow;
                    if(!onPairLeash) ClaimLead();
                    if(followingPair) Log.Warning($"[lead] you started moving (auto-run / mouse: forward {*sumForward - preForward:0.00}) - you take the lead");
                }
                additiveWas = addingOn;
                var letGo = followingPair && ((addingOn && additiveFrom < followingSince) || (userInputWas && userInputFrom < followingSince));
                if(followingPair && addsNow && (DateTime.UtcNow - additiveSaidAt).TotalSeconds > 1) {
                    additiveSaidAt = DateTime.UtcNow;
                    Log.Warning($"[walk] following - the additive pass adds (forward {*sumForward - preForward:0.00} left {*sumLeft - preLeft:0.00}) - {(letGo ? "let go of" : "kept")}");
                }
                if(addsNow && letGo) { *sumLeft = preLeft; *sumForward = preForward; *sumTurnLeft = preTurn; }
                return;
            }
            // yours first: any key / stick of yours takes over
            // (keys, auto-run, a stick: the game's own movement input, in the main pass)
            // (both mouse buttons held in the game: the game's own walk forward - read straight from the mouse, as it may
            // only come through in the additive pass)
            mouseWalk = (GetAsyncKeyState(0x01) & 0x8000) != 0 && (GetAsyncKeyState(0x02) & 0x8000) != 0 && GameInFront();
            // (auto-run on: yours too - it comes through the additive pass, so it's asked of the game straight)
            autoRunning = FFXIVClientStructs.FFXIV.Client.Game.Control.InputManager.IsAutoRunning();
            // (walking over to grab someone: the mouse held down and dragged turns you / the camera - that isn't you moving
            // yourself; only walking keys / stick / auto-run are)
            var approaching = press is { Approaching: true };
            var userInput = *sumLeft != 0 || *sumForward != 0 || (*sumTurnLeft != 0 && !approaching) || (mouseWalk && !approaching) || autoRunning;
            // on a pair's leash: your keys / stick / auto-run don't move you (they lead - let go of all frees you)
            if(leashedByPair || carriedLocked) {
                if(userInput && !leashedSaid) { leashedSaid = true; Log.Warning("[leash] on a pair's leash - your movement is theirs (let go of all to slip off)"); }
                *sumLeft = 0; *sumForward = 0; *sumTurnLeft = 0;
                userInput = false;
            } else leashedSaid = false;
            {
                if(userInput && !userInputWas) {   // (a press: you take the lead - not on a leash)
                    userInputFrom = DateTime.UtcNow;
                    if(!onPairLeash) ClaimLead();
                    if(followingPair) Log.Warning($"[lead] you pressed (forward {*sumForward:0.00} left {*sumLeft:0.00} turn {*sumTurnLeft:0.00}, both mouse buttons {mouseWalk}, auto-run {autoRunning}) - you take the lead");
                }
                userInputWas = userInput;
            }
            if(userInput) gameFollowStopFrames = 0;   // (you moved yourself: that stopped it anyway)
            else if(gameFollowStopFrames > 0) {
                gameFollowStopFrames--;
                *sumForward = 1f;
                if(gameFollowStopFrames == 0) Log.Warning("[walk] a step taken - that stops the game's /follow");
                return;
            }
            if(userInput) {
                // following a pair, with keys / auto-run held from before they took the lead: let go of - you walk after them
                if(followingPair && userInputFrom < followingSince) {
                    *sumLeft = 0; *sumForward = 0; *sumTurnLeft = 0;
                    if(!heldSaid) { heldSaid = true; Log.Warning("[lead] they took the lead - your held movement is let go of (press again to lead)"); }
                }
                else { userMovedAt = DateTime.UtcNow; return; }
            }
            else heldSaid = false;
            // (your keys / stick just now: a moment before steering again - short, so after getting yourself unstuck you
            // set off with them at once)
            if(walkTarget is not { } target || (DateTime.UtcNow - userMovedAt).TotalSeconds < 0.5) {
                if(approaching && (DateTime.UtcNow - approachWhyAt).TotalSeconds > 1) { approachWhyAt = DateTime.UtcNow; Log.Warning($"[hands] walking over: not steering ({(walkTarget == null ? "no target" : "you moved just now")})"); }
                return;
            }
            // (only where the game itself would read movement input now)
            if(walkInput1 == null || walkInput2 == null || walkInput1(self) == 0 || walkInput2(self) == 0) {
                if(!blockedSaid || (approaching && (DateTime.UtcNow - approachWhyAt).TotalSeconds > 1)) { blockedSaid = true; approachWhyAt = DateTime.UtcNow; Log.Warning("[walk] the game isn't taking movement input now"); }
                return;
            }
            blockedSaid = false;
            if(Objects.LocalPlayer is not { } me) return;
            var facing = walkFacing;
            float arriveWithin = 0.15f, leaveBeyond = 0.45f;
            var to = target - me.Position;
            to.Y = 0;
            var distance = to.Length();
            // there (and staying put till it's a bit further again - no stop-start shuffling on the spot)
            if(distance < arriveWithin) walkArrived = true;
            else if(distance > leaveBeyond) walkArrived = false;
            if(walkArrived || distance < arriveWithin) {
                // standing: only turning (they turn on the spot - you turn with them)
                if(!float.IsNaN(facing)) {
                    var stand = WrapPi(facing - me.Rotation);
                    if(MathF.Abs(stand) > 0.05f) {
                        *sumTurnLeft = Math.Clamp(stand * 3f, -1f, 1f);
                        if((DateTime.UtcNow - facingSaidAt).TotalSeconds > 1) {
                            facingSaidAt = DateTime.UtcNow;
                            Log.Warning($"[walk] turning on the spot: face {facing * 57.3f:0} now {me.Rotation * 57.3f:0} (turn {*sumTurnLeft:0.00})");
                        }
                    }
                }
                return;
            }
            // the way to go, against the way you face (or, with "legacy" movement, the way the camera looks)
            var heading = MathF.Atan2(to.X, to.Z);
            var reference = me.Rotation;
            if((LegacyMovement() || FirstPersonCamera()) && (CameraLookYaw() ?? CameraYaw(me.Position)) is { } cameraYaw) reference = cameraYaw;
            var relative = heading - reference;
            // (walking pace: half the stick; running, or catching up from further off: all of it)
            var amount = 1f;   // (walk / run: the game's own walk toggle, matched to theirs)
            // a jump to get up something - the short hop up, not the running long jump past it: stand still a moment,
            // then jump with just a tap forward (~0.12 s) and no more input till landed
            if(softJump) {
                if(softJumpAt != null || (DateTime.UtcNow - lastJumpAt).TotalSeconds > 0.12) { lastSteeredAt = DateTime.UtcNow; return; }
                amount = 1f;
            }
            *sumLeft = MathF.Sin(relative) * amount;
            *sumForward = MathF.Cos(relative) * amount;
            // keeping a facing: the game told it's a backpedal / strafe (it doesn't turn you to run), and turned toward the facing -
            // unless the way to go is well behind that facing and not close: a backpedal / sidestep is slow, and fell further and
            // further behind (they turned round and walked off) - then just turn and go, facing again once caught up
            var offFacing = float.IsNaN(facing) ? 0 : MathF.Abs(WrapPi(heading - facing));
            if(!float.IsNaN(facing) && offFacing > 1.75f && distance > 1.2f) {
                if((DateTime.UtcNow - facingSaidAt).TotalSeconds > 1) {
                    facingSaidAt = DateTime.UtcNow;
                    Log.Warning($"[walk] {distance:0.0} m to go, {offFacing * 57.3f:0} off the facing - turning to go (not backpedalling)");
                }
            } else if(!float.IsNaN(facing)) {
                var turn = WrapPi(facing - me.Rotation);
                // (first person: you face where the camera looks - it's the camera that's turned instead, below)
                *sumTurnLeft = FirstPersonCamera() ? 0 : MathF.Abs(turn) > 0.03f ? Math.Clamp(turn * 3f, -1f, 1f) : 0;
                if(MathF.Cos(relative) < 0.95f) *haveBackwardOrStrafe = 1;
                if((DateTime.UtcNow - facingSaidAt).TotalSeconds > 1) {
                    facingSaidAt = DateTime.UtcNow;
                    Log.Warning($"[walk] keep facing: face {facing * 57.3f:0} now {me.Rotation * 57.3f:0} (turn {*sumTurnLeft:0.00}), going {relative * 57.3f:0} off it, " +
                        $"left {*sumLeft:0.00} forward {*sumForward:0.00} strafe/back {*haveBackwardOrStrafe}");
                }
            }
            lastSteeredAt = DateTime.UtcNow;
            if(!steerSaid) { steerSaid = true; Log.Warning($"[walk] steering: {distance:0.0} m to go, left {*sumLeft:0.00} forward {*sumForward:0.00} (legacy {LegacyMovement()})"); }
        } catch(Exception ex) {
            Log.Error(ex, "Walking with a pair failed - off till reloaded.");
            walkProblem = "Walking with a pair failed and was switched off - reload the plugin to try again. See /xllog.";
            walkTarget = null;
            leashedByPair = false;
            walkHook?.Disable();
        }
    }

    // ---- which way the camera looks (legacy movement goes by it). Worked out from where the camera sits against you
    // when it's well back - zoomed right in / first person that's next to nothing (the walking went all over): then from
    // the camera's own turn, which way round that goes learned while it was back
    private int cameraYawMode;            // 0: not learned yet; 1..4: how the camera's turn maps to a facing
    private int cameraYawVotes, cameraYawVote;

    private static float YawFromCamera(int mode, float dirH) => mode switch {
        1 => WrapPi(dirH + MathF.PI), 2 => WrapPi(MathF.PI - dirH), 3 => WrapPi(dirH), _ => WrapPi(-dirH),
    };

    private unsafe float? CameraYaw(Vector3 me) {
        var manager = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager.Instance();
        var gameCamera = manager != null ? manager->GetActiveCamera() : null;
        float? fromPlace = null;
        if(CameraPosition(out var camera)) {
            var look = me - camera;
            if(look.X * look.X + look.Z * look.Z > 1f) fromPlace = MathF.Atan2(look.X, look.Z);   // (back a metre or more)
        }
        if(gameCamera == null) return fromPlace;
        var dirH = gameCamera->DirH;
        if(fromPlace is { } seen) {
            // (learning which way round the camera's turn goes, while it can be checked)
            var match = 0;
            for(var mode = 1; mode <= 4; mode++) if(MathF.Abs(WrapPi(YawFromCamera(mode, dirH) - seen)) < 0.12f) { match = mode; break; }
            if(match != 0) {
                if(match == cameraYawVote) cameraYawVotes++; else { cameraYawVote = match; cameraYawVotes = 1; }
                if(cameraYawVotes >= 10 && cameraYawMode != match) { cameraYawMode = match; Log.Warning($"[walk] camera facing learned (way {match})"); }
            }
            return seen;
        }
        return YawFromCamera(cameraYawMode != 0 ? cameraYawMode : 1, dirH);
    }

    /// <summary>Which way the camera looks (the drawing camera: from where it is to what it looks at) - right however
    /// far back it is, first person too (where the camera's own turn means something else - you walked backwards).</summary>
    private static unsafe float? CameraLookYaw() {
        var manager = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager.Instance();
        if(manager == null || manager->CurrentCamera == null) return null;
        var camera = manager->CurrentCamera;
        var from = ((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object*)camera)->Position;
        var look = (Vector3)camera->LookAtVector - (Vector3)from;
        if(!float.IsFinite(look.X) || !float.IsFinite(look.Z) || look.X * look.X + look.Z * look.Z < 1e-6f) return null;
        return MathF.Atan2(look.X, look.Z);
    }

    // ---- first person, following: you face where the camera looks, so to face the way the one leading you does, the
    // camera is turned there (gently - and not while you move it or yourself)
    private int firstPersonWay, firstPersonWayVote, firstPersonWayVotes;

    private unsafe void TurnFirstPersonCamera() {
        if(!followingPair || walkTarget == null || float.IsNaN(walkFacing) || !FirstPersonCamera()) return;
        if((DateTime.UtcNow - userMovedAt).TotalSeconds < 0.5) return;
        if((GetAsyncKeyState(0x01) & 0x8000) != 0 || (GetAsyncKeyState(0x02) & 0x8000) != 0) return;   // (you're turning it)
        var manager = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager.Instance();
        var gameCamera = manager != null ? manager->GetActiveCamera() : null;
        if(gameCamera == null || CameraLookYaw() is not { } look) return;
        // (which way round the camera's turn goes, here in first person: seen from where it looks)
        var match = 0;
        for(var way = 1; way <= 4; way++) if(MathF.Abs(WrapPi(YawFromCamera(way, gameCamera->DirH) - look)) < 0.1f) { match = way; break; }
        if(match != 0) {
            if(match == firstPersonWayVote) firstPersonWayVotes++; else { firstPersonWayVote = match; firstPersonWayVotes = 1; }
            if(firstPersonWayVotes >= 5) firstPersonWay = match;
        }
        if(firstPersonWay == 0) return;
        var dt = Math.Clamp(Dalamud.Bindings.ImGui.ImGui.GetIO().DeltaTime, 0.001f, 0.1f);
        var off = WrapPi(walkFacing - look);
        if(MathF.Abs(off) < 0.02f) return;
        var want = WrapPi(look + off * (1 - MathF.Exp(-dt * 6)));
        gameCamera->DirH = firstPersonWay switch {
            1 => WrapPi(want - MathF.PI), 2 => WrapPi(MathF.PI - want), 3 => want, _ => WrapPi(-want),
        };
    }

    private static unsafe bool FirstPersonCamera() {
        var manager = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager.Instance();
        var gameCamera = manager != null ? manager->GetActiveCamera() : null;
        return gameCamera != null && gameCamera->ControlMode is FFXIVClientStructs.FFXIV.Client.Game.CameraControlMode.FirstPerson
            or FFXIVClientStructs.FFXIV.Client.Game.CameraControlMode.LockonFirstPerson or FFXIVClientStructs.FFXIV.Client.Game.CameraControlMode.FirstPersonUnk;
    }

    // ---- following (or the phone out) with "legacy" movement on: switched to standard for the while (legacy moves you by
    // the camera - zoomed in / first person / looking away, following went all over), put back once you're done
    private DateTime notFollowingSince;

    private void ForceStandardMovement(bool following) {
        following |= phoneUp;   // (the phone out: standard too - legacy turns you to the camera, the selfie camera with you)
        following |= FightActive;   // (a fight: standard too - you back off still facing them, instead of turning your back)
        try {
            if(following) {
                notFollowingSince = default;
                if(!config.LegacyWasOn && LegacyMovement()) {
                    config.LegacyWasOn = true;   // (saved: put back even if the game closes meanwhile)
                    Save();
                    GameConfig.UiControl.Set("MoveMode", 0u);
                    Log.Warning("[walk] following / phone: legacy movement switched to standard for the while");
                }
                return;
            }
            if(!config.LegacyWasOn) return;
            // (a moment not following first - a lead swap back and forth doesn't flip it each time)
            if(notFollowingSince == default) { notFollowingSince = DateTime.UtcNow; return; }
            if((DateTime.UtcNow - notFollowingSince).TotalSeconds < 1.5) return;
            RestoreLegacyMovement();
        } catch(Exception ex) { Log.Warning(ex, "Couldn't switch the movement setting."); }
    }

    /// <summary>Legacy movement back on, if we switched it off for following.</summary>
    private void RestoreLegacyMovement() {
        if(!config.LegacyWasOn) return;
        try { GameConfig.UiControl.Set("MoveMode", 1u); } catch(Exception) { return; }
        config.LegacyWasOn = false;
        Save();
        Log.Warning("[walk] not following / phone away: legacy movement back on");
    }

    /// <summary>The game's "legacy" movement setting (keys move you the way the camera looks).</summary>
    private static bool LegacyMovement() {
        try { return GameConfig.UiControl.TryGet("MoveMode", out uint mode) && mode == 1; } catch { return false; }
    }

    /// <summary>Every frame: a pair leading you by the hand (and saying where): walk there.</summary>
    /// <summary>Where the one leading you is by the game (not by what they send): their real character's place - held on
    /// your screen, where the game would have had them.</summary>
    private unsafe Vector3? LeaderReallyAt(nint owner) {
        var real = PairOfCopy(owner) is var r and not 0 ? r : owner;
        if(real == 0 || !ObjectAlive(real)) return null;
        lock(heldLock) if(held.TryGetValue(real, out var h)) return h.ServerAt;
        var at = (Vector3)((GameObjectStruct*)real)->Position;
        return float.IsFinite(at.X) && float.IsFinite(at.Y) && float.IsFinite(at.Z) ? at : null;
    }

    private bool VanillaFollowOn => config.VanillaFollow && IsDev();
    private bool LeashPlaceNowOn => config.LeashPlaceNow && IsDev();
    private bool statOnLeash, statHoldingHand;
    private volatile bool carriedLocked;   // (carried by a pair: your keys don't move you - whatever way you'd follow them)
    private bool carryingStandard;
    private volatile bool leashedByPair;   // (you're on a pair's leash - accepted: they move you, you don't)
    private volatile bool onPairLeash;     // (on a pair's leash at all - with the game's /follow your keys still work, but don't take the lead)
    private bool leashedSaid;

    private unsafe void UpdateWalkWithPair() {
        SelfShownTick();
        HoldPoseTick();
        LateHandsTick();
        {
            // (a leash in free mode: you're on it, but it doesn't move you or take your keys)
            bool onLeash = false, onAnyLeash = false;
            if(Objects.LocalPlayer is { } leashedMe)
                foreach(var remote in remotes.Values)
                    if(remote.Owner != 0) foreach(var line in remote.LeashLines) if(line.Actor == leashedMe.Address) { onAnyLeash = true; if(remote.LeashMode != 2) onLeash = true; }
            if(carriedByOwner != 0) onLeash = true;
            carriedLocked = carriedByOwner != 0 && config.Enabled && !Client.IsGPosing && !NoFollowHere;   // (carried: moved by the one carrying you, like on a leash - Carry.cs)
            if(onAnyLeash && !statOnLeash) Count(ref config.StatTimesLeashed);
            statOnLeash = onAnyLeash;
            leashedByPair = onLeash && config.Enabled && !Client.IsGPosing && !VanillaFollowOn && !NoFollowHere;
            onPairLeash = onLeash && config.Enabled && !Client.IsGPosing && !NoFollowHere;
        }
        // holding someone's hand: you slow-walk (your walk toggle on - put back as it was once you let go)
        var holdingHand = false;
        if(Objects.LocalPlayer is { } holder)
            foreach(var h in hands)
                if(h is { Releasing: false } && ZoneDef.All[h.Zone].Kind == ZoneKind.Hand && h.Actor != holder.Address) holdingHand = true;
        if(Objects.LocalPlayer is { } heldBy)
            foreach(var remote in remotes.Values) if(HoldsMyHand(remote, heldBy.Address)) holdingHand = true;
        if(holdingHand && !statHoldingHand) Count(ref config.StatHandsHeld);
        statHoldingHand = holdingHand;
        SaveStats();
        if(holdHandsDown) holdingHand = true;   // (the hold hands key held: slow-walking at once)
        FreeCamOffWhileHoldingHands(holdingHand);
        // (a player on your leash: slow-walking too, like holding a hand - only minions / NPCs on it: you can run)
        var leashing = false;
        if(!LeashFree) foreach(var line in leashLines) if(ObjectAlive(line.Actor) && IsPlayer(line.Actor)) { leashing = true; break; }   // (free mode: no slow walk)
        // (carrying someone: slow-walking too - and on standard movement, like the one being led; Carry.cs)
        var carrying = CarryingNow;
        carryingStandard = carrying;
        LeaderWalkToggle((holdingHand || leashing || carrying) && config.WalkWhenHolding && !followingPair);   // (following: their walk / a catch-up run)
        walkTarget = null;
        walkFacing = float.NaN;
        // (not walking anywhere any more: no hop waiting)
        if((DateTime.UtcNow - lastSteeredAt).TotalSeconds > 0.5) { softJump = false; softJumpAt = null; }
        // (a duty / PvP: nothing walks you anywhere)
        if(NoFollowHere) { WalkWhy("in a duty / PvP - nobody leads you here"); return; }
        if(UpdateClickMove()) { StuckJump(true); return; }
        if(UpdateGrabApproach()) return;
        if(!config.WalkWithPair || walkHook == null || Client.IsGPosing || SelfRiding() || Objects.LocalPlayer is not { } self) {
            WalkWhy(!config.WalkWithPair ? "off in settings" : walkHook == null ? "no movement hook" : "gpose / riding / not logged in");
            return;
        }
        PutTargetBack();
        var why = "no pair is leading you";
        // (just let go of everything: walking with nobody for a moment, till their hands have let go too)
        var lettingGo = DateTime.UtcNow < letGoUntil;
        if(lettingGo) why = "let go of everything";
        foreach(var remote in remotes.Values) {
            if(lettingGo) break;
            if(remote.Lead is not { } lead) continue;
            if(remote.Owner == 0) { why = "a pair sends where to walk, but they aren't around here"; continue; }
            var holdsMine = false;
            foreach(var h in remote.Hands)
                if(h is { Releasing: false } && ZoneDef.All[h.Zone].Kind == ZoneKind.Hand && h.Actor == self.Address) holdsMine = true;
            // (hands joined - or were a moment ago: a hand swap / re-grip on either side takes a moment, and the walk
            // carries on through it rather than stopping and dropping their copy back to where they really are)
            // (or they're calling you over with their hold hands key - whitelisted only)
            var calling = lead.Calling && HandsAgreed(remote);
            if(LeashedBy(remote.Owner)) holdsMine = true;   // (on their leash - accepted: LeashConsent.cs)
            if(holdsMine || IHoldHandOf(remote.Owner)) remote.JoinedAt = DateTime.UtcNow;
            else if(!calling && (DateTime.UtcNow - remote.JoinedAt).TotalSeconds > 1.5) { why = "they send where to walk, but your hands aren't joined here"; continue; }
            if(!WalkAgreed(remote)) { why = "hand holding / the leash not accepted yet"; continue; }
            if(!calling && ILead(remote)) { why = "you lead (you pressed a movement key last)"; continue; }
            // (too far for a hand to be held: not this)
            // (fallen behind - a backpedal, a strafe, a wall: still following, running to catch up; only really far is it off -
            // the leader lets go of one stuck that far anyway)
            if(LeaderReallyAt(remote.Owner) is { } leaderAt && Vector3.Distance(leaderAt, lead.Spot) > 12) { why = "their spot for you is far from where they are"; continue; }
            if(Vector3.Distance(self.Position, lead.Spot) > 20) { why = $"their spot for you is {Vector3.Distance(self.Position, lead.Spot):0.0} m away (over 20)"; continue; }
            WalkWhy("walking with them");
            // ("Delayed random following": what they sent a moment ago - all of it - FollowNatural.cs)
            if(FollowLateOn) lead = LateLead(remote.Owner, lead);
            if(!followingPair || remote.ClaimAt > followingSince) followingSince = remote.ClaimAt == default ? DateTime.UtcNow : remote.ClaimAt;
            followingPair = true;
            followedOwner = remote.Owner;
            ForceStandardMovement(true);
            // the one leading you: a copy of them walking with you, placed as they see themselves against you (smooth -
            // no network steps); standing (holding your hand in an emote, say) or copies off: the real one, nudged
            // (the game's /follow: their real character must stay where the server has them - it's what /follow walks to -
            // so never held / swapped for a copy then; only drawn beside you)
            // ("Stay in their hand on my screen": you're drawn at your spot beside them - and they against that - FollowDrawn.cs)
            var shownAt = self.Position;
            if((config.PairCopies || config.RealPairs) && lead.Led && !VanillaFollowOn) { ShowLeader(0, null, default); LeaderCopy(remote.Owner, lead, shownAt); }
            else { EndLeaderCopy(); ShowLeader(remote.Owner, lead, shownAt); }
            // a walk with them - a run only to catch up: from 3 m behind till back within 1.5 m
            var behind = FlatDistance(lead.Spot, self.Position);
            if(behind > 3f) catchingUp = true; else if(behind < 1.5f) catchingUp = false;
            MatchWalkToggle(!catchingUp);
            // your own choice: the game's /follow walks you after them - nothing steered here
            if(VanillaFollowOn) {
                WalkWhy("following them with the game's /follow");
                FollowWithGame(remote.Owner, lead, self);
                if(lead.Jumping && !leadWasJumping) Jump("your pair jumped - jumping with them");
                leadWasJumping = lead.Jumping;
                if(!walkSaid) { walkSaid = true; CloneSay("following the pair who leads you (the game's /follow)"); }
                return;
            }
            StopGameFollow("walking with them the plugin's way now");
            // a little ahead of where they want you, by how they move (what's sent is a moment old)
            walkTarget = FollowTrail(lead, self.Position);
            walkTargetWalking = lead.Walking;
            // face the way they do (face to face: them) - strafing / backpedalling along, not turning to run
            var leadFacing = lead.Facing;
            if(config.MatchFacing && !float.IsNaN(leadFacing)) walkFacing = WrapPi(leadFacing + (lead.FaceToFace ? MathF.PI : 0));
            // they turn on the spot: you turn with them, by as much (however you faced against them, you still do)
            if(lead.Turning && !lead.Moving && !float.IsNaN(leadFacing)) {
                turnOffset ??= WrapPi(self.Rotation - leadFacing);
                walkFacing = WrapPi(leadFacing + turnOffset.Value);
            } else turnOffset = null;
            // they jumped: you jump too (the game's own Jump - as if you'd pressed it)
            if(lead.Jumping && !leadWasJumping) Jump("your pair jumped - jumping with them");
            leadWasJumping = lead.Jumping;
            StuckJump(false);
            SettleRemember(remote.Owner, lead, walkFacing, !catchingUp);
            if(!walkSaid) { walkSaid = true; CloneSay("walking with the pair who leads you by the hand"); }
            return;
        }
        // let go of: not stopped dead wherever you'd got to - on to your place beside them, facing as they do (FollowNatural.cs)
        if(SettleStep(self.Position, self.Rotation, followingPair)) {
            followingPair = false;
            followedOwner = 0;
            StopGameFollow(why);
            leadWasJumping = false;
            turnOffset = null;
            pairTrail.Clear();
            WalkWhy("let go of - stepping to your place beside them");
            ShowLeader(0, null, default);
            EndLeaderCopy();
            MatchWalkToggle(settleWalk);
            return;
        }
        walkSaid = false;
        followingPair = false;
        followedOwner = 0;
        StopGameFollow(why);
        ForceStandardMovement(carryingStandard);   // (carrying: standard movement for the while - legacy put back after)
        leadWasJumping = false;
        turnOffset = null;
        pairTrail.Clear();
        WalkWhy(why);
        ShowLeader(0, null, default);
        EndLeaderCopy();
        // (not following: holding hands, it's the walk from above; else yours back)
        if(!((holdingHand || leashing || carrying) && config.WalkWhenHolding)) MatchWalkToggle(null);
    }

    // ---- the game's own /follow (your choice in settings): started once they walk off, again if it's dropped (you moved
    // yourself on a leash, a corner it gave up at); stopped by one frame of a step when nobody leads you any more
    private nint gameFollowing;
    private DateTime gameFollowAskedAt, gameFollowStillSince;
    private Vector3 gameFollowStillAt;
    private volatile int gameFollowStopFrames;
    private (IGameObject? Was, nint Leader, DateTime At)? gameFollowTargetBack;

    private unsafe void FollowWithGame(nint leader, LeadInfo lead, IGameObject self) {
        var now = DateTime.UtcNow;
        var them = (GameObjectStruct*)leader;
        var off = FlatDistance((Vector3)them->Position, self.Position);
        if(Vector3.Distance(self.Position, gameFollowStillAt) > 0.3f) { gameFollowStillAt = self.Position; gameFollowStillSince = now; }
        // (you pressing a key just now: a moment before starting it again - on a leash; hand in hand that's you leading)
        var youMoved = (now - userMovedAt).TotalSeconds < 1;
        if(gameFollowing != leader) {
            // (standing hand in hand: nothing yet - once they walk off)
            if(!(lead.Moving || off > 2.5f) || youMoved) return;
            AskGameFollow(leader, "they walk off");
            return;
        }
        // following, but you've stood still while they're off a way: the game's follow dropped - again (not too often)
        var still = (now - gameFollowStillSince).TotalSeconds > 1.5;
        if(still && off > 3f && !youMoved && (now - gameFollowAskedAt).TotalSeconds > 3) AskGameFollow(leader, $"it dropped ({off:0.0} m off, you stood still)");
    }

    private void AskGameFollow(nint leader, string why) {
        IGameObject? them = null;
        foreach(var obj in Objects) if(obj.Address == leader) { them = obj; break; }
        if(them == null) return;
        // (/follow follows the target: theirs for a moment, yours back after - unless you've picked another since)
        var was = Targets.Target;
        if(gameFollowTargetBack == null) gameFollowTargetBack = (was, leader, DateTime.UtcNow);
        Targets.Target = them;
        GameCommand("/follow");
        gameFollowing = leader;
        gameFollowAskedAt = DateTime.UtcNow;
        gameFollowStillSince = DateTime.UtcNow;
        gameFollowStopFrames = 0;
        Log.Warning($"[walk] /follow - {why}");
    }

    private void StopGameFollow(string why) {
        PutTargetBack();
        if(gameFollowing == 0) return;
        gameFollowing = 0;
        // (your keys stopped it already: nothing more)
        if((DateTime.UtcNow - userMovedAt).TotalSeconds < 0.5) { Log.Warning($"[walk] /follow over ({why}) - you moved yourself"); return; }
        gameFollowStopFrames = 1;
        Log.Warning($"[walk] /follow over ({why}) - a step stops it");
    }

    /// <summary>(Every frame) The target /follow took: yours back a moment later.</summary>
    private void PutTargetBack() {
        if(gameFollowTargetBack is not { } back || (DateTime.UtcNow - back.At).TotalSeconds < 0.3) return;
        gameFollowTargetBack = null;
        if(Targets.Target?.Address != back.Leader) return;   // (you've picked something else since: yours)
        Targets.Target = back.Was is { } was && ObjectAlive(was.Address) ? was : null;
    }

    // ---- your screen, being led: the one leading you shown where they see themselves against you (their screen
    // places you beside them - this places them beside you the same way; only where they're drawn)
    private nint shownLeader;
    private Vector3 leaderWritten, leaderWanted, leaderLastReal, followerLastAt;
    private float leaderMapAngle, leaderWrittenFacing;
    private bool leaderMapKnown;
    private int leaderMode, leaderVotes;

    private unsafe void ShowLeader(nint who, LeadInfo? lead, Vector3 me) {
        if(shownLeader != 0 && shownLeader != who) {
            if(ObjectAlive(shownLeader)) ((GameObjectStruct*)shownLeader)->SetDrawOffset(0, 0, 0);
            shownLeader = 0;
            leaderWritten = leaderWanted = Vector3.Zero;
            leaderMapKnown = false; leaderMode = 0; leaderVotes = 0;
        }
        if(who == 0 || lead == null || float.IsNaN(lead.Leader.X)) return;
        shownLeader = who;
        var obj = (GameObjectStruct*)who;
        var real = (Vector3)obj->Position;
        var realDelta = Horizontal(real - leaderLastReal);
        if(realDelta.Length() > 0.6f) realDelta = Vector3.Zero;
        var realStep = realDelta.Length();
        leaderLastReal = real;
        var meDelta = Horizontal(me - followerLastAt);
        if(meDelta.Length() > 0.6f) meDelta = Vector3.Zero;
        followerLastAt = me;
        var dt = Math.Clamp(Dalamud.Bindings.ImGui.ImGui.GetIO().DeltaTime, 0.001f, 0.1f);
        // where they'd stand against you, as they see it
        // (drawn next frame: where you and they will be by then - or they jitter by a frame's step)
        var wanted = (me + meDelta) + (lead.Leader - lead.Spot) - (real + realDelta);
        if(wanted.Length() > (FollowLateOn ? 15f : 3f)) wanted = Vector3.Zero;   // (following late: they're that much ahead by now)
        // (far off: something's wrong - show them where they are)
        leaderWanted = Vector3.Lerp(leaderWanted, wanted, 1 - MathF.Exp(-dt * 25));
        if(!float.IsNaN(lead.Facing)) obj->SetRotation(lead.Facing);
        // which way an offset comes out (as for the ones you lead: plain world directions, or turned with their facing)
        if(Root(who, out var drawnAt, out _, out _)) {
            var shown = Horizontal(drawnAt - real);
            var written = Horizontal(leaderWritten);
            // (only while their real spot stands still - moving under it, drawn and real don't line up; and once it's
            // known which way an offset goes, that's it)
            if(leaderMode == 0 && realStep < 0.02f && written.Length() > 0.1f && shown.Length() > written.Length() * 0.2f) {
                var angle = WrapAngle(MathF.Atan2(shown.X, shown.Z) - MathF.Atan2(written.X, written.Z));
                leaderMapAngle = leaderMapKnown ? leaderMapAngle + WrapAngle(angle - leaderMapAngle) * 0.3f : angle;
                leaderMapKnown = true;
                if(leaderMode == 0) {
                    var vote = MathF.Abs(angle) < 0.35f ? 1 : MathF.Abs(WrapAngle(angle - leaderWrittenFacing)) < 0.35f ? 2 : 0;
                    if(vote != 0 && ++leaderVotes >= 3) leaderMode = vote;
                }
            }
        }
        var facing = float.IsNaN(lead.Facing) ? obj->Rotation : lead.Facing;
        var turnBack = leaderMode == 1 ? 0 : leaderMode == 2 ? facing : leaderMapAngle;
        var write = Vector3.Transform(Horizontal(leaderWanted), Quaternion.CreateFromAxisAngle(Vector3.UnitY, -turnBack));
        write.Y = leaderWanted.Y;
        leaderWrittenFacing = facing;
        obj->SetDrawOffset(write.X, write.Y, write.Z);
        leaderWritten = write;
    }

    // ---- the one leading you, as a copy (like one you lead: placed and animated by your plugin - their mods on it)
    private Vector3 leaderCopyLastMe;
    private Vector3? leaderCopyOffset;

    private unsafe void LeaderCopy(nint owner, LeadInfo lead, Vector3 me) {
        if(float.IsNaN(lead.Leader.X)) return;
        var realLeader = PairOfCopy(owner) is var r and not 0 ? r : owner;
        var dt = Math.Clamp(Dalamud.Bindings.ImGui.ImGui.GetIO().DeltaTime, 0.001f, 0.1f);
        // (what's set now is drawn next frame: where you'll be by then)
        var meStep = Horizontal(me - leaderCopyLastMe);
        if(meStep.Length() > 0.6f) meStep = Vector3.Zero;
        leaderCopyLastMe = me;
        // (where they are against your spot: it comes ~10 times a second, and it changes as they speed up / slow down and
        // turn - used as it comes, the copy jumped with each one: eased in instead, every frame)
        var offset = lead.Leader - lead.Spot;
        // (no further from you than comfortably holding hands - plus a little for the trail / drag behind them)
        var mySide = hands[0] is { Releasing: false } h0 && (h0.Actor == realLeader || h0.Actor == owner) ? 0 : 1;
        var natural = NaturalApart(Objects.LocalPlayer?.Address ?? 0, mySide, realLeader, 1 - mySide);
        var flat = new Vector2(offset.X, offset.Z);
        if(natural < 5 && flat.Length() > natural + 0.35f) {
            flat *= (natural + 0.35f) / flat.Length();
            offset = new Vector3(flat.X, offset.Y, flat.Y);
        }
        if(leaderCopyOffset is not { } eased || Vector3.Distance(eased, offset) > 2f) eased = offset;
        else eased = Vector3.Lerp(eased, offset, 1 - MathF.Exp(-dt * 8));
        leaderCopyOffset = eased;
        var want = me + meStep + eased;
        if(!led.TryGetValue(owner, out var l) && !led.TryGetValue(realLeader, out l)) {
            if(owner != realLeader) return;   // (a copy with nothing leading it: being let go of)
            var obj = (GameObjectStruct*)realLeader;
            l = new LedOne {
                External = true, Side = 1, Apart = 0.7f, BaseApart = 0.7f,
                At = obj->Position, LastReal = obj->Position, Origin = obj->Position,
                StartRotation = obj->Rotation, Facing = obj->Rotation, UsePosition = false,
            };
            led[owner] = l;
            if(config.RealPairs && HoldReal(realLeader)) { l.UsePosition = true; CloneSay($"being led by object {obj->ObjectIndex} - their real character walks with you"); }
            else { CloneSay($"being led by object {obj->ObjectIndex} - a copy of them walks with you"); StartClone(realLeader, true); }
        }
        l.External = true;
        l.Releasing = false;
        // (their copy gone - let go of in a lead swap, a zone, Mare redrawing them: made again)
        var hasCopy = held.ContainsKey(realLeader);
        foreach(var c in npcClones) if(c.Original == realLeader) { hasCopy = true; break; }
        if(!hasCopy && DateTime.UtcNow > copyRetryAt) {
            copyRetryAt = DateTime.UtcNow.AddSeconds(1);
            cloneTried.Remove(realLeader);
            if(config.RealPairs && HoldReal(realLeader)) l.UsePosition = true;
            else {
                CloneSay($"being led by object {((GameObjectStruct*)realLeader)->ObjectIndex} - their copy was missing, making it again");
                StartClone(realLeader, true);
            }
        }
        var before = l.At;
        l.At = new Vector3(want.X, want.Y, want.Z);
        var step = Horizontal(l.At - before) / dt;
        l.Moved = Vector3.Lerp(l.Moved, step, 1 - MathF.Exp(-dt * 10));
        l.FaceToFace = lead.FaceToFace;
        l.MimicAnim = lead.FaceToFace ? (ushort)0 : lead.Anim;   // (their movement animation, as the game plays it for them)
        // the way they face (as their model's drawn, moving) - turned to smoothly, as it comes in steps
        var face = l.MimicAnim != 0 && !float.IsNaN(lead.DrawnFacing) ? lead.DrawnFacing : lead.Facing;
        if(!float.IsNaN(face)) {
            var turn = WrapAngle(face - l.Facing);
            l.Facing = MathF.Abs(turn) > 2.5f ? face : WrapAngle(l.Facing + turn * (1 - MathF.Exp(-dt * 12)));
        }
    }

    private void EndLeaderCopy() {
        foreach(var l in led.Values) if(l.External && !l.Watch) l.Releasing = true;
        leaderCopyOffset = null;
    }

    private unsafe bool ObjectAlive(nint address) {
        foreach(var o in Objects) if(o.Address == address) return true;
        return false;
    }

    // ---- the game's walk toggle: on while holding hands (leading), matched to the leader's while following - and
    // yours, as it was before any of it, put back once it's all over (one remembered toggle for both: with two, going
    // from leading to following remembered the forced walk as "yours" and left you walking after)
    private bool? walkToggleWas;
    private bool catchingUp;

    private unsafe void SetWalkToggle(bool walk) {
        var control = FFXIVClientStructs.FFXIV.Client.Game.Control.Control.Instance();
        if(control == null) return;
        walkToggleWas ??= control->IsWalking;
        if(control->IsWalking != walk) control->IsWalking = walk;
    }

    private unsafe void RestoreWalkToggle() {
        var control = FFXIVClientStructs.FFXIV.Client.Game.Control.Control.Instance();
        if(control == null || walkToggleWas is not { } was) return;
        control->IsWalking = was;
        walkToggleWas = null;
    }

    // holding a hand (leading): walking
    private void LeaderWalkToggle(bool walk) {
        if(walk) SetWalkToggle(true);
        else if(!followingPair) RestoreWalkToggle();   // (following: that's the leader's walk, below)
    }

    // following: the leader's walk - or a run to catch up; null: not following
    private void MatchWalkToggle(bool? walk) {
        if(walk is { } want) SetWalkToggle(want);
        else RestoreWalkToggle();
    }

    private string walkWhyWas = string.Empty;
    /// <summary>(Log: why you are / aren't walking with a pair - when it changes.)</summary>
    private void WalkWhy(string why) {
        if(why == walkWhyWas) return;
        walkWhyWas = why;
        Log.Warning($"[walk] with a pair: {why}");
    }

    /// <summary>Walking somewhere but not getting anywhere (a ledge, a fence): jump - the game's own Jump.</summary>
    private unsafe void StuckJump(bool clickMove) {
        if(Objects.LocalPlayer is not { } me) return;
        var now = DateTime.UtcNow;
        // (landed: back to the usual pace)
        if(softJumpAt is { } jumpAt) {
            if(now >= jumpAt) { softJumpAt = null; Jump(softJumpWhy); }
            return;
        }
        var jumping = ((CharacterStruct*)me.Address)->IsJumping();
        MeasureJump(me.Position, jumping);
        if(softJump && (now - lastJumpAt).TotalSeconds > 0.3 && !jumping) softJump = false;
        // a ledge / a gap coming up: jump as you get there (not once stuck against it)
        if(!softJump && !jumping && (now - lastJumpAt).TotalSeconds > 1.2 && (now - lastSteeredAt).TotalSeconds < 0.2 && walkTarget is { } target)
            switch(PlanJump(me.Position, target, out var why)) {
                case JumpKind.Short:
                    softJump = true;   // (a moment's stop, then the hop with a tap forward)
                    softJumpWhy = why;
                    softJumpAt = now.AddSeconds(0.08);
                    return;
                case JumpKind.Long:
                    Jump(why);         // (running on: the long jump)
                    return;
            }
        var flat = me.Position - stuckFrom;
        flat.Y = 0;
        // (not steering just now - there, or the game isn't taking input - or getting somewhere: not stuck)
        if((now - lastSteeredAt).TotalSeconds > 0.2 || flat.Length() > 0.25f) {
            if(flat.Length() > 1f) stuckJumps = 0;
            stuckFrom = me.Position;
            stuckSince = now;
            return;
        }
        if((now - stuckSince).TotalSeconds < 0.5 || (now - lastJumpAt).TotalSeconds < 1.2) return;
        if(clickMove && stuckJumps >= 3) {
            clickQueue.Clear();
            walkTarget = null;
            CloneSay("click-to-move: stuck even jumping - gave up");
            return;
        }
        stuckJumps++;
        stuckSince = now;
        softJump = true;   // (slow down first: the jump goes off at a walk)
        softJumpWhy = $"stuck - jumping (try {stuckJumps})";
        softJumpAt = now.AddSeconds(0.2);
    }

    /// <summary>The game's Jump (general action 2) - what your jump key does.</summary>
    private unsafe void Jump(string why) {
        if(Objects.LocalPlayer is not { } me || ((CharacterStruct*)me.Address)->IsJumping() || SelfSwim() != 0) return;
        if((DateTime.UtcNow - lastJumpAt).TotalSeconds < 0.6) return;
        lastJumpAt = DateTime.UtcNow;
        jumpFrom = me.Position;
        jumpFromRunning = !softJump;
        var used = FFXIVClientStructs.FFXIV.Client.Game.ActionManager.Instance()->UseAction(FFXIVClientStructs.FFXIV.Client.Game.ActionType.GeneralAction, 2);
        CloneSay(why + (used ? "" : " (the game said no)"));
    }

    // ---- test: Shift + left-click the ground and your character walks there (the same movement input as walking with a pair)
    private readonly System.Collections.Generic.List<Vector3> clickQueue = new();
    private readonly System.Collections.Generic.List<Vector3> pairTrail = new();
    private DateTime trailAt;
    private float clickFacing;
    private bool mouseWasDown;

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint process);

    /// <summary>The game's window is the one in front (a click elsewhere isn't on the game).</summary>
    private static bool GameInFront() {
        GetWindowThreadProcessId(GetForegroundWindow(), out var process);
        return process == (uint)Environment.ProcessId;
    }

    /// <summary>The click-to-move test: true while it's walking you somewhere.</summary>
    private bool UpdateClickMove() {
        if(!config.ClickMoveTest || !IsDev() || walkHook == null || Objects.LocalPlayer is not { } me) { clickQueue.Clear(); return false; }
        var io = Dalamud.Bindings.ImGui.ImGui.GetIO();
        // (the game keeps clicks on the world to itself - ImGui never hears them: asked of Windows instead, for the game's window)
        var down = (GetAsyncKeyState(0x01) & 0x8000) != 0;
        var clicked = down && !mouseWasDown;
        mouseWasDown = down;
        if(clicked && (GetAsyncKeyState(0x10) & 0x8000) != 0 && GameInFront()) {
            if(!GameGui.ScreenToWorld(io.MousePos, out var hit, 200)) CloneSay("click-to-move: no ground under the mouse");
            else {
                // queued after the ones already there (LoL shift-queue): walked in order
                if(clickQueue.Count == 0) { stuckJumps = 0; clickFacing = me.Rotation; }
                clickQueue.Add(hit);
                userMovedAt = default;   // (a click is yours too: go now)
                steerSaid = false;
                CloneSay($"click-to-move: point {clickQueue.Count} queued ({Vector3.Distance(hit, me.Position):0.0} m away)");
            }
        }
        if(clickQueue.Count == 0) return false;
        // a key / stick of yours: stop (the queue goes)
        if((DateTime.UtcNow - userMovedAt).TotalSeconds < 0.5) { clickQueue.Clear(); CloneSay("click-to-move: you moved yourself - stopped"); return false; }
        // reached the next point: on to the one after (the last one: a little closer before stopping)
        while(clickQueue.Count > 0 && FlatDistance(clickQueue[0], me.Position) < (clickQueue.Count > 1 ? 0.6f : 0.3f)) clickQueue.RemoveAt(0);
        if(clickQueue.Count == 0) { CloneSay("click-to-move: there"); return false; }
        // the path: a ring at each point, lines between (from you)
        var draw = Dalamud.Bindings.ImGui.ImGui.GetForegroundDrawList();
        Vector2? from = GameGui.WorldToScreen(me.Position, out var mine) ? mine : null;
        foreach(var to in clickQueue) {
            Vector2? last = null;
            for(var i = 0; i <= 24; i++) {
                var a = i / 24f * MathF.Tau;
                if(GameGui.WorldToScreen(to + new Vector3(MathF.Cos(a), 0, MathF.Sin(a)) * 0.35f, out var p)) {
                    if(last is { } l) draw.AddLine(l, p, 0xFF40E0FF, 2);
                    last = p;
                } else last = null;
            }
            if(GameGui.WorldToScreen(to, out var at)) {
                if(from is { } f) draw.AddLine(f, at, 0x9040E0FF, 1.5f);
                from = at;
            } else from = null;
        }
        walkTarget = clickQueue[0];
        walkTargetWalking = false;
        if(config.MatchFacing) walkFacing = clickFacing;   // (test: keep facing the way you did when you clicked)
        return true;
    }

    /// <summary>A grab out of your hand's reach (the button still held): walking over to them - to just in front of
    /// them, on your side. False: not now (any key / stick of yours stops it).</summary>
    private bool approachSaid;
    private DateTime approachWhyAt;

    private unsafe bool UpdateGrabApproach() {
        if(press is not { Grabbing: true, Approaching: true }) approachSaid = false;
        if(press is not { Grabbing: true, Approaching: true } p || walkHook == null || Objects.LocalPlayer is not { } me || SelfRiding() || !ObjectAlive(p.Target.Actor)) return false;
        if(userMovedAt > p.ApproachAt.AddSeconds(0.15)) { p.Approaching = false; Log.Warning("[hands] you moved yourself - not walking over any more"); return false; }
        if(!approachSaid) { approachSaid = true; Log.Warning($"[hands] walking over to {NameOf(p.Target.Actor)} ({FlatDistance(ActorAt(p.Target.Actor), me.Position):0.0} m)"); }
        // where the part is now (moved on with them) - and the side of it your hand comes at it from: its outside (in
        // front of a breast, behind a cheek); stood that far off it, facing it
        var part = p.Target.Centre + (ActorAt(p.Target.Actor) - p.ActorAtPress);
        var outward = Vector3.Transform(p.Target.Outward, p.Target.RootRotation);
        outward.Y = 0;
        if(outward.LengthSquared() < 0.04f) { outward = me.Position - part; outward.Y = 0; }   // (straight up / down: from your side)
        var way = outward.LengthSquared() > 1e-4f ? Vector3.Normalize(outward) : Vector3.UnitZ;
        var goal = part + way * (p.Closer ? 0.12f : 0.28f);   // (close enough that the hand is well in reach before it gets there - it takes hold on the way)
        goal.Y = me.Position.Y;
        var left = FlatDistance(goal, me.Position);
        if(left < 0.25f) p.ArrivedAt ??= DateTime.UtcNow;
        walkTarget = goal;
        walkTargetWalking = left < 3f;
        // (close: turned to face the part - the hand on that side comes at it)
        if(left < 0.9f) walkFacing = MathF.Atan2(part.X - me.Position.X, part.Z - me.Position.Z);
        return true;
    }

    private static unsafe Vector3 ActorAt(nint actor) => (Vector3)((GameObjectStruct*)actor)->Position;

    private static float FlatDistance(Vector3 a, Vector3 b) {
        var d = a - b;
        d.Y = 0;
        return d.Length();
    }

    /// <summary>The pair's trail: the spots they want you at, in order - walked through so turns aren't cut across.</summary>
    // (carried: always, at a second - Carry.cs)
    private bool FollowLateOn => carriedByOwner != 0 || (config.DelayedFollowing && !onPairLeash && !leashedByPair);

    private Vector3 FollowTrail(LeadInfo lead, Vector3 me) {
        void Add(Vector3 spot) {
            if(pairTrail.Count == 0 || FlatDistance(pairTrail[^1], spot) > 0.3f) pairTrail.Add(spot);
            if(pairTrail.Count > 60) pairTrail.RemoveAt(0);
        }
        if(lead.At != trailAt) {
            trailAt = lead.At;
            Add(lead.Spot);
        }
        // passed / reached: gone - and one further along already as close: a shortcut, everything before it goes
        for(var i = pairTrail.Count - 1; i >= 0; i--)
            if(FlatDistance(pairTrail[i], me) < 0.6f) { pairTrail.RemoveRange(0, i + 1); break; }
        // (the last stretch - or nothing queued: where they want you now, a little ahead by how they move)
        // (what's sent only comes when something changes: an old one is them standing - no running ahead)
        var fresh = (DateTime.UtcNow - lead.At).TotalSeconds < 0.5;
        if(pairTrail.Count <= 1) return fresh ? lead.Spot + new Vector3(lead.Velocity.X, 0, lead.Velocity.Y) * 0.2f : lead.Spot;
        return pairTrail[0];
    }

    /// <summary>(The leader:) for each pair you lead by the hand, the spot you want them at - added to your hands' state.</summary>
    private unsafe string LeadState() {
        if(Objects.LocalPlayer is not { } self) return string.Empty;
        var text = new System.Text.StringBuilder();
        var told = 0;
        var turning = SelfTurning() != 0 ? 1 : 0;
        var movingNow = selfVelocity.LengthSquared() > 0.09f ? 1 : 0;
        void Tell(nint who, Vector3 spot, bool faceToFace, bool isLed, bool calling = false) {
            var to = IdentOf(who);
            if(to.Length == 0) { LeadWhy(who, "a pair, but not known as a player here - not told"); return; }
            LeadWhy(who, "a synced pair - telling them where to walk");
            told++;
            if(text.Length > 0) text.Append(',');
            text.Append("{\"to\":\"").Append(to).Append("\",\"p\":[").Append(F(spot.X)).Append(',').Append(F(spot.Y)).Append(',').Append(F(spot.Z))
                .Append("],\"v\":[").Append(F(selfVelocity.X)).Append(',').Append(F(selfVelocity.Z)).Append("],\"w\":").Append(WalkToggleOn() ? 1 : 0).Append(",\"j\":").Append(selfJumping ? 1 : 0)
                .Append(",\"r\":").Append(F(self.Rotation)).Append(",\"f\":").Append(faceToFace ? 1 : 0)
                .Append(",\"t\":").Append(turning).Append(",\"mv\":").Append(movingNow).Append(",\"ld\":").Append(isLed ? 1 : 0).Append(",\"a\":").Append(SelfMoveTimeline()).Append(",\"dr\":").Append(F(SelfDrawnYaw(self.Rotation)))
                .Append(",\"m\":[").Append(F(self.Position.X)).Append(',').Append(F(self.Position.Y)).Append(',').Append(F(self.Position.Z)).Append(']')
                .Append(calling ? ",\"c\":1}" : "}");
        }
        foreach(var (who, l) in led) {
            if(l.Releasing || l.External) continue;   // (the one leading you, as a copy: not yours to lead)
            if(!IsPair(who)) {
                // (a player who isn't your pair: they can't be told - but your pairs watching are, so on their screens
                // they walk with you too, as on yours)
                if(IsPlayer(who)) Tell(who, l.At, l.FaceToFace, true);
                else LeadWhy(who, "not a synced pair - not told where to walk");
                continue;
            }
            Tell(who, l.At, l.FaceToFace, true);
        }
        // holding a pair's hand, not walked off yet: where they stand (so they turn with you on the spot)
        foreach(var h in hands) {
            if(h is not { Releasing: false } || ZoneDef.All[h.Zone].Kind != ZoneKind.Hand || h.Actor == self.Address || led.ContainsKey(h.Actor) || !IsPair(h.Actor) || !HandsAgreedWith(h.Actor)) continue;
            if(text.ToString().Contains(IdentOf(h.Actor))) continue;   // (both hands: once)
            Tell(h.Actor, ((GameObjectStruct*)h.Actor)->Position, HoldsBoth(self.Address, h.Actor), false);
        }
        // the hold hands key: the pair you're calling over - where to come to, beside you
        if(holdHandsWith != 0 && HoldHandsCallSpot(holdHandsWith) is { } callSpot && !text.ToString().Contains(IdentOf(holdHandsWith)))
            Tell(holdHandsWith, callSpot, false, false, true);
        return text.Length == 0 ? string.Empty : ",\"l\":[" + text + "]";
    }

    private readonly System.Collections.Generic.Dictionary<nint, string> leadWhyWas = new();
    private unsafe void LeadWhy(nint who, string why) {
        if(leadWhyWas.TryGetValue(who, out var was) && was == why) return;
        leadWhyWas[who] = why;
        Log.Warning($"[walk] leading object {((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)who)->ObjectIndex}: {why}");
    }

    private static unsafe bool WalkToggleOn() {
        var control = FFXIVClientStructs.FFXIV.Client.Game.Control.Control.Instance();
        return control != null && control->IsWalking;
    }

    /// <summary>(The one led:) what a pair's state says about where they want you - and (watching) who else they lead.</summary>
    private void ReceiveLead(RemotePlayer remote, System.Text.Json.JsonElement d) {
        remote.Watching = null;
        if(!d.TryGetProperty("l", out var list) || list.ValueKind != System.Text.Json.JsonValueKind.Array || Objects.LocalPlayer is not { } self) { remote.Lead = null; return; }
        var mine = CharacterIdent(self.Name.TextValue, self.HomeWorld.RowId);
        if(remote.Lead == null) Log.Warning($"[walk] a pair sends walking data ({list.GetArrayLength()} led) - for you: {list.EnumerateArray().Any(e => e.ValueKind == System.Text.Json.JsonValueKind.Object && Str(e, "to") == mine)}");
        LeadInfo? forMe = null;
        foreach(var e in list.EnumerateArray()) {
            if(e.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
            var to = Str(e, "to");
            if(to.Length == 0 || !e.TryGetProperty("p", out var p) || p.ValueKind != System.Text.Json.JsonValueKind.Array || p.GetArrayLength() != 3) continue;
            if(Vec(p, 0, 3) is not { } leadSpot || leadSpot.Length() > 100000) continue;   // (finite, in the world - or not taken)
            var lead = new LeadInfo { Spot = leadSpot, Walking = Int(e, "w", 0) == 1,
                Jumping = Int(e, "j", 0) == 1, Facing = Num(e, "r", float.NaN), FaceToFace = Int(e, "f", 0) == 1,
                Turning = Int(e, "t", 0) == 1, Moving = Int(e, "mv", 1) == 1, Led = Int(e, "ld", 1) == 1, Anim = (ushort)Math.Clamp(Int(e, "a", 0), 0, ushort.MaxValue), At = DateTime.UtcNow,
                Calling = Int(e, "c", 0) == 1, To = to };
            if(!float.IsFinite(lead.Facing) || MathF.Abs(lead.Facing) > 7f) lead.Facing = float.NaN;   // (a facing: within a turn - or not taken)
            lead.DrawnFacing = Num(e, "dr", float.NaN);
            if(!float.IsFinite(lead.DrawnFacing) || MathF.Abs(lead.DrawnFacing) > 7f) lead.DrawnFacing = float.NaN;
            if(e.TryGetProperty("m", out var m) && m.ValueKind == System.Text.Json.JsonValueKind.Array && m.GetArrayLength() == 3) {
                if(Vec(m, 0, 3) is { } at && Vector3.Distance(at, lead.Spot) < 4) lead.Leader = at;
            }
            if(e.TryGetProperty("v", out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Array && v.GetArrayLength() == 2)
                lead.Velocity = Finite(v[0]) is { } vx && Finite(v[1]) is { } vy ? Vector2.Clamp(new Vector2(vx, vy), new Vector2(-15), new Vector2(15)) : Vector2.Zero;
            if(!float.IsFinite(lead.Spot.X) || !float.IsFinite(lead.Spot.Y) || !float.IsFinite(lead.Spot.Z)) continue;
            if(to == mine) forMe ??= lead;
            else if(lead.Led) (remote.Watching ??= new()).Add(lead);
        }
        remote.Lead = forMe;
    }
}
