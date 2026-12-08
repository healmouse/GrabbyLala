using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using GameCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace GrabbySlappy;

// The selfie phone (/slappy phone): a phone in your left hand, held up. Selfie: the camera is the phone - it looks back
// at you from your hand (turn the camera as usual: the arm follows it round). Back camera: the phone held out in front
// of your face, the camera looking out the way you look. "Look at me": the camera's yours again - you see yourself
// holding it. The phone is drawn by a leash stand-in (LeashActor.cs) with the phone's model on its first bone; pairs
// see it in your hand.
public sealed partial class Plugin {
    internal const string PhoneType = "phone";
    private static readonly nint PhoneSlot = 1;   // (the phone's stand-in: kept with the leashes', its "leashed" half this)
    // which hand holds the phone: the left (the right holds leash handles) - or the right, mirrored (yours: as set; a
    // pair's: as their plugin says)
    private int PhoneSideOf(nint actor) =>
        SelfActor() is { } me && me.Address == actor ? (config.PhoneRightHand ? 1 : 0) : RemoteFor(actor)?.PhoneHand ?? 0;
    private float MyPhoneMirror => config.PhoneRightHand ? -1f : 1f;   // (+1: as set, in the left hand; -1: mirrored)
    private const float PhoneThick = 0.0095f, PhoneSkinGap = 0.004f;

    internal bool phoneUp;
    internal int phoneCam;                        // 0 selfie, 1 back camera, 2 "look at me" (the camera free)
    private int phoneCamWas = -1;
    private bool backStarted;
    private DateTime phoneCamChangedAt;
    private volatile bool phoneSettled;
    private Vector3 phoneOffset = new(0.10f, 0.05f, 0.42f);   // where the phone is: from your head (model space), eased
    private Vector3 phoneOffsetSent;
    private readonly Dictionary<nint, float> phoneWeight = new();
    private readonly Dictionary<nint, int> phoneBone = new();
    private Vector3? phoneCaseDraft;
    private Vector2? phoneBarDrag;   // (the bars being dragged: where they are now)

    /// <summary>How your phone's held now - the mode's own set (Selfie, Back, Me). Pairs see you as "Me" whatever the mode.</summary>
    internal PhonePose MyPhonePose => phoneCam == 0 ? config.PhoneSelfie : MeFromSelfie ? config.PhoneSeen : config.PhoneMe;   // (Back: you're held as in "Me" - you don't see yourself)
    // "Me" after a selfie: the phone left where it last was in the selfie - what pairs see (it's sent to them) - not
    // the "Me" spot. (Till you've taken one since the phone came out: the "Me" spot)
    private Vector3? lastSelfieOffset;
    private bool MeFromSelfie => phoneCam == 2 && lastSelfieOffset != null;
    /// <summary>"Others see": the phone moved from where the selfie has it (in the body's frame - side mirrored in the right hand).</summary>
    /// <summary>"Others see": the selfie's spot brought in / out from your face as its arm's stretched against Selfie's, then moved.</summary>
    private Vector3 SeenSpot(Vector3 selfieSpot) {
        var face = new Vector3(0, config.PhoneSelfie.HoldUp, config.PhoneSelfie.HoldForward);
        var k = Math.Clamp(config.PhoneSeen.ArmStretch, 0.3f, 1.05f) / Math.Clamp(config.PhoneSelfie.ArmStretch, 0.3f, 1.05f);
        return face + (selfieSpot - face) * k + SeenShift;
    }
    private Vector3 SeenShift => new(
        Math.Clamp(config.PhoneSeen.ShiftX, -0.6f, 0.6f) * MyPhoneMirror, Math.Clamp(config.PhoneSeen.ShiftY, -0.6f, 0.6f), Math.Clamp(config.PhoneSeen.ShiftZ, -0.6f, 0.6f));

    /// <summary>How far out the phone's held (1: as set; less: the arm bent, the phone closer).</summary>
    private static float PhoneFarOf(PhonePose p) => Math.Clamp(p.Distance, 0.3f, 1.5f);
    private float PhoneFar => PhoneFarOf(MyPhonePose);

    /// <summary>"Me": where the phone's held (from the head) - brought in toward the face by the distance setting.</summary>
    private Vector3 MeSpot {
        get {
            var eyes = new Vector3(0, config.PhoneMe.HoldUp, config.PhoneMe.HoldForward);
            return eyes + (new Vector3(config.PhoneMe.MeX * MyPhoneMirror, config.PhoneMe.MeY, config.PhoneMe.MeZ) - eyes) * PhoneFarOf(config.PhoneMe);
        }
    }

    internal string PhoneLook => LookKey(PhoneType, "silver", config.PhoneCaseColor);

    /// <summary>/slappy phone: the phone out (selfie) - or put away.</summary>
    internal void PhoneCommand() {
        if(phoneUp) { PutPhoneAway(); return; }
        if(Objects.LocalPlayer == null) return;
        if(!config.PhoneNoticeOff) phoneNoticeOpen = true;   // (a heads-up: it's very unfinished)
        if(leashCarry) ToggleLeash(null);   // (both hands were on the carried leash)
        phoneUp = true;
        phoneCam = 0;
        Log.Warning("[phone] out");
    }

    // ---- the heads-up shown on taking the phone out (until "don't show again")
    private bool phoneNoticeOpen;

    private void DrawPhoneNotice() {
        if(!phoneNoticeOpen) return;
        var scale = Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;
        var view = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(view.Pos + view.Size * 0.5f, ImGuiCond.Appearing, new Vector2(0.5f, 0.5f));
        ImGui.SetNextWindowSize(new Vector2(340 * scale, 0), ImGuiCond.Always);
        var open = true;
        if(ImGui.Begin("Phone - heads up###SlappyPhoneNotice", ref open, ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoSavedSettings)) {
            ImGui.TextColored(new Vector4(1f, 0.6f, 0.2f, 1f), "This is VERY unfinished!");
            ImGui.TextWrapped("The phone is in here early so you can mess around with it. Expect bugs, a weird camera and things changing a lot.");
            ImGui.Spacing();
            var right = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - 60 * scale;
            var off = config.PhoneNoticeOff;
            if(ImGui.Checkbox("Don't show this again", ref off)) { config.PhoneNoticeOff = off; Save(); }
            ImGui.SameLine(right);
            if(ImGui.Button("Got it", new Vector2(60 * scale, 0))) open = false;
        }
        ImGui.End();
        if(!open) phoneNoticeOpen = false;
    }

    internal void PutPhoneAway() {
        if(!phoneUp) return;
        phoneUp = false;
        mySign = 0;
        myFace = 0;
        lastSelfieOffset = null;   // (out again: "Me" from its own spot till the next selfie)
        EndSelfieCamera();
        ReleasePhoneCamera();
        RemovePhoneLight();
        phoneCameraMode = -1;
        phonePivotKnown = false;
        ShowGameUi(true);
        Log.Warning("[phone] put away");
    }

    // ------------------------------------------------------------------ the camera (UI thread)

    private bool phoneCamHeld, phoneUiHidden;
    private nint phoneCamera;
    private float camMinWas, camMaxWas, camDistanceWas, camTiltWas;
    // the phone's zoom: its own field of view (the wheel zooms it), the game's put back after
    private float fovWas, fovMinWas, fovMaxWas, fovAddedWas, fovSet = float.NaN, phoneFovNow;

    /// <summary>The camera's field of view (0: now, 1: least, 2: most, 3: added by the game's setting) - radians, where
    /// Cammy finds them (ClientStructs' own "FoV" isn't the one the game zooms).</summary>
    private static unsafe ref float CamFov(FFXIVClientStructs.FFXIV.Client.Game.Camera* camera, int which) =>
        ref *(float*)((byte*)camera + 0x130 + which * 4);

    // (kept well under 3.14 in all: past that the game lags / crashes in some weather - as Cammy warns)
    private float PhoneFovLow => Math.Clamp(MathF.Min(config.PhoneFovLeast, config.PhoneFovMost), 0.05f, 2.5f);
    private float PhoneFovHigh => Math.Clamp(MathF.Max(config.PhoneFovLeast, config.PhoneFovMost), 0.05f, 2.5f);

    private unsafe void HoldPhoneCamera(float distance) {
        var manager = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager.Instance();
        var camera = manager != null ? manager->GetActiveCamera() : null;
        if(camera == null) return;
        if(!phoneCamHeld || phoneCamera != (nint)camera) {
            if(phoneCamHeld) ReleasePhoneCamera();
            if(zoomLocked) LockCameraZoom(false);   // (the leash's zoom hold let go first: what's kept is your own camera's)
            camMinWas = camera->MinDistance; camMaxWas = camera->MaxDistance; camDistanceWas = camera->Distance;
            camTiltWas = camera->TiltOffset;
            fovWas = CamFov(camera, 0); fovMinWas = CamFov(camera, 1); fovMaxWas = CamFov(camera, 2); fovAddedWas = CamFov(camera, 3);
            phoneFovNow = Math.Clamp(config.PhoneFovStart, PhoneFovLow, PhoneFovHigh);   // (each time it comes out: the default)
            phoneCamera = (nint)camera;
            phoneCamHeld = true;
            TakePhoneWheel();   // (nothing from before it came out)
            phoneWheelWanted = true;
        } else {
            // (something else changed them meanwhile - a camera plugin's profile (Cammy's), the game's own setting:
            // that's what's put back after, not what it was when the phone came out)
            if(camera->MinDistance != camMinSet) camMinWas = camera->MinDistance;
            if(camera->MaxDistance != camMaxSet) camMaxWas = camera->MaxDistance;
            if(camera->TiltOffset != 0) camTiltWas = camera->TiltOffset;
        }
        camera->MinDistance = camera->MaxDistance = distance;
        camera->Distance = camera->InterpDistance = distance;
        camMinSet = camera->MinDistance; camMaxSet = camera->MaxDistance;
        // the zoom: the wheel narrows (in) / widens (out) the phone's view, between the least and most set
        // (the wheel as the game's window got it - see PhoneMouse.cs: ImGui's own wheel never came while it was the
        // game's mouse; ImGui's when a plugin window has the mouse: that window scrolls, not the zoom)
        var io = ImGui.GetIO();
        var notches = TakePhoneWheel();
        var fovBefore = CamFov(camera, 0);
        if(!io.WantCaptureMouse && notches != 0) phoneFovNow -= notches * PhoneFovStep;
        phoneFovNow = Math.Clamp(phoneFovNow, PhoneFovLow, PhoneFovHigh);
        if(notches != 0 || io.MouseWheel != 0)
            Log.Warning(FormattableString.Invariant($"[phone] wheel {notches} (ImGui {io.MouseWheel}, ImGui has the mouse {io.WantCaptureMouse}) - view {fovBefore:0.###} -> {phoneFovNow:0.###}, least {CamFov(camera, 1):0.###} most {CamFov(camera, 2):0.###} added {CamFov(camera, 3):0.###}"));
        if(float.IsFinite(fovSet) && CamFov(camera, 1) != fovSet) fovMinWas = CamFov(camera, 1);   // (a camera profile changed it meanwhile)
        if(float.IsFinite(fovSet) && CamFov(camera, 2) != fovSet) fovMaxWas = CamFov(camera, 2);
        var fov = phoneFovNow;
        CamFov(camera, 1) = CamFov(camera, 2) = CamFov(camera, 0) = fov;
        if(CamFov(camera, 3) != 0) { fovAddedWas = CamFov(camera, 3); CamFov(camera, 3) = 0; }   // (the game's "field of view" setting: not on top)
        fovSet = fov;
        // (the game's "3rd Person Camera Angle" setting tips the view up / down off what it orbits: none while it's the
        // phone - it looks straight back at you, and where it sits is worked out from what it looks at)
        camera->TiltOffset = 0;
    }
    private float camMinSet, camMaxSet;

    private unsafe void ReleasePhoneCamera() {
        if(!phoneCamHeld) return;
        phoneCamHeld = false;
        phoneWheelWanted = false;
        var manager = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager.Instance();
        var camera = manager != null ? manager->GetActiveCamera() : null;
        if(camera == null || (nint)camera != phoneCamera) return;
        // (put back only what's still ours - changed by something else since (a camera profile), it's left as that is)
        if(camera->MinDistance == camMinSet) camera->MinDistance = camMinWas;
        if(camera->MaxDistance == camMaxSet) camera->MaxDistance = camMaxWas;
        camera->Distance = camera->InterpDistance = Math.Clamp(camDistanceWas, camera->MinDistance, MathF.Max(camera->MinDistance, camera->MaxDistance));
        if(camera->TiltOffset == 0) camera->TiltOffset = camTiltWas;
        // (the view put back - what's still ours)
        if(float.IsFinite(fovSet)) {
            if(CamFov(camera, 1) == fovSet) CamFov(camera, 1) = fovMinWas;
            if(CamFov(camera, 2) == fovSet) CamFov(camera, 2) = fovMaxWas;
            if(CamFov(camera, 3) == 0) CamFov(camera, 3) = fovAddedWas;
            if(CamFov(camera, 0) == fovSet) CamFov(camera, 0) = Math.Clamp(fovWas, MathF.Min(CamFov(camera, 1), CamFov(camera, 2)), MathF.Max(CamFov(camera, 1), CamFov(camera, 2)));
            fovSet = float.NaN;
        }
    }
    private const float PhoneFovStep = 0.08726646f;   // (a wheel notch: 5 degrees - the game's own zoom step)

    /// <summary>The game's own UI hidden while you look through the phone (put back as it was after). Not its
    /// "shortcuts": hidden too, the game took commands as unavailable (/dance: "unavailable at this time").</summary>
    private unsafe void ShowGameUi(bool show) {
        if(!show) return;   // (not hidden any more: hidden, the game refused commands - /dance "unavailable at this time")
        if(show == !phoneUiHidden) return;
        if(!show && GameGui.GameUiHidden) return;   // (hidden already - by you: left as it is)
        var ui = FFXIVClientStructs.FFXIV.Client.UI.UIModule.Instance();
        if(ui == null) return;
        const FFXIVClientStructs.FFXIV.Client.UI.UiFlags all =
            FFXIVClientStructs.FFXIV.Client.UI.UiFlags.Hud |
            FFXIVClientStructs.FFXIV.Client.UI.UiFlags.Nameplates | FFXIVClientStructs.FFXIV.Client.UI.UiFlags.Chat |
            FFXIVClientStructs.FFXIV.Client.UI.UiFlags.ActionBars | FFXIVClientStructs.FFXIV.Client.UI.UiFlags.TargetInfo;
        ui->ToggleUi(all, show, true);
        phoneUiHidden = !show;
    }

    /// <summary>Every frame (UI): the camera held as the phone's, where the phone is, you turned to it.</summary>
    private unsafe void UpdatePhone() {
        ApplyFaces();   // (the face poses held - yours and pairs')
        UpdateTestClone();
        ForceStandardMovement(followingPair);   // (legacy movement: standard while the phone's out, put back after)
        selfieMouseBlock = phoneUp && phoneCam == 0;   // (Selfie: the right mouse button kept from the game - PhoneMouse.cs)
        // (and a right click there swaps the phone's hand - not over the plugin's own windows, nor with the grab keys
        // held: that's a grab with your right hand)
        var rightClicks = System.Threading.Interlocked.Exchange(ref phoneRightClicks, 0);
        if(rightClicks > 0 && phoneUp && phoneCam == 0 && !ImGui.GetIO().WantCaptureMouse && !ComboDown(config.Key) && !ComboDown(config.GroupKey)) {
            config.PhoneRightHand = !config.PhoneRightHand;
            Save();
        }
        if(phoneUp && (Objects.LocalPlayer == null || BetweenAreas || Client.IsGPosing)) PutPhoneAway();
        if(!phoneUp) { phoneCameraMode = -1; phonePivotKnown = false; RemovePhoneLight(); return; }
        EnsurePhoneCameraHook();
        var self = Objects.LocalPlayer!;
        var dt = Math.Clamp(ImGui.GetIO().DeltaTime, 0.001f, 0.1f);
        if(!Root(self.Address, out var rootAt, out var rootTurn, out var rootScale)) return;
        var pose = Pose(self.Address, out _);
        if(pose == null) return;
        var body = HandBody(self.Address);
        if(!Read(pose, BoneIndex(body, pose, "j_kao"), out var head, out _)) return;
        var toModel = Quaternion.Inverse(rootTurn);
        var scale = MathF.Max(rootScale.Y, 0.01f);
        var wanted = phoneOffset;
        var me = (GameObjectStruct*)self.Address;
        var still = selfVelocity.Length() < 0.4f;
        if(phoneCam == 0) {
            // selfie: the camera's put on the phone (PhoneCamera.cs); you turn the game's camera as always - that's the
            // way out from your face the phone's held
            wanted = SelfieUi(me, toModel, still, dt);
            SetPhonePivot(0);
            PlacePhoneLight(myFaceAt - (CameraAt(out var lensAt) ? lensAt : myFaceAt));
            backStarted = false;
        } else if(phoneCam == 1) {
            // the back camera: the camera on the phone looking out, the phone held out in front - you turned the way it looks
            if(!backStarted) {
                // (looking straight ahead to start with - the game's camera usually looks down at you from above)
                backStarted = true;
                var manager = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager.Instance();
                var gameCamera = manager != null ? manager->GetActiveCamera() : null;
                if(gameCamera != null) gameCamera->DirV = 0;
            }
            SetPhonePivot(1);
            PlacePhoneLight(CameraLookDirection());
            EndSelfieCamera();
            if(CameraLookYaw() is { } lookYaw && still) me->SetRotation(TurnToward(me->Rotation, lookYaw, 6f * dt));
            // (you're held as in "Me" - you don't see yourself, the camera's out in front of your face looking away)
            wanted = MeSpot;
        } else {
            // "look at me": the camera's yours - the phone up in front, a little to the side, as for a selfie
            ReleasePhoneCamera();
            SetPhonePivot(-1);
            RemovePhoneLight();
            EndSelfieCamera();
            backStarted = false;
            ShowGameUi(true);
            wanted = lastSelfieOffset is { } left ? SeenSpot(left) : MeSpot;
        }
        // (eased only just after a mode change - moving to its new spot; otherwise straight there, no lag behind the camera)
        if(phoneCam != phoneCamWas) { phoneCamWas = phoneCam; phoneCamChangedAt = DateTime.UtcNow; }
        var settling = (DateTime.UtcNow - phoneCamChangedAt).TotalSeconds < 0.45;
        phoneOffset = settling ? Vector3.Lerp(phoneOffset, wanted, 1 - MathF.Exp(-dt * 14)) : wanted;
        phoneSettled = !settling;
    }

    // ---- the selfie camera: you turn the camera as always (the game's), the hand takes the phone out that way from your
    // face (arm's length), and the camera's distance is kept to where the phone really is in the hand - so the camera
    // sits on the phone however far the arm got
    private Vector3 myPhoneAt, myFaceAt;
    private float myBodyScale = 1;
    private bool myPhoneKnown;

    /// <summary>The camera's place round what it looks at, as it is now (world): the way out to it, and that point.</summary>
    private static unsafe bool CameraOrbit(out Vector3 way, out Vector3 target) {
        way = default; target = default;
        var manager = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager.Instance();
        if(manager == null || manager->CurrentCamera == null) return false;
        var camera = manager->CurrentCamera;
        var from = (Vector3)((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object*)camera)->Position;
        target = camera->LookAtVector;
        var o = from - target;
        if(o.LengthSquared() < 1e-8f || !float.IsFinite(o.X)) return false;
        way = Vector3.Normalize(o);
        return true;
    }

    /// <summary>How far along the ray from <paramref name="from"/> (way: unit) it meets the ball round <paramref name="centre"/>
    /// - the far side; missing it, the nearest the ray gets.</summary>
    /// <summary>The back camera: which way out from your face the phone's held - in front of you (the body's forward),
    /// tipped toward where the camera looks (up / down / to the side). Looking behind you, it stays in front.</summary>
    private static Vector3 BackHeldWay(Vector3 forward, Vector3 look) {
        forward = SafeNormal(new Vector3(forward.X, 0, forward.Z), Vector3.UnitZ);
        return SafeNormal(forward + look * 0.7f, forward);
    }

    private static float RayToBall(Vector3 from, Vector3 way, Vector3 centre, float radius) {
        var b = Vector3.Dot(way, from - centre);
        var c = (from - centre).LengthSquared() - radius * radius;
        var disc = b * b - c;
        return disc < 0 ? -b : -b + MathF.Sqrt(disc);
    }

    // the selfie, as phone games do it: the phone held out in front of your face ("Me"'s distance), the camera ON the
    // phone looking at you (PhoneCamera.cs puts it there). You turn the game's camera as always - its way round you is
    // the way out from your face the phone's held; the wheel brings it closer / further.
    private float selfieFar = 1;
    private bool selfieStarted;
    private Vector3 SelfieHold => new(0, MyPhonePose.HoldUp, MyPhonePose.HoldForward);
    private float SelfieReach => Math.Clamp(MyPhonePose.Reach, 0.1f, 1f) * selfieFar;
    private Vector3 myShoulderAt, myLiveOffset, myChestUp = Vector3.UnitY, myPhoneUp = Vector3.UnitY;
    private float myArmReach;
    private volatile bool myArmKnown;

    /// <summary>The phone arm's reach (model space): its shoulder, and how far out from it the phone is held - the arm's
    /// length (upper arm, forearm, the hand to the phone's middle) times how stretched it's set to be (the wheel too).</summary>
    private unsafe bool ArmReach(hkaPose* pose, Body body, int upper, int fore, int hand, out Vector3 shoulder, out float reach) {
        reach = 0;
        if(!Read(pose, upper, out shoulder, out _) || !Read(pose, fore, out var elbow, out _) || !Read(pose, hand, out var wrist, out _)) return false;
        var arm = Vector3.Distance(shoulder, elbow) + Vector3.Distance(elbow, wrist) + 0.08f;
        reach = arm * Math.Clamp(MyPhonePose.ArmStretch * selfieFar, 0.3f, 1.05f);
        return reach > 0.05f;
    }

    /// <summary>Selfie: the arm and phone moved off where the camera is (your body's frame: + to your left, up, forward) -
    /// the camera stays put. Down: the phone held low, by your belly.</summary>
    private Vector3 SelfieArmShift => new(config.PhoneArmSide, -config.PhoneArmDown, config.PhoneArmForward);

    /// <summary>Arm's length at this height: swung down low, the arm reaches further down (the phone by your belly,
    /// looking up at you) - up to "further when low" times at the lowest it goes.</summary>
    private float SelfieReachAt(Vector3 way) {
        var pitch = MathF.Asin(Math.Clamp(way.Y, -1, 1));
        if(pitch >= 0 || SelfieMostDown < 0.01f) return SelfieReach;
        var low = Math.Clamp(-pitch / SelfieMostDown, 0, 1);
        return SelfieReach * (1 + (Math.Clamp(config.PhoneSelfieLowFar, 0.5f, 2.5f) - 1) * low * low);
    }
    // (how far round the phone goes in a selfie - each side of your face, above it, below it: the camera's kept inside)
    private float SelfieMostLeft => Math.Clamp(config.PhoneSelfieLeft, 0, 89) * MathF.PI / 180;     // (the phone hand's side - your left, mirrored in the right hand)
    private float SelfieMostRight => Math.Clamp(config.PhoneSelfieRight, 0, 89) * MathF.PI / 180;
    private float SelfieMostUp => Math.Clamp(config.PhoneSelfieUp, 0, 89) * MathF.PI / 180;
    private float SelfieMostDown => Math.Clamp(config.PhoneSelfieDown, 0, 89) * MathF.PI / 180;

    /// <summary>The way out from the face (model space, the body's frame) kept where an arm reaches: so far round each side, so far up / down.</summary>
    private Vector3 KeptInReach(Vector3 way) {
        way = SafeNormal(way, Vector3.UnitZ);
        // (model +X: your left - the phone hand's side "left" is set for; in the right hand: mirrored)
        var yaw = config.PhoneRightHand ? Math.Clamp(MathF.Atan2(way.X, way.Z), -SelfieMostLeft, SelfieMostRight)
            : Math.Clamp(MathF.Atan2(way.X, way.Z), -SelfieMostRight, SelfieMostLeft);
        var pitch = Math.Clamp(MathF.Asin(Math.Clamp(way.Y, -1, 1)), -SelfieMostDown, SelfieMostUp);
        return new Vector3(MathF.Sin(yaw) * MathF.Cos(pitch), MathF.Sin(pitch), MathF.Cos(yaw) * MathF.Cos(pitch));
    }

    // the selfie camera turns with your body (you turning, a dance spinning you): the body's turn since last frame is put
    // on the game camera's own turn - it stays where it was round you, the phone with it. Which way round the game's turn
    // goes is learned from your own turning of it (its turn vs where it went), till then the usual way
    private float myBodyYaw, lastBodyYaw, lastDirH, lastOrbitYaw;
    private bool myBodyYawKnown, selfieTurnStarted;
    private int cameraTurnSign = 1, cameraTurnVotes;

    private unsafe Vector3 SelfieUi(GameObjectStruct* me, Quaternion toModel, bool still, float dt) {
        var manager = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager.Instance();
        var camera = manager != null ? manager->GetActiveCamera() : null;
        if(!selfieStarted) {
            selfieStarted = true; selfieFar = 1; selfieTurnStarted = false;
            if(camera != null) {
                selfieVMinWas = camera->DirVMin; selfieVMaxWas = camera->DirVMax; selfieLimitCamera = (nint)camera;
                selfieUpSet = -selfieVMinWas; selfieDownSet = selfieVMaxWas;   // (nothing of ours on it yet)
            }
        }
        // up / down: the camera's own limits (its height turn: less is higher up) - so far above your face, so far below
        if(camera != null && (nint)camera == selfieLimitCamera) {
            // (changed by something else meanwhile - a camera profile: that's what's put back after)
            if(camera->DirVMin != -selfieUpSet) selfieVMinWas = camera->DirVMin;
            if(camera->DirVMax != selfieDownSet) selfieVMaxWas = camera->DirVMax;
            camera->DirVMin = -SelfieMostUp;
            camera->DirVMax = SelfieMostDown;
            selfieUpSet = -camera->DirVMin; selfieDownSet = camera->DirVMax;
            camera->DirV = Math.Clamp(camera->DirV, -SelfieMostUp, SelfieMostDown);
        }
        var io = ImGui.GetIO();
        // (the wheel zooms the phone's view now - HoldPhoneCamera - not the arm)
        if(camera != null && myBodyYawKnown && CameraOrbit(out var worldWay, out _)) {
            var orbitYaw = MathF.Atan2(worldWay.X, worldWay.Z);
            if(selfieTurnStarted) {
                // (learning: the camera's turn moved by you vs where it went round)
                var turned = WrapAngle(camera->DirH - lastDirH);
                var went = WrapAngle(orbitYaw - lastOrbitYaw);
                // the body's turn since last frame: the camera turned with it
                var bodyTurned = WrapAngle(myBodyYaw - lastBodyYaw);
                // (learnt only while the body's still - then all the camera's turn is yours)
                if(MathF.Abs(bodyTurned) < 0.002f && MathF.Abs(turned) > 0.01f && MathF.Abs(went) > 0.01f && MathF.Abs(MathF.Abs(turned) - MathF.Abs(went)) < 0.3f * MathF.Abs(turned)) {
                    var sign = MathF.Sign(turned) == MathF.Sign(went) ? 1 : -1;
                    cameraTurnVotes = sign == cameraTurnSign ? 0 : cameraTurnVotes + 1;
                    if(cameraTurnVotes >= 8) { cameraTurnSign = sign; cameraTurnVotes = 0; }
                }
                if(MathF.Abs(bodyTurned) > 1e-5f && MathF.Abs(bodyTurned) < 1.5f) camera->DirH = WrapAngle(camera->DirH + cameraTurnSign * bodyTurned);
                // left / right: kept so far round each side of your face (from the way your body faces)
                var round = WrapAngle(orbitYaw + bodyTurned - myBodyYaw);
                // (+: round to your left - the phone hand's side; in the right hand: the limits swapped too)
                var kept = config.PhoneRightHand ? Math.Clamp(round, -SelfieMostLeft, SelfieMostRight) : Math.Clamp(round, -SelfieMostRight, SelfieMostLeft);
                if(kept != round) camera->DirH = WrapAngle(camera->DirH + cameraTurnSign * (kept - round));
            }
            lastBodyYaw = myBodyYaw;
            lastDirH = camera->DirH;
            lastOrbitYaw = orbitYaw;
            selfieTurnStarted = true;
        }
        var way = SafeNormal(Vector3.Transform(GameCameraWay, toModel), Vector3.UnitZ);
        var held = KeptInReach(way);
        return myArmKnown ? myLiveOffset : SelfieHold + held * SelfieReachAt(held);
    }

    private float selfieVMinWas, selfieVMaxWas, selfieUpSet, selfieDownSet;
    private nint selfieLimitCamera;

    private unsafe void EndSelfieCamera() {
        RestoreLookAtLift();
        if(!selfieStarted) return;
        selfieStarted = false;
        var manager = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager.Instance();
        var camera = manager != null ? manager->GetActiveCamera() : null;
        if(camera == null || (nint)camera != selfieLimitCamera) return;
        if(camera->DirVMin == -selfieUpSet) camera->DirVMin = selfieVMinWas;
        if(camera->DirVMax == selfieDownSet) camera->DirVMax = selfieVMaxWas;
        if(camera->DirVMin <= camera->DirVMax) camera->DirV = Math.Clamp(camera->DirV, camera->DirVMin, camera->DirVMax);
    }

    private static unsafe Vector3 CameraLookDirection() {
        var manager = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CameraManager.Instance();
        if(manager == null || manager->CurrentCamera == null) return Vector3.UnitZ;
        var camera = manager->CurrentCamera;
        var from = (Vector3)((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object*)camera)->Position;
        return SafeNormal((Vector3)camera->LookAtVector - from, Vector3.UnitZ);
    }

    /// <summary>Added to your state: your phone out, where it is (from your head), its look.</summary>
    private string PhoneState() {
        if(!phoneUp) return string.Empty;
        // (pairs see you as "Me" holds it - in a selfie, roughly where the phone really is: out where your camera's swung
        // it, held as Selfie holds it. Back: as "Me")
        // ("Me" after a selfie: where the selfie left it, as it was sent)
        var selfie = phoneCam == 0 && myArmKnown && float.IsFinite(myLiveOffset.X);
        // (from a selfie: held as "Others see" sets it - your own selfie screen keeps Selfie's)
        var me = selfie ? SeenSpot(myLiveOffset) : MeFromSelfie ? SeenSpot(lastSelfieOffset!.Value) : MeSpot;
        var holding = selfie || MeFromSelfie ? config.PhoneSeen : config.PhoneMe;
        var o = new Vector3(MathF.Round(me.X * 100) / 100, MathF.Round(me.Y * 100) / 100, MathF.Round(me.Z * 100) / 100);
        if(Vector3.Distance(o, phoneOffsetSent) > (selfie ? 0.04f : 0.015f)) phoneOffsetSent = o;   // (a selfie: only rough - not every wobble)
        var s = phoneOffsetSent;
        // (and how "Me" holds it - the arm, hand, fingers, head - and the phone's size: pairs pose you as you set it)
        // (only what differs from that set's defaults - pairs have the defaults themselves: as it comes, nothing's sent)
        var seen = selfie || MeFromSelfie;
        var values = holding.ToSync();
        var defaults = (seen ? PhonePose.SeenDefault() : PhonePose.MeDefault()).ToSync();
        var diff = new System.Text.StringBuilder();
        for(var i = 0; i < values.Length; i++)
            if(MathF.Abs(values[i] - defaults[i]) > 1e-4f)
                diff.Append(diff.Length > 0 ? "," : string.Empty).Append(i).Append(',').Append(values[i].ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
        var text = new System.Text.StringBuilder(FormattableString.Invariant($",\"ph\":[{s.X:0.##},{s.Y:0.##},{s.Z:0.##}],\"phk\":\"{PhoneLook}\""));
        if(seen) text.Append(",\"phw\":1");
        if(diff.Length > 0) text.Append(",\"phd\":[").Append(diff).Append(']');
        if(MathF.Abs(config.PhoneSize - 1) > 1e-4f) text.Append(FormattableString.Invariant($",\"phz\":{config.PhoneSize:0.###}"));
        if(config.PhoneRightHand) text.Append(",\"phs\":1");
        return text.ToString();
    }

    /// <summary>How a pair's hold is drawn now: eased toward how they say they hold it.</summary>
    private PhonePose? RemoteHeldShown(nint actor) =>
        RemoteFor(actor) is { PhoneHeld: { } held } r ? r.PhoneHeldShown is { } shown ? PhonePose.FromSync(shown, held) : held : null;

    /// <summary>The phone's size in this one's hand: a pair's as they set it (if their plugin says), else yours.</summary>
    private float PhoneSizeOf(nint holder) =>
        SelfActor() is { } me && me.Address == holder ? config.PhoneSize : RemoteFor(holder) is { } r && float.IsFinite(r.PhoneSize) ? r.PhoneSize : config.PhoneSize;

    private void ReceivePhone(RemotePlayer remote, System.Text.Json.JsonElement d) {
        remote.PhoneUp = false;
        if(!d.TryGetProperty("ph", out var a) || a.ValueKind != System.Text.Json.JsonValueKind.Array || a.GetArrayLength() != 3) return;
        if(!a[0].TryGetSingle(out var x) || !a[1].TryGetSingle(out var y) || !a[2].TryGetSingle(out var z)) return;
        if(!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z)) return;
        var spot = Vector3.Clamp(new Vector3(x, y, z), new Vector3(-1.6f), new Vector3(1.6f));   // (a selfie's at arm's length)
        if(Vector3.Distance(spot, remote.PhoneOffset) > 1e-4f) {
            // (moved: glide there from where it's drawn now, taking about as long as since the last move - so it keeps
            // moving between their updates, not jumping at each)
            var now = DateTime.UtcNow;
            remote.PhoneGlideTakes = Math.Clamp((float)(now - remote.PhoneChangedAt).TotalSeconds, 0.1f, 0.5f);
            remote.PhoneChangedAt = remote.PhoneGlideAt = now;
            remote.PhoneGlideFrom = remote.PhoneOffsetShown;
        }
        remote.PhoneOffset = spot;
        var look = d.TryGetProperty("phk", out var k) && k.ValueKind == System.Text.Json.JsonValueKind.String ? k.GetString() ?? string.Empty : string.Empty;
        // how they hold it: the set's defaults ("Me", or "Others see" from a selfie) with what they changed on top. (An
        // older plugin sends the whole set: taken as it is)
        var baseSet = Int(d, "phw", 0) == 1 ? PhonePose.SeenDefault() : PhonePose.MeDefault();
        if(d.TryGetProperty("phm", out var held) && held.ValueKind == System.Text.Json.JsonValueKind.Array && held.GetArrayLength() <= 64) {
            var values = new float[held.GetArrayLength()];
            var i = 0;
            foreach(var e in held.EnumerateArray()) values[i++] = e.TryGetSingle(out var f) ? f : float.NaN;
            remote.PhoneHeld = PhonePose.FromSync(values, config.PhoneMe);
        } else {
            var values = baseSet.ToSync();
            if(d.TryGetProperty("phd", out var diff) && diff.ValueKind == System.Text.Json.JsonValueKind.Array && diff.GetArrayLength() <= 128) {
                var at = -1;
                foreach(var e in diff.EnumerateArray()) {
                    if(at < 0) { at = e.TryGetInt32(out var slot) && slot >= 0 && slot < values.Length ? slot : int.MaxValue; continue; }
                    if(at != int.MaxValue && e.TryGetSingle(out var v) && float.IsFinite(v)) values[at] = v;
                    at = -1;
                }
            }
            remote.PhoneHeld = PhonePose.FromSync(values, baseSet);
        }
        remote.PhoneHand = Int(d, "phs", 0) == 1 ? 1 : 0;
        remote.PhoneSize = d.TryGetProperty("phz", out var z2) && z2.TryGetSingle(out var size) && float.IsFinite(size) ? Math.Clamp(size, 0.4f, 3f) : 1f;   // (not said: as it comes)
        remote.PhoneLook = TypePart(look) == PhoneType && HandlePart(look) is { } c ? LookKey(PhoneType, "silver", c) : LookKey(PhoneType, "silver", new Vector3(1f, 0.74545455f, 0.9884299f));
        remote.PhoneUp = true;
    }

    // ------------------------------------------------------------------ the arm and the phone (bone update)

    /// <summary>Every frame, with the leashes: the phones up - the arm holding it, the phone in the hand, the head
    /// turned to look at it (selfie: at the camera - it's where the phone is).</summary>
    // (each phone as put in its hand this frame - whoever's posed after that (carried: Carry.cs) takes it along)
    private readonly Dictionary<nint, (nint Phone, Vector3 At, Quaternion Turn)> phonePlaced = new();

    private unsafe void ApplyPhones(HashSet<nint> posed) {
        phonePlaced.Clear();
        var wanted = new List<(nint Who, Vector3 Offset, string Look, bool Show)>();
        if(SelfActor() is { } self && phoneUp) wanted.Add((self.Address, phoneOffset, PhoneLook, phoneCam == 2));
        foreach(var remote in remotes.Values)
            if(remote.Owner != 0 && remote.PhoneUp && ObjectAlive(remote.Owner)) {
                // (eased to where they say: a pair's selfie phone comes now and then, a few cm at a time - it glides there)
                // (each new spot of theirs glided to along the way from where it was drawn, over about the time between
                // their updates - then lightly eased on top, so the turns between legs are round too)
                var dtNow = Math.Clamp(lastDt, 0, 0.1f);
                if(!float.IsFinite(remote.PhoneOffsetShown.X) || !float.IsFinite(remote.PhoneGlideFrom.X)
                   || Vector3.Distance(remote.PhoneOffsetShown, remote.PhoneOffset) > 1.5f) {
                    remote.PhoneOffsetShown = remote.PhoneGlideFrom = remote.PhoneOffset;
                } else {
                    var t = Math.Clamp((float)(DateTime.UtcNow - remote.PhoneGlideAt).TotalSeconds / remote.PhoneGlideTakes, 0, 1);
                    var along = Vector3.Lerp(remote.PhoneGlideFrom, remote.PhoneOffset, t);
                    remote.PhoneOffsetShown = Vector3.Lerp(remote.PhoneOffsetShown, along, 1 - MathF.Exp(-dtNow * 18));
                }
                // (how they hold it: eased too - a mode change, a setting moved: no snap)
                if(remote.PhoneHeld is { } heldTo) {
                    var to = heldTo.ToSync();
                    if(remote.PhoneHeldShown is not { } shownHold || shownHold.Length != to.Length) remote.PhoneHeldShown = to;
                    else {
                        var k = 1 - MathF.Exp(-dtNow * 8);
                        for(var i = 0; i < to.Length; i++) shownHold[i] += (to[i] - shownHold[i]) * k;
                    }
                } else remote.PhoneHeldShown = null;
                wanted.Add((remote.Owner, remote.PhoneOffsetShown, remote.PhoneLook, true));
            }
        foreach(var (who, _, _, _) in wanted) if(!phoneWeight.ContainsKey(who)) phoneWeight[who] = 0;
        var recorded = new List<nint>();
        lock(eyeTargetsLock) eyeTargetsNext.Clear();
        foreach(var who in new List<nint>(phoneWeight.Keys)) {
            var item = wanted.Find(w => w.Who == who);
            var up = item.Who != 0;
            var w = Math.Clamp(phoneWeight[who] + (up ? lastDt : -lastDt) / 0.3f, 0, 1);
            phoneWeight[who] = w;
            if(!ObjectAlive(who)) { phoneWeight.Remove(who); continue; }
            var offset = up ? item.Offset : MeSpot;
            // (yours, selfie: worked out here from the camera as it is this very frame - not last frame's)
            var live = up && phoneCam == 0 && phoneSettled && gameCameraKnown && SelfActor() is { } liveSelf && liveSelf.Address == who;
            var hand = PoseArmWithPhone(who, offset, SmoothStep(w), w <= 0 && !up, live);
            if(SelfActor() is { } meNow && meNow.Address == who) { myPhoneKnown = hand != null && up; if(hand is { } mine) myPhoneAt = mine.At; }
            if(w <= 0 && !up) { phoneWeight.Remove(who); continue; }
            recorded.Add(who);
            if(!up || !item.Show) continue;   // (yours in Selfie / Back: the camera's on it - no phone made at all, none left lying about)
            // the phone itself: on its stand-in's first bone, in the hand
            WantLeashActor(who, PhoneSlot, item.Look);
            var phone = LeashActorOf(who, PhoneSlot);
            if(phone == 0 || hand is not { } h) continue;
            if(PlacePhone(phone, who, h.At, h.Turn)) { posed.Add(phone); phonePlaced[who] = (phone, h.At, h.Turn); }
        }
        lock(eyeTargetsLock) (eyeTargets, eyeTargetsNext) = (eyeTargetsNext, eyeTargets);
        // (the arms as we leave them: what Customize+ does to them after is measured next frame, and undone)
        if(recorded.Count > 0) {
            var all = new List<nint>(deltaActors);
            foreach(var who in recorded) { RecordPre(who); if(!all.Contains(who)) all.Add(who); }
            deltaActors = all.ToArray();
        }
    }

    // the hand round the phone: the fingers along its back (a little bent, the tips over its edge), the thumb on its
    // side - each joint's way in the hand's frame (fingers, out of the palm, across)
    private static readonly (string Joint, string Next, Vector3 Way)[] PhoneJoints = {
        ("j_hito_a", "j_hito_b", new(0.985f, 0.17f, 0.02f)), ("j_hito_b", "iv_hito_c", new(0.90f, 0.43f, 0.02f)),
        ("j_naka_a", "j_naka_b", new(0.985f, 0.17f, 0f)), ("j_naka_b", "iv_naka_c", new(0.90f, 0.43f, 0f)),
        ("j_kusu_a", "j_kusu_b", new(0.98f, 0.19f, -0.04f)), ("j_kusu_b", "iv_kusu_c", new(0.88f, 0.47f, -0.04f)),
        ("j_ko_a", "j_ko_b", new(0.97f, 0.22f, -0.10f)), ("j_ko_b", "iv_ko_c", new(0.86f, 0.50f, -0.08f)),
        ("j_oya_a", "j_oya_b", new(0.70f, 0.68f, 0.15f)), ("j_oya_b", "iv_oya_c", new(0.60f, 0.78f, 0.10f)),
    };

    /// <summary>The phone grip's joints, bent as set (0: straight, 1: as made).</summary>
    private (string Joint, string Next, Vector3 Way)[] PhoneGrip(PhonePose p) {
        var grip = new (string, string, Vector3)[PhoneJoints.Length];
        for(var i = 0; i < grip.Length; i++) {
            var (joint, next, way) = PhoneJoints[i];
            var bend = joint.StartsWith("j_oya") ? p.ThumbBend : p.FingerBend;
            var bent = Vector3.Lerp(Vector3.UnitX, way, Math.Clamp(bend, 0, 6));
            if(joint.StartsWith("j_oya")) bent.Z += p.ThumbAcross;
            grip[i] = (joint, next, SafeNormal(bent, way));
        }
        return grip;
    }

    private static Quaternion Degrees(Vector3 axis, float degrees) => Quaternion.CreateFromAxisAngle(axis, degrees * MathF.PI / 180);

    /// <summary>The left arm up holding the phone at <paramref name="offset"/> from the head (model space) - the screen
    /// toward the face - and the head (the neck, the chest a little) turned to look at it. Returns where the phone is in
    /// the hand (world) and its turn.</summary>
    private unsafe (Vector3 At, Quaternion Turn)? PoseArmWithPhone(nint actor, Vector3 offset, float weight, bool done, bool liveSelfie = false) {
        var pose = Pose(actor, out _);
        if(pose == null || pose->ModelInSync == 0 || !Root(actor, out var rootAt, out var rootTurn, out var rootScale)) return null;
        var body = HandBody(actor);
        var phoneSide = PhoneSideOf(actor);
        var s = SideName[phoneSide];
        int upper = BoneIndex(body, pose, $"j_ude_a_{s}"), fore = BoneIndex(body, pose, $"j_ude_b_{s}"), hand = BoneIndex(body, pose, $"j_te_{s}");
        int chestIndex = BoneIndex(body, pose, "j_sebo_c"), neckIndex = BoneIndex(body, pose, "j_kubi"), headIndex = BoneIndex(body, pose, "j_kao");
        if(upper < 0 || fore < 0 || hand < 0 || headIndex < 0) return null;
        // (how it's held: yours - the mode's own set; a pair's - as "Me")
        var p = SelfActor() is { } poseSelf && poseSelf.Address == actor ? MyPhonePose : RemoteHeldShown(actor) ?? config.PhoneMe;
        var touched = new HashSet<int>();
        var starts = new Dictionary<int, hkQsTransformf>();
        var trees = new List<int>(Subtree(body, pose, upper));
        trees.AddRange(Subtree(body, pose, chestIndex >= 0 ? chestIndex : neckIndex >= 0 ? neckIndex : headIndex));
        // (the phone's arm is the phone's; the rest - the other arm, perhaps grabbing - carries on from the hands)
        var phoneArm = new HashSet<int>(Subtree(body, pose, upper));
        foreach(var index in trees) {
            if(starts.ContainsKey(index)) continue;
            var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) continue;
            var start = phoneArm.Contains(index) ? StartOf(body, index, *bone) : StartAfterHands(body, actor, index, *bone);
            *bone = start;
            starts[index] = start;
        }
        if(done) {
            foreach(var index in starts.Keys) if(!HandsPosed(actor, index)) body.Last.Remove(index);
            return null;
        }
        // (the arm and hand from the skeleton's own rest, off the shoulder as animated - not the animation's twists: a sit
        // or a dance rolled the arm and wrist every which way under the pose)
        ResetToReference(body, pose, upper, touched);
        if(!Read(pose, headIndex, out var head, out _)) return null;
        // (where the body faces now - the chest's way round, as animated: a dance spins you, the phone goes round with you.
        // Everything below is set from it, not from the character's own facing)
        var yawHeading = Quaternion.Identity;
        var chestFull = Quaternion.Identity;
        if(chestIndex >= 0 && Read(pose, chestIndex, out _, out var chestTurn)) {
            chestFull = Quaternion.Normalize(chestTurn * Quaternion.Inverse(RestTurn(pose, chestIndex)));
            var chestForward = Vector3.Transform(Vector3.UnitZ, chestFull);
            if(chestForward.X * chestForward.X + chestForward.Z * chestForward.Z > 0.05f)
                yawHeading = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(chestForward.X, chestForward.Z));
        }
        // (the phone's held in the chest's frame - all of its turn: a flip takes the phone over with you. Yours in a selfie
        // goes where the camera is - so there only the chest's way round, unless the camera follows flips too)
        var isSelf = SelfActor() is { } selfNow && selfNow.Address == actor;
        var flipCamera = isSelf && liveSelfie && phoneCam == 0 && config.PhoneFlipCamera;
        var heading = liveSelfie && !flipCamera ? yawHeading : chestFull;
        Vector3 Body(Vector3 v) => Vector3.Transform(v, heading);
        if(isSelf) myChestUp = Vector3.Transform(Vector3.Transform(Vector3.UnitY, chestFull), rootTurn);
        if(!liveSelfie) offset = Body(offset);
        var outward = phoneSide == 0 ? 1f : -1f;   // (model +X: the character's left)
        if(liveSelfie) {
            // (yours: from the game camera's way this very frame - kept in the arm's reach, in the body's frame)
            var holdAt = Body(SelfieHold);
            if(phoneCam == 0) {
                var way = Vector3.Transform(SafeNormal(Vector3.Transform(GameCameraWay, Quaternion.Inverse(rootTurn)), Vector3.UnitZ), Quaternion.Inverse(yawHeading));
                var kept = Body(KeptInReach(way));
                // (the phone goes round as an arm does - round the shoulder, the arm stretched as set - and the camera on
                // it looks back at your face: so it's put where the camera's line out from your face meets the arm's reach)
                var faceAt = head + holdAt;
                var along = SelfieReach;
                if(ArmReach(pose, body, upper, fore, hand, out var shoulderAt, out var armReach)) {
                    along = Math.Clamp(RayToBall(faceAt, kept, shoulderAt, armReach), 0.1f, 1.5f);
                    if(SelfActor() is { } armSelf && armSelf.Address == actor) {
                        myShoulderAt = rootAt + Vector3.Transform(shoulderAt * rootScale, rootTurn);
                        myArmReach = armReach * rootScale.Y;
                        myArmKnown = true;
                    }
                }
                offset = holdAt + kept * along;
                myLiveOffset = Vector3.Transform(offset, Quaternion.Inverse(heading));   // (in the body's frame)
                if(isSelf) lastSelfieOffset = myLiveOffset;
            }
        }
        var spot = head + offset;
        // what the head and eyes look at: the phone - yours in a selfie: the camera itself (wherever it's been moved off the phone)
        var lookAt = spot;
        if(liveSelfie && phoneCam == 0 && CameraPosition(out var lensAt))
            lookAt = Vector3.Transform(lensAt - rootAt, Quaternion.Inverse(rootTurn)) / MathF.Max(rootScale.Y, 0.01f);
        var size = Math.Clamp(PhoneSizeOf(actor), 0.4f, 3f);
        // the head turned to look at the phone - the chest a little, the neck some, the head the rest (first: the
        // shoulder moves with the chest, the arm reaches from there)
        if(p.Look) {
            var restForward = Vector3.Transform(Vector3.UnitZ, Quaternion.Inverse(RestTurn(pose, headIndex)));
            Quaternion LookTurn(float share) {
                if(!Read(pose, headIndex, out var h, out var headTurn)) return Quaternion.Identity;
                var facing = SafeNormal(Vector3.Transform(restForward, headTurn), Vector3.UnitZ);
                var to = SafeNormal(lookAt - (h + Body(new Vector3(0, p.EyesUp, p.EyesForward))), facing);
                var angle = MathF.Acos(Math.Clamp(Vector3.Dot(facing, to), -1, 1));
                var most = Math.Clamp(p.LookMost, 0, 120) * MathF.PI / 180;
                var turn = FromTo(facing, to);
                if(angle > most && angle > 1e-4f) turn = Quaternion.Slerp(Quaternion.Identity, turn, most / angle);
                return Quaternion.Slerp(Quaternion.Identity, turn, Math.Clamp(share, 0, 1));
            }
            if(chestIndex >= 0 && p.ChestShare > 0 && Read(pose, chestIndex, out var chestAt, out _))
                RotateSubtree(body, pose, chestIndex, chestAt, LookTurn(p.ChestShare), touched);
            if(neckIndex >= 0 && p.NeckShare > 0 && Read(pose, neckIndex, out var neckAt, out _))
                RotateSubtree(body, pose, neckIndex, neckAt, LookTurn(p.NeckShare), touched);
            if(Read(pose, headIndex, out var headAt, out _)) RotateSubtree(body, pose, headIndex, headAt, LookTurn(1f), touched);
        }
        // the phone's way: its screen toward the face, its top up (as near as the screen's way lets it) - then turned as set
        var face = head + Body(new Vector3(0, p.HoldUp, p.HoldForward));
        if(SelfActor() is { } faceSelf && faceSelf.Address == actor) {
            myFaceAt = rootAt + Vector3.Transform(face * rootScale, rootTurn);
            myBodyScale = rootScale.Y;
            // (which way the body faces in the world - the character's turn and the animation's: the selfie camera turns with it)
            var facing = Vector3.Transform(Vector3.Transform(Vector3.UnitZ, yawHeading), rootTurn);
            myBodyYaw = MathF.Atan2(facing.X, facing.Z);
            myBodyYawKnown = true;
        }
        var screen = SafeNormal(face - spot, -Vector3.UnitZ);
        var top = SafeNormal(Vector3.UnitY - screen * Vector3.Dot(Vector3.UnitY, screen), Vector3.UnitZ);
        var across = Vector3.Cross(screen, top);
        // the hand behind it: the palm on its back (facing the face too), the fingers up its back - the arm reaches the wrist
        // there. The hand's own turn (tipped / turned as set) is then the hand's alone: round the wrist, the arm left as it
        // is - the phone goes round with the hand
        var palmAt = spot - screen * (PhoneThick / 2 * size + p.PalmOut) - top * p.Along * size;
        var wristGoes = palmAt - top * p.WristBack;
        var tilt = Degrees(across, p.HandTilt);
        var roll = Degrees(screen, p.HandRoll * outward);
        var handTurn = Quaternion.Normalize(roll * tilt);
        screen = SafeNormal(Vector3.Transform(screen, tilt), screen);
        top = SafeNormal(Vector3.Transform(Vector3.Transform(top, tilt), roll), top);
        var handSpot = wristGoes + Vector3.Transform(spot - wristGoes, handTurn);   // (where the phone ends up, the hand turned at the wrist)
        var pole = Body(new Vector3(outward * p.ElbowOut, -p.ElbowDown, -p.ElbowBack));
        // the shoulder goes with the arm: the collarbone turned part of the way toward where the hand's going (up / forward
        // / across - hardly down: a collarbone barely drops) - then the arm does the rest
        var collar = BoneIndex(body, pose, $"j_sako_{s}");
        if(collar >= 0 && p.ShoulderShare > 0 && Read(pose, collar, out var collarAt, out _) && Read(pose, upper, out var shoulderNow, out _)) {
            var nowWay = SafeNormal(shoulderNow - collarAt, Vector3.UnitX * outward);
            var goWay = SafeNormal(palmAt - collarAt, nowWay);
            if(goWay.Y < nowWay.Y) goWay = SafeNormal(new Vector3(goWay.X, nowWay.Y + (goWay.Y - nowWay.Y) * 0.25f, goWay.Z), goWay);
            var shrug = Quaternion.Slerp(Quaternion.Identity, FromTo(nowWay, goWay), Math.Clamp(p.ShoulderShare, 0, 1));
            var angle = 2 * MathF.Acos(Math.Clamp(MathF.Abs(shrug.W), 0, 1));
            var most = Math.Clamp(p.ShoulderMost, 0, 60) * MathF.PI / 180;
            if(angle > most && angle > 1e-4f) shrug = Quaternion.Slerp(Quaternion.Identity, shrug, most / angle);
            RotateSubtree(body, pose, collar, collarAt, shrug, touched);
        }
        ReachArm(body, pose, upper, fore, hand, wristGoes, pole, touched);
        if(PalmNormal(body, pose, phoneSide, out var palm, out var fingers, out _) && Read(pose, hand, out var wrist, out _))
            RotateSubtree(body, pose, hand, wrist, TurnFrame(fingers, palm, top, screen), touched);
        PoseFingers(body, pose, phoneSide, touched, 0, PhoneGrip(p));
        // (the phone's middle as the hand has it now - then the arm reached again by what it's off, twice: right on the spot)
        Vector3? CentreNow() {
            if(!PalmNormal(body, pose, phoneSide, out var n, out var f, out var c)) return null;
            var y = SafeNormal(n, screen);
            var z = SafeNormal(f - y * Vector3.Dot(f, y), top);
            return c + y * (PhoneThick / 2 * size + p.PalmOut) + z * p.Along * size + Vector3.Cross(y, z) * p.Across * outward;
        }
        for(var pass = 0; pass < 2; pass++) {
            if(CentreNow() is not { } centreNow || !Read(pose, hand, out var wristNow, out _)) break;
            var off = centreNow - handSpot;
            if(off.LengthSquared() < 1e-6f) break;
            ReachArm(body, pose, upper, fore, hand, wristNow - off, pole, touched);
            if(PalmNormal(body, pose, phoneSide, out palm, out fingers, out _) && Read(pose, hand, out wrist, out _))
                RotateSubtree(body, pose, hand, wrist, TurnFrame(fingers, palm, top, screen), touched);
        }
        // the wrist alone, as set: the hand (fingers and phone with it) turned round the wrist - bent back / forward, to
        // the side, twisted - the arm not moved at all
        if((p.WristBend != 0 || p.WristSide != 0 || p.WristTwist != 0)
            && PalmNormal(body, pose, phoneSide, out var wPalm, out var wFingers, out _) && Read(pose, hand, out var wWrist, out _)) {
            var along = SafeNormal(wFingers - wPalm * Vector3.Dot(wFingers, wPalm), top);
            var sideways = SafeNormal(Vector3.Cross(wPalm, along), across);
            var bend = Degrees(sideways, Math.Clamp(p.WristBend, -180, 180));
            var toSide = Degrees(wPalm, Math.Clamp(p.WristSide, -180, 180) * outward);
            var twist = Degrees(along, Math.Clamp(p.WristTwist, -180, 180) * outward);
            RotateSubtree(body, pose, hand, wWrist, Quaternion.Normalize(twist * toSide * bend), touched);
        }
        // the upper arm and forearm each twisted round its own length, as set - that bone alone (and its skin): the
        // elbow, forearm, hand and phone stay right where they are
        void TwistAlone(int index, int next, float degrees) {
            if(degrees == 0 || !Read(pose, index, out var from, out _) || !Read(pose, next, out var to, out _)) return;
            var length = to - from;
            if(length.LengthSquared() < 1e-8f) return;
            var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) return;
            var twist = Degrees(Vector3.Normalize(length), Math.Clamp(degrees, -180, 180) * outward);
            var rotation = Quaternion.Normalize(twist * new Quaternion(bone->Rotation.X, bone->Rotation.Y, bone->Rotation.Z, bone->Rotation.W));
            bone->Rotation.X = rotation.X; bone->Rotation.Y = rotation.Y; bone->Rotation.Z = rotation.Z; bone->Rotation.W = rotation.W;
            touched.Add(index);
        }
        TwistAlone(upper, fore, p.UpperTwist);
        // (the forearm's twist carries the hand round with it - fingers and phone too; the wrist stays where it is)
        if(p.ForeTwist != 0 && Read(pose, fore, out var foreAt, out _) && Read(pose, hand, out var twistWrist, out _) && (twistWrist - foreAt).LengthSquared() > 1e-8f)
            RotateSubtree(body, pose, fore, foreAt, Degrees(Vector3.Normalize(twistWrist - foreAt), Math.Clamp(p.ForeTwist, -180, 180) * outward), touched);
        foreach(var (index, start) in starts) {
            var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null || weight >= 0.999f || !touched.Contains(index)) continue;
            *bone = Blend(start, *bone, weight);
        }
        // the phone in the hand as posed: its back on the palm's skin, its middle up the fingers - then moved / turned as set
        (Vector3 At, Quaternion Turn)? result = null;
        if(PalmNormal(body, pose, phoneSide, out palm, out fingers, out var palmCentre)) {
            var y = SafeNormal(palm, screen);
            var z = SafeNormal(fingers - y * Vector3.Dot(fingers, y), top);
            var x = Vector3.Cross(y, z);
            var centre = palmCentre + y * (PhoneThick / 2 * size + p.PalmOut) + z * p.Along * size + x * p.Across * outward;
            var at = rootAt + Vector3.Transform(centre * rootScale, rootTurn);
            // (its own turn in the hand: tipped back / forward, turned on its long way, spun on the screen)
            var own = Degrees(Vector3.UnitX, p.Pitch) * Degrees(Vector3.UnitZ, p.Yaw * outward) * Degrees(Vector3.UnitY, p.Roll * outward);
            if(float.IsFinite(at.X)) result = (at, Quaternion.Normalize(rootTurn * Basis(x, y, z) * own));
            if(isSelf) myPhoneUp = SafeNormal(Vector3.Transform(Vector3.UnitZ, rootTurn * Basis(x, y, z) * own), Vector3.UnitY);   // (the phone's top as it's drawn: the flip camera's up)
        }
        // the face's, hair's, hat's own skeletons (hung on the head): turned with it - else only what's on the body's
        // skeleton (the ears) turned, and the head stayed put
        MoveHungSkeletons(actor, pose, starts);
        // the eyes (on the face's skeleton) on the phone too - what the head didn't turn the rest of the way. Only your
        // own, on your screen (you're the one looking through the phone's camera at them): a pair's head turns to
        // their phone, and that's enough
        if(p.Look && p.Eyes && SelfActor() is { } eyesSelf && eyesSelf.Address == actor) {
            // (aimed a little up / to the side, as set)
            var eyeFrom = head + Body(new Vector3(0, p.EyesUp, p.EyesForward));
            var v = lookAt - eyeFrom;
            var aimed = eyeFrom + v;
            // (the game aims the eyes before we turn the head - then the head's turn carries them on past the phone. So
            // it's given the phone as it'd be with our head turn undone: once the head's turned, the eyes land on it)
            if(starts.TryGetValue(headIndex, out var wasHead) && Read(pose, headIndex, out var headNowAt, out var headNowTurn)) {
                var wasTurn = Quaternion.Normalize(new Quaternion(wasHead.Rotation.X, wasHead.Rotation.Y, wasHead.Rotation.Z, wasHead.Rotation.W));
                var headTurned = Quaternion.Normalize(headNowTurn * Quaternion.Inverse(wasTurn));
                aimed = ToVector(wasHead.Translation) + Vector3.Transform(aimed - headNowAt, Quaternion.Inverse(headTurned));
            }
            var eyeAt = rootAt + Vector3.Transform(aimed * rootScale, rootTurn);
            if(lookAtHook != null) lock(eyeTargetsLock) eyeTargetsNext[actor] = eyeAt;
            else LookEyesAt(actor, spot, weight, p);   // (the game's look-at not found: the eye bones turned by hand)
        }
        // (Customize+ & co's turns on the arm undone: it's drawn where it's posed - the phone with it)
        if(config.CancelArmChanges && BodyFor(actor).LocalDelta != null && CancelAfterUs(BodyFor(actor), body, pose, upper, hand, out _, fingers: false))
            foreach(var index in Subtree(body, pose, upper)) touched.Add(index);
        // (your own selfie: the hand holding the phone shrunk away on your screen - it's right at the camera, it'd fill
        // the shot. Others see it as it is: their games pose your arm themselves)
        if((liveSelfie && phoneCam == 0 || isSelf && phoneUp && phoneCam == 1) && config.PhoneHideHand && Read(pose, hand, out var wristAt, out _)) {
            const float tiny = 0.01f;
            foreach(var index in Subtree(body, pose, hand)) {
                var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
                if(bone == null) continue;
                var t = wristAt + (ToVector(bone->Translation) - wristAt) * tiny;
                bone->Translation.X = t.X; bone->Translation.Y = t.Y; bone->Translation.Z = t.Z;
                bone->Scale.X *= tiny; bone->Scale.Y *= tiny; bone->Scale.Z *= tiny;
                touched.Add(index);
            }
        }
        foreach(var (index, start) in starts) {
            var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) continue;
            RememberAfterHands(body, actor, index, start, *bone, touched.Contains(index));
        }
        return result;
    }

    private static readonly string[] EyeBones = { "j_f_eye_l", "j_f_eye_r" };

    /// <summary>Each eyeball (the face's own skeleton - its bones in the body's model space) turned to look at
    /// <paramref name="at"/> (model space), as far as eyes go from where the head faces.</summary>
    private unsafe void LookEyesAt(nint actor, Vector3 at, float weight, PhonePose held) {
        var draw = ((GameCharacter*)actor)->GameObject.DrawObject;
        if(draw == null || draw->Object.GetObjectType() != FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.CharacterBase) return;
        var skeleton = ((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase*)draw)->Skeleton;
        if(skeleton == null || skeleton->PartialSkeletons == null) return;
        var most = Math.Clamp(held.EyesMost, 0, 45) * MathF.PI / 180;
        for(var p = 1; p < skeleton->PartialSkeletonCount; p++) {
            var partial = skeleton->PartialSkeletons[p].GetHavokPose(0);
            if(partial == null || partial->Skeleton == null || partial->ModelInSync == 0) continue;
            var bones = partial->Skeleton->Bones;
            foreach(var name in EyeBones) {
                var index = -1;
                for(var i = 0; i < bones.Length; i++) if(string.Equals(bones[i].Name.String, name, StringComparison.Ordinal)) { index = i; break; }
                if(index < 0) continue;
                var bone = BoneAt(partial, index, hkaPose.PropagateOrNot.DontPropagate);
                if(bone == null) continue;
                var eyeAt = ToVector(bone->Translation);
                var turnNow = Quaternion.Normalize(new Quaternion(bone->Rotation.X, bone->Rotation.Y, bone->Rotation.Z, bone->Rotation.W));
                // (where this eye looks now: its rest look, forward, as the head has turned it)
                var restForward = Vector3.Transform(Vector3.UnitZ, Quaternion.Inverse(RestTurn(partial, index)));
                var facing = SafeNormal(Vector3.Transform(restForward, turnNow), Vector3.UnitZ);
                var to = SafeNormal(at - eyeAt, facing);
                // (aimed a little up / to the side, as set - for eyes that look a touch off)
                var side = Quaternion.Identity;
                to = Vector3.Transform(to, side);
                to = SafeNormal(to, to);
                var angle = MathF.Acos(Math.Clamp(Vector3.Dot(facing, to), -1, 1));
                var turn = FromTo(facing, to);
                if(angle > most && angle > 1e-4f) turn = Quaternion.Slerp(Quaternion.Identity, turn, most / angle);
                turn = Quaternion.Slerp(Quaternion.Identity, turn, Math.Clamp(weight, 0, 1));
                var result = Quaternion.Normalize(turn * turnNow);
                bone->Rotation.X = result.X; bone->Rotation.Y = result.Y; bone->Rotation.Z = result.Z; bone->Rotation.W = result.W;
                // (what's on it now remembered as written - so a frozen face isn't turned again on top next frame)
                var key = ((nint)partial, index);
                leashFaceWritten[key] = leashFaceWritten.TryGetValue(key, out var was) && was.Valid
                    ? new Written { Valid = true, Base = was.Base, Result = *bone } : new Written { Valid = false };
            }
        }
    }

    /// <summary>The phone's stand-in: kept by its holder, its first bone (the phone's model) where the hand has it.</summary>
    private unsafe bool PlacePhone(nint phone, nint holder, Vector3 at, Quaternion turn) {
        var pose = MinionPose(phone, out var skeleton);
        if(pose == null || skeleton == null) return false;
        if(!phoneBone.TryGetValue(phone, out var index) || index < 0) phoneBone[phone] = index = LeashBone(pose, "j_leash_00");
        if(index < 0) return false;
        if(((GameObjectStruct*)phone)->DrawObject is var shown && shown != null && !shown->IsVisible) shown->IsVisible = true;
        // (kept where the phone is, a little big: the game culls it by where it stands - left at the feet, the phone
        // vanished with the camera up by the face)
        PlaceStandIn(phone, skeleton, at, 2f);
        var root = skeleton->Transform;
        var rootAt = (Vector3)root.Position;
        Quaternion rootTurn = root.Rotation;
        var rootScale = MathF.Max(root.Scale.Y, 0.01f);
        var toModel = Quaternion.Inverse(rootTurn);
        var holderScale = Root(holder, out _, out _, out var hs) ? hs.Y : 1f;
        var k = Math.Clamp(PhoneSizeOf(holder), 0.4f, 3f) * holderScale / rootScale;
        var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
        if(bone == null) return false;
        var t = Vector3.Transform(at - rootAt, toModel) / rootScale;
        var q = Quaternion.Normalize(toModel * turn);
        bone->Translation.X = t.X; bone->Translation.Y = t.Y; bone->Translation.Z = t.Z; bone->Translation.W = 1;
        bone->Rotation.X = q.X; bone->Rotation.Y = q.Y; bone->Rotation.Z = q.Z; bone->Rotation.W = q.W;
        bone->Scale.X = bone->Scale.Y = bone->Scale.Z = k; bone->Scale.W = 1;
        return true;
    }

    // ------------------------------------------------------------------ the viewfinder (UI - drawn with the game's UI hidden too)

    /// <summary>(Dev) Framing guides on the screen: the biggest 1:1 / 16:9 frame that fits, centred - a crop's edges.</summary>
    private void DrawPhoneGuides() {
        if(!config.PhoneGuideSquare && !config.PhoneGuideWide) return;
        var viewport = ImGui.GetMainViewport();
        var draw = ImGui.GetForegroundDrawList();
        var scale = ImGuiHelpers.GlobalScale;
        void Frame(float aspect, Vector4 colour, string label) {
            var size = viewport.Size;
            var w = MathF.Min(size.X, size.Y * aspect);
            var h = w / aspect;
            var min = viewport.Pos + (size - new Vector2(w, h)) / 2;
            var max = min + new Vector2(w, h);
            var c = ImGui.ColorConvertFloat4ToU32(colour);
            draw.AddRect(min, max, c, 0, ImDrawFlags.None, 2 * scale);
            // (thirds, faint)
            var faint = ImGui.ColorConvertFloat4ToU32(colour with { W = colour.W * 0.35f });
            for(var i = 1; i < 3; i++) {
                draw.AddLine(new Vector2(min.X + w * i / 3, min.Y), new Vector2(min.X + w * i / 3, max.Y), faint, 1);
                draw.AddLine(new Vector2(min.X, min.Y + h * i / 3), new Vector2(max.X, min.Y + h * i / 3), faint, 1);
            }
            draw.AddText(min + new Vector2(6, 4) * scale, c, label);
        }
        if(config.PhoneGuideWide) Frame(16f / 9f, new Vector4(0.4f, 0.85f, 1f, 0.9f), "16:9");
        if(config.PhoneGuideSquare) Frame(1f, new Vector4(1f, 0.75f, 0.3f, 0.9f), "1:1");
    }

    /// <summary>(Selfie / Back, the grid on) The phone's shot: 16:9 in the middle with its thirds - outside it black,
    /// as a phone's screen shows it. Drawn under every window (ours and other plugins'): it covers none of them.</summary>
    private void DrawPhoneShot(bool lines) {
        if(!phoneUp || !config.PhoneGrid || phoneCam is not (0 or 1)) return;
        var viewport = ImGui.GetMainViewport();
        var draw = ImGui.GetBackgroundDrawList();
        var size = viewport.Size;
        var w = MathF.Min(size.X, size.Y * 16f / 9f);
        var h = w * 9f / 16f;
        var min = viewport.Pos + (size - new Vector2(w, h)) / 2;
        var max = min + new Vector2(w, h);
        var end = viewport.Pos + size;
        var black = ImGui.ColorConvertFloat4ToU32(new Vector4(0, 0, 0, 1));
        if(min.X > viewport.Pos.X + 0.5f) { draw.AddRectFilled(viewport.Pos, new Vector2(min.X, end.Y), black); draw.AddRectFilled(new Vector2(max.X, viewport.Pos.Y), end, black); }
        if(min.Y > viewport.Pos.Y + 0.5f) { draw.AddRectFilled(viewport.Pos, new Vector2(end.X, min.Y), black); draw.AddRectFilled(new Vector2(viewport.Pos.X, max.Y), end, black); }
        // (the thirds - faint white, as a phone's grid; not with the game's UI hidden - the black stays)
        if(!lines) return;
        var line = ImGui.ColorConvertFloat4ToU32(new Vector4(1, 1, 1, 0.35f));
        var thick = MathF.Max(1, ImGuiHelpers.GlobalScale);
        for(var i = 1; i < 3; i++) {
            draw.AddLine(new Vector2(min.X + w * i / 3, min.Y), new Vector2(min.X + w * i / 3, max.Y), line, thick);
            draw.AddLine(new Vector2(min.X, min.Y + h * i / 3), new Vector2(max.X, min.Y + h * i / 3), line, thick);
        }
    }

    private void DrawPhoneScreen() {
        // (the game's UI hidden: the phone's hidden with it - its bar, the grid's lines, the guides; the black round the
        // shot and the heads-up stay)
        if(GameGui.GameUiHidden) { DrawPhoneShot(false); return; }
        if(phoneUp || devWindow.IsOpen) DrawPhoneGuides();
        if(!phoneUp) return;
        DrawPhoneShot(true);
        var viewport = ImGui.GetMainViewport();
        var scale = ImGuiHelpers.GlobalScale;
        var case4 = new Vector4(config.PhoneCaseColor ?? new Vector3(1f, 0.74545455f, 0.9884299f), 1);
        var min = viewport.Pos + new Vector2(viewport.Size.X / 2 - 220 * scale, viewport.Size.Y - 100 * scale);
        var max = min + new Vector2(440 * scale, 70 * scale);
        // the controls along the bottom of the screen
        var buttons = new Vector2(max.X - min.X, 44 * scale);
        var barAt = new Vector2((min.X + max.X) / 2 - buttons.X / 2, max.Y - buttons.Y - 18 * scale);
        // (moved where you dragged it - kept as a share of the screen, so it stays put at another size; always all on
        // screen, the signs' and faces' bars above it too)
        if(phoneBarDrag is { } dragAt) barAt = dragAt;
        else if(config.PhoneBarAt is { } share) barAt = viewport.Pos + share * viewport.Size;
        var stackAbove = 82 * scale;
        barAt = Vector2.Clamp(barAt, viewport.Pos + new Vector2(0, stackAbove), viewport.Pos + viewport.Size - buttons);
        DrawSignBar(barAt, buttons.X);
        ImGui.SetNextWindowPos(barAt, ImGuiCond.Always);
        ImGui.SetNextWindowSize(buttons, ImGuiCond.Always);
        ImGui.SetNextWindowBgAlpha(0.35f);
        var flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing |
                    ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoNav;
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 22 * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 14 * scale);
        if(ImGui.Begin("##slappyphone", flags)) {
            var swatch = ImGui.GetContentRegionAvail().Y;
            var tick = ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X + ImGui.CalcTextSize("Grid").X;
            var width = (buttons.X - ImGui.GetStyle().WindowPadding.X * 2 - ImGui.GetStyle().ItemSpacing.X * 7 - swatch * 3 - tick) / 4;
            var size = new Vector2(width, swatch);
            // the handle: drag it to move the bars (double-click: back to where they start)
            ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, swatch / 2);
            ImGui.PushFont(Dalamud.Interface.UiBuilder.IconFont);
            ImGui.Button(Dalamud.Interface.FontAwesomeExtensions.ToIconString(Dalamud.Interface.FontAwesomeIcon.ArrowsAlt) + "##phonemove", new Vector2(swatch, swatch));
            ImGui.PopFont();
            ImGui.PopStyleVar();
            if(ImGui.IsItemActive() && ImGui.IsMouseDragging(ImGuiMouseButton.Left, 0)) {
                phoneBarDrag = (phoneBarDrag ?? barAt) + ImGui.GetIO().MouseDelta;
            } else if(phoneBarDrag is { } dropped) {
                phoneBarDrag = null;
                config.PhoneBarAt = (Vector2.Clamp(dropped, viewport.Pos + new Vector2(0, stackAbove), viewport.Pos + viewport.Size - buttons) - viewport.Pos) / viewport.Size;
                Save();
            }
            if(ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left)) { phoneBarDrag = null; config.PhoneBarAt = null; Save(); }
            if(ImGui.IsItemHovered() && !ImGui.IsItemActive()) ImGui.SetTooltip("Drag to move the phone's bars. Double-click: back to the bottom middle.");
            ImGui.SameLine();
            // the case's colour (put on once you let go of the picker - each colour's a new phone made)
            var colour = phoneCaseDraft ?? config.PhoneCaseColor ?? new Vector3(1f, 0.74545455f, 0.9884299f);
            ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, swatch / 2);
            if(ImGui.ColorButton("##phonecase", new Vector4(colour, 1), ImGuiColorEditFlags.NoTooltip, new Vector2(swatch, swatch))) ImGui.OpenPopup("##phonecasepick");
            ImGui.PopStyleVar();
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("The case's colour");
            if(ImGui.BeginPopup("##phonecasepick")) {
                if(ImGui.ColorPicker3("##phonecasecolour", ref colour, ImGuiColorEditFlags.NoSidePreview | ImGuiColorEditFlags.NoSmallPreview)) phoneCaseDraft = colour;
                ImGui.EndPopup();
            }
            if(phoneCaseDraft is { } draft && !ImGui.IsMouseDown(ImGuiMouseButton.Left)) {
                phoneCaseDraft = null;
                config.PhoneCaseColor = draft;
                Save();
            }
            ImGui.SameLine();
            // which hand: L / R - the other one mirrors everything (where it's held, the arm, the camera's side)
            ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, swatch / 2);
            if(ImGui.Button((config.PhoneRightHand ? "R" : "L") + "##phonehand", new Vector2(swatch, swatch))) { config.PhoneRightHand = !config.PhoneRightHand; Save(); }
            ImGui.PopStyleVar();
            if(ImGui.IsItemHovered()) ImGui.SetTooltip($"Held in your {(config.PhoneRightHand ? "right" : "left")} hand - click to swap (everything mirrored). In Selfie, a right click anywhere swaps it too.");
            ImGui.SameLine();
            void Mode(string label, int mode) {
                var on = phoneCam == mode;
                if(on) ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(case4.X * 0.8f, case4.Y * 0.8f, case4.Z * 0.8f, 1));
                if(ImGui.Button(label, size)) phoneCam = mode;
                if(on) ImGui.PopStyleColor();
                ImGui.SameLine();
            }
            Mode("Selfie", 0);
            Mode("Back", 1);
            Mode("Me", 2);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("The camera back to normal - see yourself holding the phone.");
            if(ImGui.Button("Close", size)) PutPhoneAway();
            // the grid (and the black round the shot) - on / off, remembered
            ImGui.SameLine();
            ImGui.SetCursorPosY(ImGui.GetCursorPosY() + MathF.Max(0, (swatch - ImGui.GetFrameHeight()) / 2));
            var grid = config.PhoneGrid;
            ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 3 * scale);
            if(ImGui.Checkbox("Grid##phonegrid", ref grid)) { config.PhoneGrid = grid; Save(); }
            ImGui.PopStyleVar();
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Selfie / Back: the shot's grid (thirds), black outside it.");
        }
        ImGui.End();
        ImGui.PopStyleVar(2);
    }
}
