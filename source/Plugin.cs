using System.Collections.Generic;
using System;
using Dalamud.Configuration;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Game.Command;
using Dalamud.Hooking;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace GrabbySlappy;

[Serializable]
public sealed class Settings : IPluginConfiguration {
    public int Version { get; set; } = 35;
    public bool Enabled = true;
    public bool InGpose = true, InDuty = false;   // also works in GPose / in duties (never in combat)
    public int Key = (int)VirtualKey.MENU;      // hold this to grab / slap (Alt to start)
    public int GroupKey = (int)VirtualKey.CONTROL; // hold this instead to grab / slap both cheeks or both breasts at once
    public int HandLockKey = (int)VirtualKey.L;                     // press: your hands stay where they hold (again: let go). 0 = not set
    public bool DebugLog;                       // logging on (/slappy debug, or the dev window) - off by default: nothing logged but errors
    public bool PerfLog;                        // (dev) the time each step takes, logged every few seconds
    public bool LegacyWasOn;                    // (legacy movement switched to standard while following - to put back)
    public bool LeadStrangersTest;             // (test, dev only) another player who isn't synced: led / leashed on your screen too, held and placed like a real pair
    public bool RealPairs = true;               // a pair walking with you: their real character held and placed by us (else a copy)
    public bool HoldHandsToggle;                // the hold hands key: pressed once on / once off (else held)
    public int UndressKey;                      // press, a hand on someone (or yourself): what's worn where the hand placed last is comes off (Glamourer) - a pair is asked first
    public Dictionary<int, UndressPiece> UndressAs = new();   // per piece (Glamourer's slot): what it becomes taken off - none: nothing (OptionsWindow.cs)
    public Dictionary<int, int> UndressWith = new();          // an accessory's slot -> the piece it comes off with
    public int LetGoKey;                        // press: every hand lets go, no walking together (pairs holding yours let go too)
    public int HoldHandsKey;                    // hold: hold hands with your target / the nearest whitelisted pair (they come over); let go: hands part
    public int UpDownMirrorKey = (int)VirtualKey.OEM_PERIOD;                 // press: group grabs mirror up / down too (one up, the other down); again: back. 0 = not set
    public bool ReachTo8;                       // (once: everyone's reach taken up to the new 8 m - it was 4.5)
    // what someone you haven't set anything for starts with (the cog's Consent tab): asked each time unless ticked - grabs and slaps shown unless unticked
    public bool DefHandsOk, DefLeashOk, DefCarryOk, DefKissOk, DefUndressOk, DefDpsOk;
    public bool DefTouchOk = true;
    public float MaxDistance = 8f;            // camera to body, metres (times the character's size)
    public float Strength = 1f;                 // slap and grab size
    public float PullLimit = 1f;                // how far a grab may drag (times each part's limit)
    public float Bounce = 1f;                   // spring speed, 100% at most (lower = slower, heavier wobble)
    public bool Butt = true, Breasts = true, Belly = true, Thighs = true, Penis = true, Balls = true, Ears = true, Tail = true;
    public bool Self = true, Others = true;
    public bool RueBelly;                      // belly: the iv_fukubu_phys soft bones instead of j_sebo_a
    public bool ThighJiggleBones;              // thighs: the iv_daitai_phys soft bones instead of j_asi_a
    public bool ShowCircles;
    public bool MeshPick = true;               // pick parts on the body's real skin (circles only where it isn't known)
    public float PickDistance = 48f;           // how near the mouse a skin dot has to be to be picked (pixels)
    // grab with hands: your character reaches out with a hand (out of reach: the normal grab)
    public bool UseHands = true;
    public bool GrabApproach;
    public bool HandSlaps = true;              // a click (a slap) with hands on: your hand swings in and slaps it (if it reaches)           // grabbing someone out of your hand's reach: you walk over to them (the button held), then grab
    public float HandDistance = 0.001f;         // closer (-) / further (+) than the example grip, metres (dev setting: the dev / tuning window)
    public float FingerCurl = 35f, ThumbCurl = 20f;   // degrees per joint
    public float PalmTurn;                      // turns the hand round the palm's facing, degrees
    public float ElbowDrop = 0.3f;              // how much the elbow sinks
    // the penis grip's elbow: which way it points (out to the side / down / back), turned round the arm's line,
    // kept clear of your body, eased between frames
    public float ElbowOut = 1f, ElbowDown = 0.5f, ElbowBack = 0.35f, ElbowTurn;
    public bool AvoidBody = false;
    public bool ElbowFlip;
    // grabbing someone else: where your fingers turn from pointing down to up - this far below (-) / above (+) your
    // shoulder, in cm (butt / breasts), blended over this many cm
    public float FlipHeightButt = -40f, FlipHeightBreasts = -12f, FlipBlend = 15f;
    public float LetGoPast = 50f;              // how far past your arm's length (percent) a held spot can get before the hand lets go
    public float FaceAwayAngle = 100f;          // someone else this far round from where you face (degrees): the hand lets go
    // the thumb (all grips): where it points before it's curled onto the skin, and how it bends
    public float ThumbSpread, ThumbLift, ThumbTwist, ThumbHinge;   // degrees
    public float ThumbBaseBend = 20f, ThumbTipBend = 40f;          // degrees at full curl                      // if the elbow bends backwards (a skeleton set up the other way)
    public float ArmClearance = 1f;             // times the arm's thickness used to keep it out of the body
    public float ElbowEase = 6f;                // how quickly the elbow follows (higher: snappier)
    public float ShoulderHelp = 0.12f;          // how much the collarbone turns toward the reach (0: not at all)
    public float PenisRadius = 0.018f;
    public float TailRadius = 0.025f;          // how thick a held tail / ear is (metres, on a usual body): the fingers wrap round it
    public float EarRadius = 0.01f;
    public float PenisFit = 1f;
    public bool MoreArmExamples = true;         // the elbow: the worked-out example arms used too, where no posed one is near (hips, thighs, shoulders from the side...)
    public bool SteadyElbows = false;           // a held arm's elbow kept where it was (turned with your upper body), not wherever the animation swings it
    public bool PenisAdaptiveGrip = true;      // the penis grip made for where the arm comes from (else the one grip from the animation)
    public float PenisGripTilt = 15f;           // (degrees) the hand slanted along the shaft, the thumb's way
    public float PenisHandDistance;            // the penis grip's own hand distance (metres): 0 = palm right on it
    public bool SnapToSkin = true;             // hands: palm onto the real skin (read from the models), fingers curl till they touch it
    public bool WrapFingers = true;            // penis grip: fingers bend to touch the tube (off: just the animation's grip)                // measured from the model: how snug (the wheel sets it)         // the tube the hand wraps round the penis (radius, metres; the wheel sets it)
    public float ThumbOpen = 1f;               // penis grip: how far the thumb swings out as the grip loosens
    // breast / butt grips, on top of the example poses: side, up, forward (cm), turn, tilt, roll (deg),
    // finger curl, thumb curl (deg), elbow (deg)
    public float[] BreastTune = new float[TuneLength], ButtTune = new float[TuneLength];
    public const int TuneLength = 9;
    public float[] TuneFor(ZoneKind kind) {
        if(kind == ZoneKind.Breasts) { if(BreastTune == null || BreastTune.Length != TuneLength) BreastTune = new float[TuneLength]; return BreastTune; }
        if(ButtTune == null || ButtTune.Length != TuneLength) ButtTune = new float[TuneLength];
        return ButtTune;
    }
    public bool FlipPalm;                       // if the palm faces the wrong way
    public bool HandDebug;                      // test mode: draw the arm, target and palm            // false: nothing is drawn, the parts can still be grabbed and slapped
    public float ClickTime = 0.18f;             // a press shorter than this is a slap, longer is a grab
    // sync: pairs see each other's grabs (through the Slappy & Grabby server)
    public bool CancelArmChanges = true;        // while a hand grabs: undo Customize+ & co's changes on that arm (drawn as posed)
    public bool NpcsThroughTeleports = true;    // a led NPC's copy comes along through teleports / zone changes
    public bool KeepNpcsInView = true;          // a led NPC: a copy on your screen walks with you (never drops out of range)
    public bool LeadByHand = true;              // holding someone's hand and slow-walking: they walk along (on your screen)
    public bool ClickMoveTest = false;          // test: Shift + left-click the ground to walk there
    public bool VanillaFollow = false;          // led by the hand / on a leash: your game's own /follow does the walking (not the plugin's)
    public bool WalkWithPair = true;            // a pair leading you by the hand: your character walks with them (the game's movement input - instead of /follow)
    public float LeadTrail = 0.05f;             // leading by the hand: how far they walk behind your shoulder, more the quicker you go (0 = level beside you)
    public float LeadStart = 0.4f;              // leading by the hand: the trail / drag they start with as you set off (eased to the sliders over the catch up time)
    public float LeadSettle = 1f;                // leading by the hand: how long (seconds) after setting off the trail / drag takes to ease to the sliders
    public bool PhoneEyesByGame;                // (off - it crashed the game for some characters) the eyes aimed at the phone through the game's own look-at
    public bool DelayedFollowDrawn;             // ...and on your own screen you're still drawn at your spot beside them
    public List<uint> KeybindJobs = new();      // the keys only work on these jobs (none: all of them)
    public int KeybindHuds;                     // ...only in these HUD layouts (a bit each, 1 to 4; none: any)
    public bool KeybindNoWeapon;                // ...never with your weapon drawn
    public int SlideKey = 0x04;                 // held: the hand / the mouth slides over the skin after the mouse (the middle mouse button, unless changed)
    public int LeftHandKey = 0x01, RightHandKey = 0x02;   // which button is which hand's (grab / slap): the left and the right mouse button, unless changed
    public int CrouchKey;                       // held: the mouse wheel takes you down and back up (Crouch.cs). 0 = not set
    public int KissKey;                         // held: the mouse kisses (lips on a spot of skin) - whether kissing mode's on or not. 0 = not set
    public bool KissCrouch = true;              // a kiss too low for a lean: crouched, down on the knees to it
    public bool GrabCrouchOn;                   // (experimental - off unless ticked) a grab out of the arms' reach: the legs take the body to it; was GrabCrouch
    public int KissSounds = 1;                  // (which kisses are heard: 0 none, 1 regular, 2 wet, 3 suckles)
    public float[] CarryNudges = System.Array.Empty<float>();   // (per way of carrying: the carried one moved left, up, forward - metres)
    public float DelayedFollowSeconds = 1f;   // ...by about this long (a little more or less from one stretch to the next)
    public bool DelayedFollowing;               // following a pair by the hand: after them, a little late and a little off - not with them to the centimetre
    public float LeashChainScale = 1f;          // your leashes' chains: their links bigger / smaller, on top of their size (0.5 .. 2)
    public float LeashClearance = 0.19f;       // on a leash: how far the chain keeps off the leashed one's chest / belly (m)
    public float LeashClipForward = 0.044f;     // on a leash: the clip, in front of the neck bone (m)
    public float LeashClipDown = -0.004f;        // on a leash: the clip, below the neck bone (m)
    public float LeashSize = 1.5f;                // on a leash: the whole leash bigger / smaller (longer too)
    public float LeashThickness = 1f;           // on a leash: the chain's links thicker / thinner (same length)
    public float LeashPull = 1.15f;             // (old: one distance for everyone - the spots below now)
    // on a leash: where each one walks - left hand's 1st, 2nd, 3rd, then the right hand's. Angle: round from right behind
    // you toward that hand's side (degrees, negative: past behind to the other side); distance from you (m) - closer
    // than that they stay put, further they're pulled along
    public float[] LeashSpotAngle = { 28f, 76f, 109f, 38f, 75f, 110f };
    public float[] LeashSpotDistance = { 1.15f, 1.36f, 1.72f, 1.44f, 1.65f, 1.74f };
    // ...walking them in front of you instead (/slappy cpose): angle round from straight ahead toward that hand's side
    public float[] LeashFrontAngle = { 20f, 46f, 70f, 20f, 46f, 70f };
    public float[] LeashFrontDistance = { 1.45f, 1.20f, 1.58f, 1.45f, 1.20f, 1.58f };
    public bool LeashScaleByBody = true;        // on a leash: the leash (and how far they walk) sized to the leashed one
    public float LeashBodyHeight = 1.45f;       // ...the neck height (m) the leash is made for: taller ones get a bigger one
    public bool LeashYankOnClick = true;        // a click on someone on your leash (or on their name in the leashes window) yanks it
    public int LeashMode;                       // on a leash: 0 they're pulled along behind you, 1 you walk them in front, 2 free (nobody's led)
    public bool LeashRingSlides = true;         // the collar's ring slides round the neck toward the one pulling (no chain through the body)
    public float LeashClipBack = 0.07f;         // ...the collar's back: how far behind the neck bone (m)
    public float LeashHandleThick = 1f;       // the leash's hand loop: the strap that much thicker (it was a thin flat band)
    public float LeashHandleTwist;              // ...turned about its own length (degrees)
    public float LeashHandleLength = 1f;     // ...the hand loop shorter (it was 28 cm long)
    public float LeashHandleWidth = 1f;       // ...and wider (it was 8 cm across - no hand fit in it)
    public float LeashGripOut = 0.029f;          // where the strap sits in the fist: out from the palm (m)
    public float LeashGripAlong = 0.011f;       // ...toward the fingertips (m)
    public float LeashGripSide = -0.009f;                 // ...toward the thumb / little finger (m)
    public float LeashGripCurl = 55f;           // the fingers curled on that much tighter round the strap (degrees)
    public float LeashThumbCurl = -16f;                // ...and the thumb curled on in over the fingers (degrees; negative: out)
    // carrying a free leash (both hands): the arms - upper arms out / forward, forearms in / up (degrees) - and each hand's
    // palm turned up (0: the palms face each other) and bent up / in at the wrist; [0] the handle hand, [1] the clip hand
    public float CarryUpperOut = 21.2f, CarryUpperForward = 15.6f, CarryForeIn = 8.4f, CarryForeUp = 6.2f;
    public float[] CarryPalmRoll = { 77f, -16f };
    public float[] CarryWristUp = { -53f, 0f };
    public float[] CarryWristIn = { -29f, -22f };
    public bool LeashBend = true;                    // (test) a taller one on a smaller one's leash bends down toward the hand holding it
    public bool LeashBendAlways;                // (test) ...whatever their heights
    public float LeashBendMax = 80f;            // ...at most this far (degrees, the whole back and neck together)
    public float LeashBendRange = 0.05f;        // ...that far once they're this much taller (necks' heights, m); less, less
    public float LeashBendHead = 0f;
    public float LeashBendArmsHang = 0.5f;        // ...the arms left hanging as they were (1), or swung along with the body (0)          // ...and the head turned back up that much of it (looking at them, not the floor)
    public float LeashFrontArm = 25f;           // walking them in front: the leash hands' arms swung forward (degrees)
    public float LeashFrontForearm = 20f;       // ...and the forearms on up a little more (degrees)
    public bool LeashYank = true;               // click a leash's chain (or Ctrl / Alt + click the one on it): a yank
    public float LeashYankBend = 40f;           // ...they're jerked over toward your hand this far (degrees)
    public float LeashYankStep = 0f;         // ...and pulled a step toward you (m)
    public float LeashYankArm = 45f;            // ...your arm jerking back (degrees)
    public bool LeashYankAnimOn = true;         // ...and they play a stagger (the game's own animation)
    public string LeashYankAnim = "normal/damage";   // ...which one (its name: the hard-landing stagger)
    public float LeashDistanceScale = 1f;       // on a leash: how far they walk from you - all the spots nearer / further (x)
    public bool LeashWindow = true;             // the leashes window opens when you clip a leash on someone
    public string LeashSkin = "steel";          // the leash's look: the last one picked
    public string LeashType = "chain";          // ...its kind (chain, thin, leather...)
    public float LeashRetractMax = 3f;          // a retractable leash: as far as its cord goes (m)
    public float LeashReelSize = 1f;            // a retractable leash: how big its reel and handle are
    public float LeashPlugBack = 0.07f, LeashPlugDown = 0.04f, LeashPlugTilt = 0.4f;   // the plug: where it sits (from the hip joints), how it's tipped up
    public float LeashNippleOut = 0.02f, LeashNippleDown;   // the nipple clamps: out from the breast's tip, down
    public float LeashRingAlong = 0.12f, LeashRingSize = 1f;   // the penis ring: how far along the shaft (0 base, 1 tip), how big
    public float LeashCrotchOut = 0.03f, LeashCrotchDown = 0f;  // a leash clipped to the crotch (chastity): out in front of it, down
    public float LeashNippleSkinOut = 0.006f;
    public float LeashMinionOut = 0.003f;
    public bool LeashKneel = true;              // clipping a leash on somewhere well below your hand (a minion): you kneel down to it
    public bool LeashVanillaTest;              // (dev test: the leash's stand-in left a plain Wind-Up Leviathan - none of our files)
    public float LeashKneelBelow = 0.35f;       // ...this far below (m)       // a leash on a minion: this far out of its skin   // ...put on a spot (Ctrl + click on the breast): this far out of the skin
    public float LeashCuffBackOut = 0.14f, LeashCuffBackUp = 0.02f, LeashCuffFrontOut = 0.22f, LeashCuffFrontUp = 0.06f;   // cuffed hands: where (from the hips)
    public PhonePose PhoneMe = PhonePose.MeDefault(), PhoneSelfie = PhonePose.SelfieDefault(), PhoneBack = PhonePose.BackDefault();   // how the phone's held in each mode ("Me": what pairs see too)
    public PhonePose PhoneSeen = PhonePose.SeenDefault();   // how pairs see you hold it from a selfie (and "Me" after one) - your selfie screen stays as Selfie
    public System.Collections.Generic.Dictionary<string, SignPlace> SignPlaces = new();   // (each hand sign: where it's held - HandSigns.cs)
    public bool DpsOn = true;                   // DPS: the shaft bent into a pair's spot (/slappy pussy | butthole | mouth)
    public bool DpsShowSpots = true;            // your spots shown on you - while their settings are open in the DPS tab
    public DpsHole[]? DpsHoles;                 // your three spots: pussy, butthole, mouth (Dps.cs)
    public System.Numerics.Vector2? FightBarAt;                 // (the fight bar moved: its corner, as a share of the screen; null: bottom middle)
    public System.Numerics.Vector2? PhoneBarAt;                 // (the phone's bars moved: their corner, as a share of the screen; null: bottom middle)
    public Dictionary<string, System.Numerics.Vector2> PhoneCamRace = new() { ["Lalafell F"] = new(-0.011f, 0.167f), ["Lalafell M"] = new(-0.011f, 0.167f) };   // (the selfie camera per race / body: right (X), up (Y) - as drawn, times your size)
    public float PhoneCamHeight = -0.274f;                           // (the selfie / back camera straight up (+) or down (-) - world up, times your size)
    public float PhoneSitDown = 0.2f;
    public bool PhoneLight = true;                              // (the phone's light while its camera's up - only you see it)
    public float PhoneLightBrightness = 0.1f, PhoneLightRange = 3f, PhoneLightOut = 0f;   // (how bright, how far it reaches (x size), out from the lens toward the face (m, x size))
    public System.Numerics.Vector3 PhoneLightColour = new(1f, 0.95f, 0.88f);   // (its colour - a warm white)                           // (the phone camera brought down while sat - /sit, /groundsit)
    public string SignFile = string.Empty;                      // (dev: the Blender export to try signs from)
    // (below: the phone's settings from before each mode had its own - read once, into the three above; the camera's,
    // the limits, the guides, the size and the case are still used from here)
    // (counted on your own game only - never sent)
    public int StatSlapsGiven, StatSlapsTaken, StatHandsHeld, StatLeashesClipped, StatTimesLeashed;
    public bool PhoneGrid = true;               // the phone's grid (and black outside the shot) in Selfie / Back - the bar's "Grid"
    public bool PhoneRightHand;                 // the phone in the right hand: every mode's setup mirrored
    public bool PhoneNoticeOff;                 // the phone's "very unfinished" heads-up: don't show it again
    // the phone camera's field of view - radians, as the game (and Cammy) have it: the game's own is 0.78, zooming in to
    // 0.69. As it comes out, and how far the wheel zooms in / out (a notch: the game's own step, 5 degrees)
    public float PhoneFovStart = 0.78f, PhoneFovLeast = 0.4f, PhoneFovMost = 0.78f;
    public System.Numerics.Vector3? PhoneCaseColor = new(1f, 0.74545455f, 0.9884299f);   // the selfie phone: its case's colour (sRGB)
    public float PhoneSize = 1f, PhoneReach = 0.29f, PhoneFingerOpen = 0.45f, PhoneBackOut = 0.03f, PhoneAlong = 0.026f, PhonePalmOut = 0.069f;
    // (the phone in the hand: across it, its own turn; the hand / arm holding it; where "Me" holds it; the head looking at it)
    public float PhoneAcross = 0.015f, PhonePitch = 5f, PhoneYaw = 18f, PhoneRoll = 68f;
    public float PhoneHandTilt = 33f, PhoneHandRoll = -102f, PhoneWristBack = -0.1f, PhoneElbowOut = 2f, PhoneElbowDown = 2f, PhoneElbowBack = 2f;
    public float PhoneFingerBend = 3f, PhoneThumbBend = 1.1f, PhoneThumbAcross = -1f;
    public float PhoneMeX = 0.133f, PhoneMeY = 0.157f, PhoneMeZ = 0.301f, PhoneDistance = 0.82f;
    public bool PhoneLook = true, PhoneEyes = true, PhoneHideUi = true, PhoneGuideSquare, PhoneGuideWide, PhoneHideHand = true;
    public float PhoneCamToward = -0.072f, PhoneCamUp = 0.297f, PhoneCamSide = -0.138f, PhoneSelfieLeft = 89f, PhoneSelfieRight = 15f, PhoneSelfieUp = 74f, PhoneSelfieDown = 60f, PhoneSelfieLowFar = 1f, PhoneArmDown, PhoneArmForward, PhoneArmSide, PhoneArmStretch = 0.89f, PhoneShoulderShare = 0.3f, PhoneShoulderMost = 31f;
    public bool PhoneFlipCamera;   // (experimental: the selfie camera set by hand - rolls / flips with your body)   // (the selfie camera off the phone - the arm stays where it is)
    public float PhoneEyesMost = 28f, PhoneEyesAimUp = -13f, PhoneEyesAimSide = 11f, PhoneHoldUp, PhoneHoldForward;
    public float PhoneChestShare = 0.12f, PhoneNeckShare = 0.5f, PhoneLookMost = 93f, PhoneEyesUp = -0.05f, PhoneEyesForward = -0.05f;
    public System.Numerics.Vector3? LeashHandleColor;   // ...its handle's colour (sRGB) - null: the skin's own leather
    public bool LeashPicker = true;             // (no longer used: /slappy leash always shows the picker)
    public System.Collections.Generic.Dictionary<string, Plugin.LeashSkinLook>? LeashSkinLooks;   // (dev) skins as tuned - else as they come
    public bool LeashHandleV2;                  // (once: the hand loop's stretching put back to none - the new loop's made the right size)
    public bool LeashGlowCleared;               // (once: tuned skins' glow put to 0)
    public float LeashReach = 1.5f;             // clipping a leash on: only someone this close (m, apart on the ground)
    public float LeashKeepApart = 0.55f;        // on a leash: how close two leashed ones (or one and you) can stand (m)
    public bool LeashShowSpots;                 // dev: the six spots drawn round you
    public bool LeashPlaceNow;                  // dev: the leashed ones put on their spots at once (standing too)
    public bool Sounds = true;                  // sounds (the leash's chain and clip...)
    public float SoundVolume = 0.75f;              // their loudness (on top of the game's sound effects volume)
    public bool SoundsMutedTabbedOut = true;       // no sounds while the game isn't the window in front
    public float SoundDistance = 15f;              // how far from the camera they're still heard (m, 5-35) - full loudness within a tenth of it
    public float LeadDrag = 0.08f;              // leading by the hand: how sluggishly they take your steps - getting going a moment after you (0 = at once)
    public bool WalkWhenHolding = true;         // holding someone's hand: you slow-walk (your walk toggle, put back after)
    public bool PairCopies = true;              // a synced pair you lead: a copy of them walks with you on your screen (smooth; their mods on it)
    public bool MatchFacing = true;             // test: walking with a pair / click-to-move keeps the facing (strafing / backpedalling) instead of turning to run
    public bool FollowWhenLed = true;           // a pair holding your hand walks off: your game follows them (/follow)
    public bool SyncEnabled = true;
    public string SyncServer = string.Empty;    // empty: the default server
    public string DevKey = string.Empty;
    public bool AutoPair = true;
    public System.Collections.Generic.List<AutoPairPref> AutoPairPrefs = new();   // (per auto pair: paused, no hand holding / leash requests)                       // auto-pair with people another sync plugin syncs you with (AutoPair.cs)        // (the dev's tools: unlocked by the dev key - /slappy devkey)
    // the sync code is per character: these two are the character logged in now's (SyncOwner's) - the others' are kept
    // in CharacterSyncs, and swapped in when you log in with them (Sync.cs)
    public string SyncKey = string.Empty;       // our secret (the sync code is made from it); never shown
    public System.Collections.Generic.List<SyncPair> SyncPairs = new();
    public ulong SyncOwner;                     // the character (content id) SyncKey / SyncPairs are for - 0: the first one you log in with
    public System.Collections.Generic.Dictionary<string, CharacterSync> CharacterSyncs = new();
    // each character's sync code, as first seen (their hash -> code): another code claiming them later isn't taken
    public System.Collections.Generic.Dictionary<string, CodePin> CodePins = new();

    // the belly / thighs are on with either their vanilla bones or their soft-bone option
    // ears and tail: not grabbable for now (their settings kept - back on by setting this true)
    public const bool LooseGrabOn = false;

    public bool ZoneOn(ZoneKind kind) => kind switch {
        // (the belly isn't one of the zones any more)
        ZoneKind.Butt => Butt, ZoneKind.Breasts => Breasts, ZoneKind.Belly => false, ZoneKind.Thighs => Thighs || ThighJiggleBones,
        ZoneKind.Penis => Penis, ZoneKind.Skin or ZoneKind.Hand => UseHands, ZoneKind.Ears => Ears && LooseGrabOn, ZoneKind.Tail => Tail && LooseGrabOn, _ => Balls,
    };
}

/// <summary>
/// Slappy &amp; Grabby: hold a key, then click a part of a character to slap it or hold the click to grab and pull it.
/// It springs back with a jiggle. Only you see it, unless sync is on (then players you paired with do too).
/// </summary>
public sealed partial class Plugin : IDalamudPlugin {
    [PluginService] public static IDalamudPluginInterface Interface { get; private set; } = null!;
    [PluginService] public static ICommandManager Commands { get; private set; } = null!;
    [PluginService] public static IObjectTable Objects { get; private set; } = null!;
    [PluginService] public static IPluginLog RawLog { get; private set; } = null!;
    [PluginService] public static IChatGui Chat { get; private set; } = null!;
    public static readonly GatedLog Log = new(() => RawLog);
    /// <summary>Logging on (Settings.DebugLog) - off, the plugin logs nothing but errors.</summary>
    public static bool LoggingOn;
    [PluginService] public static IGameGui GameGui { get; private set; } = null!;
    [PluginService] public static IFramework Framework { get; private set; } = null!;
    [PluginService] public static IKeyState Keys { get; private set; } = null!;
    [PluginService] public static IGameInteropProvider Interop { get; private set; } = null!;
    [PluginService] public static ISigScanner Scanner { get; private set; } = null!;
    [PluginService] public static IClientState Client { get; private set; } = null!;
    [PluginService] public static ICondition Conditions { get; private set; } = null!;
    [PluginService] public static IDataManager Data { get; private set; } = null!;
    [PluginService] public static ITargetManager Targets { get; private set; } = null!;
    [PluginService] public static IGameConfig GameConfig { get; private set; } = null!;
    [PluginService] public static INamePlateGui NamePlates { get; private set; } = null!;
    [PluginService] public static IAddonLifecycle AddonLifecycle { get; private set; } = null!;

    // every name it answers to (all open the settings)
    private static readonly string[] CommandNames = { "/slappy", "/grabby", "/slappygrabby", "/slappyandgrabby", "/slappy&grabby" };
    // the game's render call, after animation has posed the characters (the same place Customize+ edits bones)
    private const string RenderSignature = "E8 ?? ?? ?? ?? 48 81 C3 ?? ?? ?? ?? BF ?? ?? ?? ?? 33 ED";
    private delegate nint RenderDelegate(nint a1, nint a2, nint a3, int a4);

    private readonly Settings config;
    private readonly WindowSystem windows = new("GrabbySlappy");
    private readonly WindowSystem devWindows = new("GrabbySlappyDev");   // (the dev window: stays with the game's UI hidden)
    private readonly SettingsWindow settingsWindow;
    private readonly OptionsWindow optionsWindow;
    internal readonly Window tuningWindow;
    private Hook<RenderDelegate>? renderHook;
    private string hookProblem = string.Empty;

    public Plugin() {
        config = Interface.GetPluginConfig() as Settings ?? new Settings();
        // (the leash skins: no glow - any tuned with some had it put to 0, once)
        if(!config.LeashGlowCleared) {
            if(config.LeashSkinLooks != null) foreach(var look in config.LeashSkinLooks.Values) if(look != null) look.Glow = 0;
            config.LeashGlowCleared = true;
        }
        // (the new hand loop - a real leash's, riveted, lined: made the size it should be, so the old loop's stretching
        // goes back to none, once)
        config.VanillaFollow = false;   // (its tick's gone: the plugin does the walking)
        if(config.LeftHandKey == 0) config.LeftHandKey = 0x01;
        if(config.RightHandKey == 0) config.RightHandKey = 0x02;
        if(config.SlideKey == 0) config.SlideKey = 0x04;
        if(!config.ReachTo8) {
            if(config.MaxDistance < 8f) config.MaxDistance = 8f;
            config.ReachTo8 = true;
        }
        if(!config.LeashHandleV2) {
            config.LeashHandleThick = 1f; config.LeashHandleLength = 1f; config.LeashHandleWidth = 1f;
            config.LeashHandleV2 = true;
        }
        LoggingOn = config.DebugLog;
        Log.Warning($"[NPC copy] Slappy & Grabby {typeof(Plugin).Assembly.GetName().Version} loaded (keep NPCs in view: {config.KeepNpcsInView})");
        // vanilla and soft-bone belly / thighs are one or the other
        if(config.RueBelly && config.Belly) { config.Belly = false; Save(); }
        if(config.ThighJiggleBones && config.Thighs) { config.Thighs = false; Save(); }
        if(config.Version < 2) {
            // circles start hidden now
            config.ShowCircles = false;
            config.Version = 2;
            Save();
        }
        if(config.Version < 3) {
            // duties start off now
            config.InDuty = false;
            config.Version = 3;
            Save();
        }
        if(config.Version < 4) {
            // the penis fit starts from the measured thickness again
            config.PenisFit = 1f;
            config.Version = 4;
            Save();
        }
        if(config.Version < 5) {
            // the hand distance is now from the example grip (0 = as in it)
            config.HandDistance = 0;
            config.Version = 5;
            Save();
        }
        if(config.Version < 6) {
            // the butt grip's tuning became its default: the sliders start from it again
            config.ButtTune = new float[Settings.TuneLength];
            config.Version = 6;
            Save();
        }
        if(config.Version < 7) {
            // the butt grip's second tuning became its default too
            config.ButtTune = new float[Settings.TuneLength];
            config.Version = 7;
            Save();
        }
        if(config.Version < 8) {
            // hands touch the real skin now: 0 = just touching (an old "closer" would push them in)
            config.HandDistance = 0;
            config.Version = 8;
            Save();
        }
        if(config.Version < 9) {
            // the shoulder helps much less now
            config.ShoulderHelp = 0.12f;
            config.Version = 9;
            Save();
        }
        if(config.Version < 10) {
            // the thumb is the example's now: its tuning starts from there
            config.ThumbSpread = config.ThumbLift = config.ThumbTwist = config.ThumbHinge = 0;
            config.ThumbBaseBend = 20f;
            config.Version = 10;
            Save();
        }
        if(config.Version < 11) {
            config.PenisFit = 1f;   // (the wheel had pushed it to the top)
            config.Version = 11;
            Save();
        }
        if(config.Version < 12) {
            config.FlipHeightButt = -40f;   // (tuned in game)
            config.Version = 12;
            Save();
        }
        if(config.Version < 13) {
            config.WalkWithPair = true;     // (on by default now: walking together with pairs)
            config.Version = 13;
            Save();
        }
        if(config.Version < 14) {
            config.LetGoPast = 30f;         // (tuned in game)
            config.Version = 14;
            Save();
        }
        if(config.Version < 15) {
            // (the sync defaults, as set in game: connected, walking with pairs, slow-walking hand in hand, copies, keeping facing)
            config.SyncEnabled = true;
            config.FollowWhenLed = true;
            config.WalkWithPair = true;
            config.ClickMoveTest = false;
            config.WalkWhenHolding = true;
            config.PairCopies = true;
            config.MatchFacing = true;
            config.Version = 15;
            Save();
        }
        if(config.Version < 16) {
            // (walking hand in hand: tuned in game)
            config.LeadTrail = 0.05f;
            config.LeadStart = 0.4f;
            config.LeadSettle = 1f;
            config.LeadDrag = 0.08f;
            config.Version = 16;
            Save();
        }
        if(config.Version < 17) {
            // (the settings everyone gets - most of them only changeable in the dev window now)
            config.Enabled = true; config.InGpose = true; config.InDuty = false;
            config.Key = (int)VirtualKey.MENU; config.GroupKey = (int)VirtualKey.CONTROL;
            config.HandLockKey = (int)VirtualKey.L; config.UpDownMirrorKey = (int)VirtualKey.OEM_PERIOD;
            config.MeshPick = true; config.PickDistance = 48f; config.ShowCircles = false; config.UseHands = true;
            config.LeadByHand = true; config.KeepNpcsInView = true; config.NpcsThroughTeleports = true;
            config.Butt = config.Breasts = config.Belly = config.Thighs = config.Penis = config.Balls = true;
            config.RueBelly = false; config.ThighJiggleBones = false;
            config.Self = true; config.Others = true;
            config.Strength = 1f; config.PullLimit = 1f; config.Bounce = 1f;
            config.SyncEnabled = true; config.FollowWhenLed = true; config.WalkWithPair = true; config.WalkWhenHolding = true;
            config.LeadTrail = 0.05f; config.LeadStart = 0.4f; config.LeadSettle = 1f; config.LeadDrag = 0.08f;
            config.PairCopies = true; config.MatchFacing = true;
            config.MaxDistance = 8f; config.ClickTime = 0.18f;
            config.Version = 17;
            Save();
        }
        if(config.Version < 18) {
            // (in duties: off to start with - turned on by hand only)
            config.InDuty = false;
            config.Version = 18;
            Save();
        }
        if(config.Version < 19) {
            // (auto-pair with sync plugin pairs around you: on to start with)
            config.AutoPair = true;
            config.Version = 19;
            Save();
        }
        if(config.Version < 20) {
            // (the dev's selfie as it was before a bad suggestion: put back - its arm's length as it worked out then)
            config.PhoneCamToward = -0.109f; config.PhoneCamUp = 0.268f; config.PhoneCamSide = -0.032f;
            config.PhoneHoldUp = -0.043f;
            config.PhoneSelfieDown = 85f;
            config.PhoneSelfieLowFar = 1f;
            config.PhoneReach = 0.29f;
            config.Version = 20;
            Save();
        }
        if(config.Version < 21) {
            // (and once more for those who got 0.1.433's bad selfie suggestion: put back as it was)
            config.PhoneCamToward = -0.109f; config.PhoneCamUp = 0.268f; config.PhoneCamSide = -0.032f;
            config.PhoneHoldUp = -0.043f; config.PhoneHoldForward = 0.074f;
            config.PhoneSelfieDown = 85f;
            config.PhoneSelfieLowFar = 1f;
            config.PhoneReach = 0.29f;
            config.Version = 21;
            Save();
        }
        if(config.Version < 22) {
            // (the experimental flip camera: shelved - off)
            config.PhoneFlipCamera = false;
            config.Version = 22;
            Save();
        }
        if(config.Version < 23) {
            // (the phone's modes got their own settings each: all three start as the one set there was)
            config.PhoneMe = PhonePose.FromOld(config);
            config.PhoneSelfie = PhonePose.FromOld(config);
            config.PhoneBack = PhonePose.FromOld(config);
            config.Version = 23;
            Save();
        }
        if(config.Version < 24) {
            // (Back: held as in "Me" now - its own settings only where the camera is: out in front of your face, up / down)
            config.PhoneBack.BackOut = 0.35f;
            config.PhoneBack.HoldUp = 0;
            config.Version = 24;
            Save();
        }
        if(config.Version < 25) {
            // (walking over to someone out of your hands' reach: off unless turned on - Settings, under the keys)
            config.GrabApproach = false;
            config.Version = 25;
            Save();
        }
        if(config.Version < 26) {
            // (sounds heard up to 15 m by default now, 35 at most)
            config.SoundDistance = 15f;
            config.Version = 26;
            Save();
        }
        if(config.Version < 27) {
            // (the hand distance is a dev setting now - everyone starts from the fixed one it was locked at, not an old value)
            config.HandDistance = 0.001f;
            config.Version = 27;
            Save();
        }
        if(config.Version < 28) {
            // (the phone zoom's new defaults - only where the old ones were still as they came)
            if(MathF.Abs(config.PhoneFovLeast - 0.35f) < 1e-4f) config.PhoneFovLeast = 0.45f;
            if(MathF.Abs(config.PhoneFovMost - 1.2f) < 1e-4f) config.PhoneFovMost = 1.25f;
            config.Version = 28;
            Save();
        }
        if(config.Version < 29) {
            // (the phone's new defaults - only where the old ones were still as they came)
            static bool Was(float now, float old) => MathF.Abs(now - old) < 1e-4f;
            if(Was(config.PhoneFovLeast, 0.45f)) config.PhoneFovLeast = 0.4f;
            if(Was(config.PhoneFovMost, 1.25f)) config.PhoneFovMost = 0.78f;
            if(Was(config.PhoneCamUp, 0.171f)) config.PhoneCamUp = 0.297f;
            if(Was(config.PhoneSelfieUp, 80f)) config.PhoneSelfieUp = 74f;
            if(Was(config.PhoneSelfieDown, 69f)) config.PhoneSelfieDown = 60f;
            if(config.PhoneCaseColor is { } cc && Was(cc.X, 1f) && Was(cc.Y, 0.21363634f) && Was(cc.Z, 0.9642566f)) config.PhoneCaseColor = new(1f, 0.74545455f, 0.9884299f);
            var sp = config.PhoneSelfie;
            if(Was(sp.HoldUp, 0.081f)) sp.HoldUp = 0.053f;
            if(Was(sp.ArmStretch, 0.95f)) sp.ArmStretch = 0.9f;
            if(Was(sp.HandRoll, -100f)) sp.HandRoll = -180f;
            if(Was(sp.WristBack, 0.15f)) sp.WristBack = 0.182f;
            if(Was(sp.ElbowOut, 2f)) sp.ElbowOut = 5f;
            config.Version = 29;
            Save();
        }
        if(config.Version < 30) {
            // ("Others see": new - its defaults)
            config.PhoneSeen = PhonePose.SeenDefault();
            config.Version = 30;
            Save();
        }
        if(config.Version < 31) {
            // ("Others see": the arm less stretched by default - only where it was still as it came)
            if(MathF.Abs(config.PhoneSeen.ArmStretch - 0.76f) < 1e-4f) config.PhoneSeen.ArmStretch = 0.66f;
            config.Version = 31;
            Save();
        }
        if(config.Version < 32) {
            // (the penis grip's slant: less - more laid the fingers along it, no wrap)
            if(MathF.Abs(config.PenisGripTilt - 20f) < 1e-4f) config.PenisGripTilt = 15f;
            config.Version = 32;
            Save();
        }
        if(config.Version < 33) {
            // (keeping the arm out of the body: off for now - it swung the elbow about; steady elbows: off too)
            config.AvoidBody = false;
            config.SteadyElbows = false;
            config.Version = 33;
            Save();
        }
        if(config.Version < 34) {
            // (reaching / letting go: half again past your arm's length, not 30%)
            if(MathF.Abs(config.LetGoPast - 30f) < 1e-4f) config.LetGoPast = 50f;
            config.Version = 34;
            Save();
        }
        if(config.Version < 35) {
            // (the selfie / back camera straight down as tuned in game)
            if(MathF.Abs(config.PhoneCamHeight) < 1e-5f) config.PhoneCamHeight = -0.274f;
            config.Version = 35;
            Save();
        }
        settingsWindow = new SettingsWindow(this);
        windows.AddWindow(settingsWindow);
        optionsWindow = new OptionsWindow(this);
        windows.AddWindow(optionsWindow);
        devWindow = new DevWindow(this);
        devWindows.AddWindow(devWindow);
        tuningWindow = new TuningWindow(this);
        windows.AddWindow(tuningWindow);
        leashWindow = new LeashWindow(this);
        windows.AddWindow(leashWindow);
        carryWindow = new CarryWindow(this);
        windows.AddWindow(carryWindow);
        leashPickWindow = new LeashPickWindow(this);
        windows.AddWindow(leashPickWindow);
        // Dalamud hides plugin drawing in GPose by default - and the grab / slap overlay is drawing, so keep it on there
        Interface.UiBuilder.DisableGposeUiHide = true;
        Interface.UiBuilder.DisableCutsceneUiHide = true;   // and in cutscenes
        Interface.UiBuilder.DisableUserUiHide = true;       // and with the game's UI hidden (the grabbing still works then)
        Interface.UiBuilder.Draw += OnDraw;
        Framework.Update += OnFrameworkUpdate;
        Interface.UiBuilder.OpenMainUi += OpenSettings;
        Interface.UiBuilder.OpenConfigUi += OpenSettings;
        foreach(var name in CommandNames)
            Commands.AddHandler(name, new CommandInfo((_, args) => {
                var arg = args.Trim();
                // (the dev's tools: only for the dev's character)
                if(arg.Equals("floor", StringComparison.OrdinalIgnoreCase)) { if(IsDev()) StartFloorProbe(); }
                else if(arg.Equals("tuning", StringComparison.OrdinalIgnoreCase)) { if(IsDev()) tuningWindow.Toggle(); }
                else if(arg.Equals("freeze", StringComparison.OrdinalIgnoreCase)) { if(IsDev()) ToggleFreezeTest(); }
                else if(arg.Equals("debug", StringComparison.OrdinalIgnoreCase)) {
                    // (anyone: logging on / off - for a bug we can't see ourselves)
                    config.DebugLog = !config.DebugLog;
                    LoggingOn = config.DebugLog;
                    Save();
                    Chat.Print($"[Slappy & Grabby] debug logging {(config.DebugLog ? "on - /slappy debug again to turn it off" : "off")}");
                }
                else if(arg.Equals("dev", StringComparison.OrdinalIgnoreCase)) { if(IsDev()) devWindow.Toggle(); }
                else if(arg.StartsWith("devkey ", StringComparison.OrdinalIgnoreCase)) {
                    config.DevKey = arg[7..].Trim();
                    Save();
                    if(IsDev()) Chat.Print("[Slappy & Grabby] dev tools on (/slappy dev).");
                }
                else if(arg.Equals("stop", StringComparison.OrdinalIgnoreCase) || arg.Equals("letgo", StringComparison.OrdinalIgnoreCase) || arg.Equals("let go", StringComparison.OrdinalIgnoreCase) ||
                        arg.Equals("let go all", StringComparison.OrdinalIgnoreCase) || arg.Equals("letgoall", StringComparison.OrdinalIgnoreCase)) {
                    LetGoOfEverything("/slappy " + arg.ToLowerInvariant());
                    Chat.Print("[Slappy & Grabby] let go of everything - hands, leashes, walking with anyone.");
                }
                else if(arg.Equals("redress", StringComparison.OrdinalIgnoreCase) || arg.Equals("dress", StringComparison.OrdinalIgnoreCase)) RedressCommand();
                else if(arg.Equals("dress target", StringComparison.OrdinalIgnoreCase) || arg.Equals("redress target", StringComparison.OrdinalIgnoreCase)) RedressTargetCommand();
                else if(DpsCommandText(arg)) { }
                else if(arg.Equals("fight", StringComparison.OrdinalIgnoreCase)) FightCommand(string.Empty);
                else if(arg.StartsWith("fight ", StringComparison.OrdinalIgnoreCase)) FightCommand(arg[6..].Trim());
                else if(arg.Equals("hold", StringComparison.OrdinalIgnoreCase)) HoldCommand();
                else if(arg.Equals("yank", StringComparison.OrdinalIgnoreCase)) YankCommand();
                else if(arg.Equals("unleash", StringComparison.OrdinalIgnoreCase)) {
                    Chat.Print(SlipLeashes() ? "[Slappy & Grabby] slipped off the leash - it can't go back on you for 30 seconds." : "[Slappy & Grabby] you aren't on anyone's leash.");
                }
                else if(arg.Equals("leash", StringComparison.OrdinalIgnoreCase)) LeashCommand(null);
                else if(arg.StartsWith("leash ", StringComparison.OrdinalIgnoreCase)) LeashCommand(arg[6..].Trim());
                else if(arg.Equals("phone", StringComparison.OrdinalIgnoreCase)) PhoneCommand();
                else if(arg.Equals("cpose", StringComparison.OrdinalIgnoreCase)) ChangePose();
                else if(arg.Equals("carry", StringComparison.OrdinalIgnoreCase)) CarryCommand();
                else if(arg.Equals("kiss", StringComparison.OrdinalIgnoreCase)) KissCommand();
                else if(arg.Equals("carries", StringComparison.OrdinalIgnoreCase)) {
                    if(carries.Count > 0) carryWindow.Toggle();
                    else Chat.Print("[Slappy & Grabby] you aren't carrying anyone.");
                }
                else if(arg.Equals("leashes", StringComparison.OrdinalIgnoreCase)) {
                    if(leashLines.Count > 0) leashWindow.Toggle();
                    else Chat.Print("[Slappy & Grabby] nobody's on your leash.");
                }
                else if(arg.Length == 0) settingsWindow.Toggle();
                else Chat.Print("[Slappy & Grabby] /slappy - settings. /slappy leash [type] - a leash in your hands. /slappy leashes - who's on them. /slappy phone - the phone. /slappy cpose - the leash pose, or (holding hands / carrying) the next way of it. /slappy carry - pick your target up (a pair, or an NPC; up to 4), on them again: put down. /slappy carries - who you carry. /slappy hold - hold hands with your target (again: let go). /slappy yank - yank your leash. /slappy stop (or letgo) - let go of everything. /slappy unleash - slip off a pair's leash. /slappy redress - back on, what the undress key took off. /slappy dress target - asks your target (a pair) to get dressed again. /slappy top <pussy | butthole | mouth> - DPS: yours into your target's (a pair); /slappy bot <...> - theirs into yours. /slappy dps - its settings (and, in GPose, who gives and receives). /slappy fight - invites your target (a pair) to a fight; /slappy fight leave - out of it. /slappy debug - logging for a bug report.");
            }) {
                HelpMessage = "Open Slappy & Grabby settings. /slappy stop (or letgo): let go of everything. /slappy unleash: slip off a pair's leash.",
                ShowInHelp = name == CommandNames[0],
            });
        try {
            var address = Scanner.ScanText(RenderSignature);
            renderHook = Interop.HookFromAddress<RenderDelegate>(address, OnRender);
            renderHook.Enable();
        } catch(Exception ex) {
            hookProblem = "Couldn't hook into the game's rendering (a game update may have moved it). Grabbing is off.";
            Log.Error(ex, "Render hook failed.");
        }
        StartWalkHook();
        StartCrashTrace();
        StartLookAtHook();
        NamePlates.OnNamePlateUpdate += HideHiddenNamePlates;
        NamePlates.OnPostDataUpdate += HideHiddenPlateNodes;
        AddonLifecycle.RegisterListener(Dalamud.Game.Addon.Lifecycle.AddonEvent.PreDraw, new[] { "_TargetCursor", "_TargetCursorGround" }, TargetArrowPreDraw);
    }

    public void Dispose() {
        objectsGoing = true;   // (unloading: our objects go at once, not queued for a bone update that won't come)
        // (each step on its own: one that fails doesn't leave a hook or a handler behind in code that's gone)
        void Step(Action step) { try { step(); } catch(Exception ex) { try { Log.Warning($"[unload] {ex.Message}"); } catch(Exception) { } } }
        Step(() => { renderHook?.Disable(); renderHook?.Dispose(); });
        Step(StopWalkHook);
        Step(StopLookAtHook);
        Step(StopPhoneCameraHook);
        Step(StopFlipCameraHook);
        Step(StopPhoneMouse);
        Step(StopCrashTrace);
        Step(() => Interface.UiBuilder.Draw -= OnDraw);
        Step(() => Framework.Update -= OnFrameworkUpdate);
        Step(() => LockCameraZoom(false));   // (the camera's zoom as it was)
        Step(PutPhoneAway);
        Step(RemovePhoneLight);
        Step(() => { foreach(var name in CommandNames) Commands.RemoveHandler(name); });
        Step(() => Interface.UiBuilder.OpenMainUi -= OpenSettings);
        Step(() => Interface.UiBuilder.OpenConfigUi -= OpenSettings);
        Step(() => SaveStats(true));
        Step(RestoreLegacyMovement);
        Step(RestoreWalkToggle);   // (your walk / run as it was)
        Step(DisposeFreezeTest);
        Step(() => NamePlates.OnNamePlateUpdate -= HideHiddenNamePlates);
        Step(() => NamePlates.OnPostDataUpdate -= HideHiddenPlateNodes);
        Step(() => AddonLifecycle.UnregisterListener(Dalamud.Game.Addon.Lifecycle.AddonEvent.PreDraw, new[] { "_TargetCursor", "_TargetCursorGround" }, TargetArrowPreDraw));
        Step(() => { if(targetCircleWas == true) GameConfig.UiControl.Set("TargetCircleType", 1u); });
        Step(() => HideTargetArrow(false));
        Step(StopSync);
        Step(StopLead);
        Step(StopSounds);
        Step(RemoveAllLeashActors);
        objectsGoing = true;   // (the bone update's off now: anything still waiting goes at once)
        Step(DeleteQueuedObjects);
        Step(() => windows.RemoveAllWindows());
        Step(() => devWindows.RemoveAllWindows());
    }

    private void OpenSettings() => settingsWindow.IsOpen = true;
    internal void Save() => Interface.SavePluginConfig(config);

    // (each of the frame's steps on its own: one that fails doesn't stop the ones after it - said once every few
    // seconds, not every frame)
    private readonly Dictionary<string, DateTime> stepFailedAt = new();
    private void Step(string name, Action step, Action? failed = null) {
        try { using(Time(name)) step(); }
        catch(Exception ex) {
            if(!stepFailedAt.TryGetValue(name, out var said) || (DateTime.UtcNow - said).TotalSeconds > 5) {
                stepFailedAt[name] = DateTime.UtcNow;
                Log.Error(ex, $"Slappy & Grabby: {name} failed.");
            }
            try { failed?.Invoke(); } catch(Exception) { }
        }
    }

    private void OnDraw() {
        Step("frame start", () => {
            PerfFrame();
            { var view = Dalamud.Bindings.ImGui.ImGui.GetMainViewport(); viewAt = view.Pos; viewSize = view.Size; }   // (the screen, for what the bone update leaves out when it's off it)
            UpdateTyping();   // (typing in the chat box: none of our keys)
            keysOff = !KeysAllowedNow();
            KeepDevWindowsClosed();
            // (the settings window closed while it waited for a key: not waiting any more - or no key of ours works)
            if(CapturingKey != 0 && !settingsWindow.IsOpen) CapturingKey = 0;
            MoreArmExamples = config.MoreArmExamples;
        });
        Step("freeze test", UpdateFreezeTest);
        Step("floor probe", UpdateFloorProbe);
        Step("sync", UpdateSync);
        Step("hand consent", UpdateHandConsent);
        Step("leash consent", UpdateLeashConsent);
        Step("lead", () => {
            heldWriting = true;
            try { UpdateLead(Dalamud.Bindings.ImGui.ImGui.GetIO().DeltaTime); }
            finally { heldWriting = false; }
        });
        Step("tidy held", TidyHeld);
        Step("floor to copies", CopyFloorToCopies);
        Step("being led", UpdateBeingLed);
        Step("let go key", UpdateLetGoKey);
        Step("undress", () => { UpdateUndressKey(); UpdateUndressConsent(); });
        Step("fight", UpdateFight);
        Step("dps", UpdateDps);
        Step("carry", UpdateCarry);
        Step("kiss", UpdateKiss);
        Step("crouch", UpdateCrouch);
        Step("touch", UpdateTouchRefused);
        Step("hold hands key", UpdateHoldHandsKey);
        // (it failed: nothing of a moment ago goes on steering you / holding your keys)
        Step("walk with pair", UpdateWalkWithPair, () => { walkTarget = null; walkFacing = float.NaN; leashedByPair = false; onPairLeash = false; carriedLocked = false; });
        Step("first person camera", TurnFirstPersonCamera);
        Step("watching pairs", UpdateWatchers);
        Step("target circle", UpdateTargetCircle);
        // (the list is made on the render side: a character in it may have gone since - only ones still there are read,
        // reading a gone one's skeleton crashed the game)
        Step("C+ undo (draw)", () => {
            var followedNow = deltaActors;
            if(followedNow.Length > 0) {
                var alive = new System.Collections.Generic.HashSet<nint>();
                foreach(var obj in Objects) alive.Add(obj.Address);
                foreach(var followed in followedNow) if(alive.Contains(followed)) UpdateDelta(followed);
            }
        });
        Step("refresh hands", RefreshHands);
        Step("leash reach", UpdateLeashReach);
        Step("leash window", UpdateLeashWindow);
        Step("rope grounds", UpdateRopeGrounds);
        Step("sounds", UpdateSounds);
        Step("leash actors", UpdateLeashActors);
        Step("phone", UpdatePhone);
        Step("interaction", () => { if(fightMe.Down) return; if(!UpdateDpsPick() && !UpdateNippleSpot() && !UpdateMinionSpot() && !UpdateLeashSpot() && !UpdateLeashClick() && !UpdateYankClick()) UpdateInteraction(); }, EndGrab);
        Step("zoom lock", UpdateZoomLock);
        Step("hand debug", DrawHandDebug);
        Step("draw skin dots", DrawSkin);
        // (the game's UI hidden: our windows hidden with it - the grabbing on bodies goes on; open again with the UI)
        if(!GameGui.GameUiHidden) windows.Draw();
        devWindows.Draw();
        try { DrawPhoneScreen(); } catch(Exception ex) { Log.Error(ex, "Slappy & Grabby phone screen failed."); PutPhoneAway(); }
        try { DrawPhoneNotice(); } catch(Exception ex) { Log.Error(ex, "Slappy & Grabby phone notice failed."); phoneNoticeOpen = false; }
    }

    private nint OnRender(nint a1, nint a2, nint a3, int a4) {
        try {
            renderFrame++;
            LegTrace("start");
            using(Time("physics")) StepAndApply();
            LegTrace("physics");
            using(Time("hands")) ApplyHands();
            LegTrace("hands");
            using(Time("leash")) ApplyLeashes();
            using(Time("fight")) ApplyFight();
            LegTrace("leash+fight");
            using(Time("carry")) ApplyCarry();
            LegTrace("carry");
            using(Time("kiss")) ApplyKiss();
            LegTrace("kiss");
            using(Time("dps")) { ApplyDps(); ApplyDpsProp(); }
            LegTrace("dps");
            HoldFrozenFacing();
            HoldHeldFacing();
            WatchFingers();
        } catch(Exception ex) {
            Log.Error(ex, "Slappy & Grabby bone update failed; stopping it.");
            hookProblem = "The bone update failed and was switched off - reload the plugin to try again. See /xllog.";
            renderHook?.Disable();
        }
        var result = renderHook!.Original(a1, a2, a3, a4);
        // (the copies / stand-ins let go of: taken away only now - after every plugin's done with this frame's bones.
        // Taken away from the UI before, Customize+ still had them in its list for this frame and read the gone one's
        // skeleton: the game crashed)
        try { DeleteQueuedObjects(); } catch(Exception ex) { Log.Warning($"[objects] taking one away failed ({ex.Message})"); }
        return result;
    }
}
