using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace GrabbySlappy;

// Everything that isn't in the plain settings: grabbing, parts, feel, walking hand in hand, sync tuning, the server,
// the advanced numbers and the tuning window. Only for the dev's character - it closes for anyone else.
public sealed partial class Plugin {
    internal Window devWindow = null!;

    // the dev's character - kept only as a hash of its name and world (no names in the code)
    private const string DevHash = "6276613745d049785df27a13440144f54e7c2016f48c49259e1de28d51478cbe";
    private bool? isDev;
    private string isDevFor = string.Empty;

    /// <summary>(Test) unsynced players count as pairs - only ever for the dev, whatever the setting says.</summary>
    internal bool StrangersTest => config.LeadStrangersTest && IsDev();

    /// <summary>The dev: whoever put the dev key in (/slappy devkey ...) - only its hash is here, nothing about who.</summary>
    internal bool IsDev() {
        var key = config.DevKey ?? string.Empty;
        if(isDev is { } known && isDevFor == key) return known;
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("Slappy&Grabby|key:" + key))).ToLowerInvariant();
        isDevFor = key;
        isDev = key.Length > 0 && hash == DevHash;
        return isDev.Value;
    }

    /// <summary>Every frame: the dev-only windows closed for anyone else.</summary>
    private void KeepDevWindowsClosed() {
        if(!devWindow.IsOpen && !tuningWindow.IsOpen) return;
        if(IsDev()) return;
        devWindow.IsOpen = false;
        tuningWindow.IsOpen = false;
    }

    private sealed class DevWindow : Window {
        private readonly Plugin plugin;
        private string yankFind = "landing";

        public DevWindow(Plugin plugin) : base("Slappy & Grabby - Dev###GrabbySlappyDev") {
            this.plugin = plugin;
            Size = new Vector2(460, 560);
            SizeCondition = ImGuiCond.FirstUseEver;
        }

        public override bool DrawConditions() => plugin.IsDev();

        public override void Draw() {
            var config = plugin.config;
            var changed = false;
            DrawOnlineCount();
            if(ImGui.BeginTabBar("##devtabs")) {
                if(ImGui.BeginTabItem("Grab")) { changed |= Grab(config); ImGui.EndTabItem(); }
                if(ImGui.BeginTabItem("Parts")) { changed |= Parts(config); ImGui.EndTabItem(); }
                if(ImGui.BeginTabItem("Walking")) { changed |= Walking(config); ImGui.EndTabItem(); }
                if(ImGui.BeginTabItem("Leash")) { changed |= Leash(config); ImGui.EndTabItem(); }
                if(ImGui.BeginTabItem("Phone")) { changed |= Phone(config); ImGui.EndTabItem(); }
                if(ImGui.BeginTabItem("Signs")) { changed |= Signs(config); ImGui.EndTabItem(); }
                if(ImGui.BeginTabItem("Sync")) { changed |= plugin.DrawSyncDevSettings(); ImGui.EndTabItem(); }
                if(ImGui.BeginTabItem("Advanced")) { changed |= Advanced(config); ImGui.EndTabItem(); }
                ImGui.EndTabBar();
            }
            if(changed) plugin.Save();
        }

        private int signEdit = 1, signEditFollows = -1;
        private string signLoadSaid = string.Empty;

        /// <summary>The hand signs: where each is held (pairs see it so too), and trying shapes from a Blender export.</summary>
        private bool Signs(Settings config) {
            var changed = false;
            void Slider(string label, ref float value, float def, float min, float max, string format, string tip) {
                ImGui.SetNextItemWidth(Width);
                changed |= ImGui.SliderFloat(label, ref value, min, max, format);
                if(ImGui.IsItemHovered()) ImGui.SetTooltip(tip);
                ImGui.SameLine();
                var same = MathF.Abs(value - def) < 1e-5f;
                ImGui.BeginDisabled(same);
                if(ImGui.SmallButton("Reset##" + label)) { value = def; changed = true; }
                ImGui.EndDisabled();
            }
            if(plugin.mySign != 0 && plugin.mySign != signEditFollows) { signEditFollows = plugin.mySign; signEdit = plugin.mySign; }
            ImGui.TextWrapped("Signs are made from the phone's bar, with the hand not holding the phone. Settings for:");
            for(var i = 0; i < SignKeys.Length; i++) {
                if(i % 4 != 0) ImGui.SameLine();
                if(ImGui.RadioButton(SignLabels[i] + "##signedit", signEdit == i + 1)) signEdit = i + 1;
            }
            var p = plugin.MySignPlace(signEdit);
            var d = SignDefault(signEdit);
            ImGui.Spacing();
            if(signEdit == FlexSign) {
                Slider("Upper arm out##sg", ref p.Side, d.Side, 0f, 1.5f, "x%.2f", "Where the fist is: out to the side, as much of the upper arm's length.");
                Slider("Fist up##sg", ref p.Up, d.Up, -0.5f, 1.5f, "x%.2f", "Up from the shoulder, as much of the forearm's length.");
                Slider("Forward##sg", ref p.Dist, d.Dist, -0.4f, 0.6f, "%.3f m", "Forward (+) or back (-) from the shoulder.");
                Slider("Fist turned##sg", ref p.Turn, d.Turn, -180f, 180f, "%.0f deg", "The fist turned round its own length.");
                Slider("Fist tipped in##sg", ref p.Tilt, d.Tilt, -90f, 90f, "%.0f deg", "The fist tipped in toward your head (+) or out.");
                Slider("Bicep bulge##sg", ref p.Bulge, d.Bulge, 0f, 1f, "%.2f", "How much the upper arm grows round (0: none).");
                Slider("Upper arm twisted (alone)##sgf", ref p.UpperTwist, d.UpperTwist, -180f, 180f, "%.0f deg", "The upper arm twisted round its own length - only it (its skin): the elbow, forearm and fist don't move.");
                Slider("Forearm twisted##sgf", ref p.ForeTwist, d.ForeTwist, -180f, 180f, "%.0f deg", "The forearm twisted round its own length, the fist turning with it - the elbow and upper arm don't move.");
            } else {
                Slider("Out toward the camera##sg", ref p.Dist, d.Dist, -0.2f, 1f, "%.3f m", "How far out from your face toward the phone (its camera) the hand is.");
                Slider("To the side##sg", ref p.Side, d.Side, -0.6f, 0.6f, "%.3f m", "To the sign hand's side (+) or across your face (-).");
                Slider("Up##sg", ref p.Up, d.Up, -0.6f, 0.6f, "%.3f m", "Up (+) or down (-) from your face.");
                Slider("Turned round the fingers##sg", ref p.Turn, d.Turn, -180f, 180f, "%.0f deg", "0: the palm to the camera, 180: the back of the hand; in between: a side toward it.");
                Slider("Tipped to the side##sg", ref p.Tilt, d.Tilt, -90f, 90f, "%.0f deg", "The fingers tipped outward (+) or inward from straight up.");
                Slider("Upper arm twisted (alone)##sg", ref p.UpperTwist, d.UpperTwist, -180f, 180f, "%.0f deg", "The upper arm twisted round its own length - only it (its skin): the elbow, forearm and hand don't move.");
                Slider("Forearm twisted##sg", ref p.ForeTwist, d.ForeTwist, -180f, 180f, "%.0f deg", "The forearm twisted round its own length, the hand (and fingers) turning with it - the elbow and upper arm don't move.");
            }
            ImGui.Spacing();
            ImGui.Separator();
            ImGui.TextWrapped("Shapes from Blender (the Hand Signs add-on's JSON) - only on your screen till they're built in:");
            ImGui.SetNextItemWidth(Width * 1.6f);
            changed |= ImGui.InputText("##signfile", ref config.SignFile, 400);
            ImGui.SameLine();
            if(ImGui.Button("Load##signfile")) signLoadSaid = plugin.LoadSignShapes(config.SignFile.Trim().Trim('"'));
            ImGui.SameLine();
            if(ImGui.Button("Built-in##signfile")) { plugin.BuiltInSigns(); signLoadSaid = "Back to the built-in shapes."; }
            if(signLoadSaid.Length > 0) ImGui.TextDisabled(signLoadSaid);
            if(ImGui.Button("Copy placements##signs")) {
                var text = new System.Text.StringBuilder();
                for(var i = 0; i < SignKeys.Length; i++) {
                    var q = plugin.MySignPlace(i + 1);
                    text.Append(System.FormattableString.Invariant($"[{SignKeys[i]}] dist {q.Dist:0.###} side {q.Side:0.###} up {q.Up:0.###} turn {q.Turn:0.#} tilt {q.Tilt:0.#} bulge {q.Bulge:0.###} twist {q.UpperTwist:0.#}/{q.ForeTwist:0.#}\n"));
                }
                ImGui.SetClipboardText(text.ToString());
            }
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Copies every sign's placement - paste them to me to make them the defaults.");
            return changed;
        }

        private int phoneEditMode = 2, phoneEditFollows = -1;
        private static readonly string[] editNames = { "Selfie", "Back", "Me", "Others see" };
        private PhonePose EditPose(int m) => m switch { 0 => plugin.config.PhoneSelfie, 1 => plugin.config.PhoneBack, 3 => plugin.config.PhoneSeen, _ => plugin.config.PhoneMe };
        private void SetEditPose(int m, PhonePose to) {
            var config = plugin.config;
            if(m == 0) config.PhoneSelfie = to; else if(m == 1) config.PhoneBack = to; else if(m == 3) config.PhoneSeen = to; else config.PhoneMe = to;
        }
        private static readonly Settings PhoneDefaults = new();   // (the shared phone settings' defaults - for the sliders' resets)   // (which mode's settings are shown: follows the mode you switch to)

        /// <summary>The selfie phone: each mode (Selfie, Back, Me) has its own settings - the one you're in is shown (or
        /// pick one). The camera's own settings (Selfie) and the phone's size are shared.</summary>
        private bool Phone(Settings config) {
            var changed = false;
            // (each slider: its own reset - back to its default for the mode shown / the shared one)
            void Slider(string label, ref float value, float def, float min, float max, string format, string tip) {
                ImGui.SetNextItemWidth(Width);
                changed |= ImGui.SliderFloat(label, ref value, min, max, format);
                if(ImGui.IsItemHovered()) ImGui.SetTooltip(tip);
                ImGui.SameLine();
                var same = MathF.Abs(value - def) < 1e-5f;
                ImGui.BeginDisabled(same);
                if(ImGui.SmallButton("Reset##" + label)) { value = def; changed = true; }
                ImGui.EndDisabled();
                if(ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip(same ? "Already the default." : $"Back to the default: {def.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}");
            }
            bool Section(string title, Vector4 colour, bool open = true) {
                ImGui.PushStyleColor(ImGuiCol.Header, colour);
                ImGui.PushStyleColor(ImGuiCol.HeaderHovered, colour * 1.15f);
                ImGui.PushStyleColor(ImGuiCol.HeaderActive, colour * 1.3f);
                var shown = ImGui.CollapsingHeader(title, open ? ImGuiTreeNodeFlags.DefaultOpen : ImGuiTreeNodeFlags.None);
                ImGui.PopStyleColor(3);
                return shown;
            }
            var cameraColour = new Vector4(0.75f, 0.42f, 0.10f, 1f);
            var modeColour = new Vector4(0.20f, 0.45f, 0.70f, 1f);
            var otherColour = new Vector4(0.30f, 0.30f, 0.38f, 1f);
            string[] names = { "Selfie", "Back", "Me" };
            if(ImGui.Button(plugin.phoneUp ? "Put the phone away" : "Phone out")) plugin.PhoneCommand();
            if(plugin.phoneUp) {
                for(var m = 0; m < 3; m++) {
                    ImGui.SameLine();
                    if(ImGui.Button(names[m] + "##phmode")) plugin.phoneCam = m;
                }
            }
            changed |= ImGui.Checkbox("Show 1:1 frame##phg", ref config.PhoneGuideSquare);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Debug: the biggest square that fits, centred (with thirds) - what a 1:1 crop keeps.");
            ImGui.SameLine();
            changed |= ImGui.Checkbox("Show 16:9 frame##phg", ref config.PhoneGuideWide);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Debug: the biggest 16:9 frame that fits, centred (with thirds) - what a 16:9 crop keeps.");
            ImGui.SetNextItemWidth(Width);
            changed |= ImGui.SliderFloat("Phone size (every mode)##ph", ref config.PhoneSize, 0.4f, 3f, "x%.2f");
            changed |= ImGui.Checkbox("Hide the phone hand in Selfie / Back (your screen only)##phh", ref config.PhoneHideHand);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("The hand holding the phone is shrunk away on your own screen in Selfie / Back - it's right at the camera. Pairs still see it.");
            ImGui.Spacing();

            // ---- which mode's settings: the one you're in (switching mode switches these), or pick one
            if(plugin.phoneUp && plugin.phoneCam != phoneEditFollows) { phoneEditFollows = plugin.phoneCam; phoneEditMode = Math.Clamp(plugin.phoneCam, 0, 2); }
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted("Settings for:");
            for(var m = 0; m < 4; m++) {
                ImGui.SameLine();
                if(ImGui.RadioButton(editNames[m] + "##phedit", phoneEditMode == m)) phoneEditMode = m;
            }
            var p = EditPose(phoneEditMode);
            var dp = phoneEditMode switch { 0 => PhonePose.SelfieDefault(), 1 => PhonePose.BackDefault(), 3 => PhonePose.SeenDefault(), _ => PhonePose.MeDefault() };
            var name = editNames[phoneEditMode];
            ImGui.TextDisabled(phoneEditMode switch {
                2 => "\"Me\" before any selfie: how you hold it, and how pairs see you (Back too).",
                3 => "How pairs see you hold it while you take a selfie - and in \"Me\" after one (you see it so too). Your own selfie screen stays as Selfie.",
                1 => "Back: only where the camera is.",
                _ => "Only on your screen, while you're in Selfie - pairs see you as \"Others see\".",
            });
            if(phoneEditMode != 1) ImGui.TextDisabled("Copy into this mode from:");
            for(var m = 0; m < 4; m++) {
                if(m == phoneEditMode || phoneEditMode == 1 || m == 1) continue;
                ImGui.SameLine();
                if(ImGui.SmallButton(editNames[m] + "##phcopy")) {
                    var from = EditPose(m).Copy();
                    from.ShiftX = p.ShiftX; from.ShiftY = p.ShiftY; from.ShiftZ = p.ShiftZ;   // (the shift stays - it's only "Others see"'s)
                    SetEditPose(phoneEditMode, from);
                    p = from;
                    changed = true;
                }
                if(ImGui.IsItemHovered()) ImGui.SetTooltip($"Every {name} setting below made the same as {editNames[m]}'s.");
            }
            ImGui.Spacing();

            // ---- the phone camera's zoom (Selfie and Back - shared)
            if(phoneEditMode is 0 or 1 && Section("PHONE CAMERA ZOOM (shared)###phfov", cameraColour)) {
                ImGui.TextWrapped("Field of view, in radians like the game and Cammy (the game's own: 0.78; 0.69 zoomed in). The mouse wheel zooms 0.087 (5 degrees) a notch, between the least and most:");
                Slider("Starting##phfov", ref config.PhoneFovStart, PhoneDefaults.PhoneFovStart, 0.05f, 2.5f, "%.2f", "The phone camera's view each time it comes out. Smaller: zoomed in. The game's own: 0.78.");
                Slider("Least (zoomed in all the way)##phfov", ref config.PhoneFovLeast, PhoneDefaults.PhoneFovLeast, 0.05f, 2.5f, "%.2f", "How far the wheel can zoom in.");
                Slider("Most (zoomed out all the way)##phfov", ref config.PhoneFovMost, PhoneDefaults.PhoneFovMost, 0.05f, 2.5f, "%.2f", "How far the wheel can zoom out. Keep it well under 3.14 - past that the game can lag or crash in some weather.");
            }

            // ---- where it's held: each mode its own way
            if(phoneEditMode == 0) {
                if(Section("SELFIE CAMERA - where the camera is (shared)###phcam", cameraColour)) {
                    ImGui.TextWrapped("How far you can swing the phone (dragging the mouse) - the camera stays inside:");
                    Slider("To your left (the phone hand's side)##phl", ref config.PhoneSelfieLeft, PhoneDefaults.PhoneSelfieLeft, 0f, 89f, "%.0f deg", "How far round to your left (the side the phone's in) the phone (and camera) can go.");
                    Slider("To your right##phl", ref config.PhoneSelfieRight, PhoneDefaults.PhoneSelfieRight, 0f, 89f, "%.0f deg", "How far round to your right (across your face) the phone (and camera) can go.");
                    Slider("Up (above your face)##phl", ref config.PhoneSelfieUp, PhoneDefaults.PhoneSelfieUp, 0f, 89f, "%.0f deg", "How high above your face the phone (and camera) can go.");
                    Slider("Down (below your face)##phl", ref config.PhoneSelfieDown, PhoneDefaults.PhoneSelfieDown, 0f, 89f, "%.0f deg", "How low below your face the phone (and camera) can go. Big (60-80): down by your belly, looking up.");
                    ImGui.TextWrapped("Camera only - the arm and phone stay put:");
                    Slider("Camera off the phone: toward your face##phc", ref config.PhoneCamToward, PhoneDefaults.PhoneCamToward, -0.8f, 0.8f, "%.3f m", "The selfie camera moved off the phone toward your face (+) or back behind the phone (-). The arm doesn't move.");
                    Slider("Camera off the phone: up##phc", ref config.PhoneCamUp, PhoneDefaults.PhoneCamUp, -0.8f, 0.8f, "%.3f m", "The selfie camera moved up (+) or down (-) from the phone. The arm doesn't move.");
                    Slider("Camera off the phone: right in the shot##phc", ref config.PhoneCamSide, PhoneDefaults.PhoneCamSide, -0.8f, 0.8f, "%.3f m", "The selfie camera moved to the right (+) or left (-) of the phone, as you see it. The arm doesn't move.");
                    Slider("Camera straight up##phc", ref config.PhoneCamHeight, PhoneDefaults.PhoneCamHeight, -0.5f, 0.5f, "%.3f m", "The selfie / back camera moved straight up (+) or down (-) - level with the ground, whichever way the phone's held. Times your character's size.");
                    // your race / body as drawn: its own nudge on top (the others kept - each set while drawn as that race)
                    var raceKey = Objects.LocalPlayer is { } meNow ? DrawnRaceKey(meNow.Address) : null;
                    if(raceKey != null) {
                        ImGui.TextWrapped($"This race / body ({raceKey}) only - on top of the above:");
                        var nudge = config.PhoneCamRace.TryGetValue(raceKey, out var had) ? had : Vector2.Zero;
                        float nx = nudge.X, ny = nudge.Y;
                        Slider($"{raceKey}: camera up##phrace", ref ny, 0f, -0.5f, 0.5f, "%.3f m", "Straight up (+) or down (-), only when you're drawn as this race / body. Times your size.");
                        Slider($"{raceKey}: camera right in the shot##phrace", ref nx, 0f, -0.5f, 0.5f, "%.3f m", "To the right (+) or left (-) in the shot (mirrored with the other hand), only for this race / body. Times your size.");
                        if(nx != nudge.X || ny != nudge.Y) {
                            if(MathF.Abs(nx) < 1e-5f && MathF.Abs(ny) < 1e-5f) config.PhoneCamRace.Remove(raceKey);
                            else config.PhoneCamRace[raceKey] = new Vector2(nx, ny);
                            changed = true;
                        }
                    }
                    if(config.PhoneCamRace.Count > 0) {
                        ImGui.TextDisabled("Set: " + string.Join(", ", System.Linq.Enumerable.Select(config.PhoneCamRace,
                            kv => System.FormattableString.Invariant($"{kv.Key} {kv.Value.Y:+0.000;-0.000} up {kv.Value.X:+0.000;-0.000} right"))));
                        if(ImGui.SmallButton("Copy race camera values")) ImGui.SetClipboardText("[race camera] " + string.Join("; ", System.Linq.Enumerable.Select(config.PhoneCamRace,
                            kv => System.FormattableString.Invariant($"{kv.Key}: up {kv.Value.Y:0.###} right {kv.Value.X:0.###}"))));
                    }
                    Slider("Sat down: camera lower by##phc", ref config.PhoneSitDown, PhoneDefaults.PhoneSitDown, -0.5f, 0.8f, "%.3f m", "While sat (/sit on a chair, /groundsit): the selfie / back camera brought down this much (- : up). Eased in as you sit.");
                }
                if(Section("SELFIE - where the phone's held###phselfie", modeColour)) {
                    ImGui.TextWrapped("The phone goes round as your arm does (round your shoulder), looking back at your face. Drag the mouse to swing it (the wheel zooms the camera):");
                    Slider("Arm stretched##phs", ref p.ArmStretch, dp.ArmStretch, 0.3f, 1.05f, "x%.2f", "How straight the arm holding the phone is (1: fully out). Less: the phone held closer.");
                    Slider("Swings round: up from the head##phs", ref p.HoldUp, dp.HoldUp, -0.4f, 0.4f, "%.3f m", "The point the phone circles round when you drag, and that the camera looks at - about your eyes.");
                    Slider("Swings round: forward##phs", ref p.HoldForward, dp.HoldForward, -0.4f, 0.4f, "%.3f m", "The point the phone circles round when you drag, and that the camera looks at - about your eyes.");
                }
            } else if(phoneEditMode == 1) {
                if(Section("BACK - where the camera is###phback", modeColour)) {
                    ImGui.TextWrapped("You're held as in \"Me\" (you don't see yourself - pairs see \"Me\" too). The camera's out in front of your face, tipped the way you look, looking away from you:");
                    Slider("Out in front of your face##phb", ref p.BackOut, dp.BackOut, 0.05f, 1.5f, "%.2f m", "How far out in front of your face the back camera is.");
                    Slider("Up / down##phb", ref p.HoldUp, dp.HoldUp, -0.5f, 0.5f, "%.3f m", "The back camera moved up (+) or down (-) from your face.");
                }
            } else if(phoneEditMode == 3) {
                if(Section("OTHERS SEE - where the phone's held###phseen", modeColour)) {
                    ImGui.TextWrapped("Where your selfie has the phone (swung with the mouse), brought in / out and moved - for pairs, and for you in \"Me\" after a selfie:");
                    Slider("Arm stretched##phw", ref p.ArmStretch, dp.ArmStretch, 0.3f, 1.05f, "x%.2f", "How straight the arm is (1: fully out) - the phone brought in toward your face or out from it, the way your selfie has it. As Selfie's: out as far as in your selfie.");
                    Slider("Moved to the side (+ your left)##phw", ref p.ShiftX, dp.ShiftX, -0.6f, 0.6f, "%.3f m", "The phone moved to your side. + is your left (the phone hand's side; mirrored in the right hand).");
                    Slider("Moved up##phw", ref p.ShiftY, dp.ShiftY, -0.6f, 0.6f, "%.3f m", "The phone moved up (+) or down (-).");
                    Slider("Moved in front##phw", ref p.ShiftZ, dp.ShiftZ, -0.6f, 0.6f, "%.3f m", "The phone moved out in front (+) or back toward you (-).");
                }
            } else {
                if(Section("ME - where the phone's held (pairs see this)###phme", modeColour)) {
                    Slider("Phone to the side (+ your left)##phm", ref p.MeX, dp.MeX, -0.8f, 0.8f, "%.3f m", "The phone to your side (from your head). + is your left (the phone hand's side).");
                    Slider("Phone up##phm", ref p.MeY, dp.MeY, -0.8f, 0.8f, "%.3f m", "The phone up from your head.");
                    Slider("Phone in front##phm", ref p.MeZ, dp.MeZ, 0f, 1f, "%.3f m", "The phone out in front of your face.");
                    Slider("How far out##phm", ref p.Distance, dp.Distance, 0.3f, 1.5f, "x%.2f", "Brings it closer (arm bent) or further out (arm straight) - keeps the angle.");
                    Slider("Your face: up from the head##phm", ref p.HoldUp, dp.HoldUp, -0.4f, 0.4f, "%.3f m", "Where your face is (what \"How far out\" brings it toward, what the screen faces).");
                    Slider("Your face: forward##phm", ref p.HoldForward, dp.HoldForward, -0.4f, 0.4f, "%.3f m", "Where your face is (what \"How far out\" brings it toward, what the screen faces).");
                }
            }
            ImGui.Spacing();

            // ---- the rest of this mode's: how it's held (not Back's - you're held as in "Me" there)
            if(phoneEditMode != 1 && Section($"{name}: the phone in the hand###phhand", otherColour)) {
                Slider("Out from the palm##ph", ref p.PalmOut, dp.PalmOut, -0.1f, 0.2f, "%.3f m", "The phone's back off the palm's skin.");
                Slider("Up the fingers##ph", ref p.Along, dp.Along, -0.2f, 0.2f, "%.3f m", "The phone slid up / down the fingers.");
                Slider("Across (toward the thumb)##ph", ref p.Across, dp.Across, -0.2f, 0.2f, "%.3f m", "The phone slid across the palm.");
                Slider("Tipped back / forward##ph", ref p.Pitch, dp.Pitch, -180f, 180f, "%.0f deg", "The phone's own tilt in the hand.");
                Slider("Turned on its long way##ph", ref p.Yaw, dp.Yaw, -180f, 180f, "%.0f deg", "The phone's own turn in the hand.");
                Slider("Spun on the screen##ph", ref p.Roll, dp.Roll, -180f, 180f, "%.0f deg", "The phone spun flat in the hand.");
            }
            if(phoneEditMode != 1 && Section($"{name}: the hand and arm###pharm", otherColour)) {
                Slider("Hand tipped back / forward##ph", ref p.HandTilt, dp.HandTilt, -180f, 180f, "%.0f deg", "The whole hand (and phone) tipped.");
                Slider("Hand turned##ph", ref p.HandRoll, dp.HandRoll, -180f, 180f, "%.0f deg", "The whole hand (and phone) turned on the screen's axis.");
                Slider("Wrist behind the palm##ph", ref p.WristBack, dp.WristBack, -0.1f, 0.3f, "%.3f m", "Where the arm aims the wrist, behind the phone (the hand's then corrected onto the spot).");
                Slider("Shoulder goes with it##ph", ref p.ShoulderShare, dp.ShoulderShare, 0f, 1f, "%.2f", "How much the shoulder (collarbone) turns toward where the hand's going - up, forward, across.");
                Slider("Shoulder turns at most##ph", ref p.ShoulderMost, dp.ShoulderMost, 0f, 60f, "%.0f deg", "How far the shoulder turns at most.");
                Slider("Elbow out##ph", ref p.ElbowOut, dp.ElbowOut, -5f, 5f, "%.2f", "Which way the elbow bends: out to the side.");
                Slider("Elbow down##ph", ref p.ElbowDown, dp.ElbowDown, -5f, 5f, "%.2f", "Which way the elbow bends: down.");
                Slider("Elbow back##ph", ref p.ElbowBack, dp.ElbowBack, -5f, 5f, "%.2f", "Which way the elbow bends: back.");
                Slider("Fingers bent##ph", ref p.FingerBend, dp.FingerBend, 0f, 6f, "x%.2f", "How much the fingers wrap the phone.");
                Slider("Thumb bent##ph", ref p.ThumbBend, dp.ThumbBend, 0f, 6f, "x%.2f", "How much the thumb bends.");
                Slider("Thumb across##ph", ref p.ThumbAcross, dp.ThumbAcross, -3f, 3f, "%.2f", "The thumb moved across the phone.");
            }
            if(phoneEditMode != 1 && Section($"{name}: wrist and twists (the arm stays)###phwrist", otherColour)) {
                ImGui.TextWrapped("Each turns only its own part - the wrist ones and the forearm twist turn the hand (fingers and phone with it), the upper arm twist only that bone; the rest of the arm doesn't move:");
                Slider("Wrist bent back / forward##ph", ref p.WristBend, dp.WristBend, -180f, 180f, "%.0f deg", "The hand bent at the wrist, back (toward the back of the hand) or forward (toward the palm). The arm stays.");
                Slider("Wrist to the side##ph", ref p.WristSide, dp.WristSide, -180f, 180f, "%.0f deg", "The hand bent sideways at the wrist (toward the thumb or the little finger). The arm stays.");
                Slider("Forearm twisted##ph", ref p.ForeTwist, dp.ForeTwist, -180f, 180f, "%.0f deg", "The forearm twisted round its own length, the hand (fingers, phone) turning with it - the elbow and upper arm don't move, the wrist stays where it is.");
                Slider("Upper arm twisted (alone)##ph", ref p.UpperTwist, dp.UpperTwist, -180f, 180f, "%.0f deg", "The upper arm twisted round its own length - only it (its skin): the shoulder, elbow, forearm, hand and phone don't move.");
                Slider("Wrist twisted##ph", ref p.WristTwist, dp.WristTwist, -180f, 180f, "%.0f deg", "The hand twisted round its own length (palm turned up / down). The arm stays.");
            }
            if(phoneEditMode != 1 && Section($"{name}: head and eyes###phlook", otherColour, false)) {
                changed |= ImGui.Checkbox("Head turns to look at the phone##ph", ref p.Look);
                Slider("Chest's share##ph", ref p.ChestShare, dp.ChestShare, 0f, 1f, "%.2f", "How much the upper body twists toward the phone.");
                Slider("Neck's share##ph", ref p.NeckShare, dp.NeckShare, 0f, 1f, "%.2f", "How much of the turn the neck takes (the head does the rest).");
                Slider("Head turns at most##ph", ref p.LookMost, dp.LookMost, 0f, 180f, "%.0f deg", "How far the head turns at most.");
                Slider("Where your eyes are: up##ph", ref p.EyesUp, dp.EyesUp, -0.3f, 0.3f, "%.3f m", "Where on your head the eyes are (from the head bone) - what's aimed at the phone / camera.");
                Slider("Where your eyes are: forward##ph", ref p.EyesForward, dp.EyesForward, -0.3f, 0.3f, "%.3f m", "Where on your head the eyes are (from the head bone) - what's aimed at the phone / camera.");
                changed |= ImGui.Checkbox("Eyes look at it too##ph", ref p.Eyes);
                Slider("Eyes turn at most##ph", ref p.EyesMost, dp.EyesMost, 0f, 45f, "%.0f deg", "How far the eyes turn at most.");
                ImGui.TextDisabled("In Selfie the eyes look right at the camera (at the phone otherwise).");
            }
            ImGui.Spacing();
            if(ImGui.Button($"Reset {name}##phone")) {
                SetEditPose(phoneEditMode, dp);
                changed = true;
            }
            if(ImGui.IsItemHovered()) ImGui.SetTooltip($"Every {name} setting back to its default (the other modes as they are).");
            ImGui.SameLine();
            if(ImGui.Button("Copy values##phone")) {
                var c = config;
                var colour = c.PhoneCaseColor ?? new Vector3(1f, 0.74545455f, 0.9884299f);
                string Pose(string label, PhonePose q) =>
                    System.FormattableString.Invariant($"[{label}] palmOut {q.PalmOut:0.###} along {q.Along:0.###} across {q.Across:0.###} pitch {q.Pitch:0.#} yaw {q.Yaw:0.#} roll {q.Roll:0.#} ") +
                    System.FormattableString.Invariant($"handTilt {q.HandTilt:0.#} handRoll {q.HandRoll:0.#} wrist {q.WristBack:0.###} elbow {q.ElbowOut:0.##}/{q.ElbowDown:0.##}/{q.ElbowBack:0.##} wristTurn {q.WristBend:0.#}/{q.WristSide:0.#}/{q.WristTwist:0.#} armTwist {q.UpperTwist:0.#}/{q.ForeTwist:0.#} fingers {q.FingerBend:0.##} thumb {q.ThumbBend:0.##}/{q.ThumbAcross:0.##} ") +
                    System.FormattableString.Invariant($"shoulder {q.ShoulderShare:0.##}/{q.ShoulderMost:0} me {q.MeX:0.###}/{q.MeY:0.###}/{q.MeZ:0.###} shift {q.ShiftX:0.###}/{q.ShiftY:0.###}/{q.ShiftZ:0.###} far {q.Distance:0.##} held {q.HoldUp:0.###}/{q.HoldForward:0.###} stretch {q.ArmStretch:0.##} reach {q.Reach:0.###} backOut {q.BackOut:0.###} ") +
                    System.FormattableString.Invariant($"look {(q.Look ? 1 : 0)} chest {q.ChestShare:0.##} neck {q.NeckShare:0.##} most {q.LookMost:0} eyesAt {q.EyesUp:0.###}/{q.EyesForward:0.###} eyes {(q.Eyes ? 1 : 0)} eyesMost {q.EyesMost:0}\n");
                ImGui.SetClipboardText(
                    Pose("Selfie", c.PhoneSelfie) + Pose("Back", c.PhoneBack) + Pose("Me", c.PhoneMe) + Pose("Seen", c.PhoneSeen) +
                    System.FormattableString.Invariant($"[shared] size {c.PhoneSize:0.###} cam {c.PhoneCamToward:0.###}/{c.PhoneCamUp:0.###}/{c.PhoneCamSide:0.###} height {c.PhoneCamHeight:0.###} limits L{c.PhoneSelfieLeft:0}/R{c.PhoneSelfieRight:0}/U{c.PhoneSelfieUp:0}/D{c.PhoneSelfieDown:0} lowFar {c.PhoneSelfieLowFar:0.##} hideHand {(c.PhoneHideHand ? 1 : 0)} ") +
                    System.FormattableString.Invariant($"case {colour.X:0.###}/{colour.Y:0.###}/{colour.Z:0.###}"));
            }
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Copies every phone setting - all four sets - paste them to me to make them the defaults.");
            return changed;
        }

        private void DrawOnlineCount() {
            plugin.KeepOnlineCount();
            ImGui.TextDisabled("Connected to sync:");
            ImGui.SameLine();
            ImGui.TextColored(new Vector4(0.5f, 1f, 0.5f, 1f), plugin.onlineText);
            ImGui.SameLine();
            if(ImGui.SmallButton("Refresh##online")) plugin.AskOnline();
            ImGui.Spacing();
        }

        private static float Width => ImGui.GetContentRegionAvail().X * 0.55f;

        private bool Grab(Settings config) {
            var changed = false;
            changed |= ImGui.Checkbox("Pick parts on the body", ref config.MeshPick);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Grab / slap exactly where the mouse is on the body's real skin (read from the models)\n" +
                "instead of by circles. Circles still work where the skin isn't known.");
            if(config.MeshPick) {
                ImGui.Indent();
                ImGui.SetNextItemWidth(Width);
                changed |= ImGui.SliderFloat("Dot pick distance", ref config.PickDistance, 4f, 60f, "%.0f px");
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("How close the mouse has to be to a skin dot to grab it (pixels, default 48).");
                ImGui.Unindent();
            }
            changed |= ImGui.Checkbox("Show circles", ref config.ShowCircles);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Off: nothing is drawn, but you can still grab and slap the same spots.");
            changed |= ImGui.Checkbox("Grab with hands", ref config.UseHands);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Holding a part makes your character grab it with a hand (both with the group key).\n" +
                "Too far for your arm: the normal grab instead.");
            if(config.UseHands) {
                changed |= ImGui.Checkbox("...too far: walk over to them first", ref config.GrabApproach);
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("Grabbing someone out of your arm's reach (button held): you walk over to them and your hand takes hold.\nAny movement key of yours stops it.");
                changed |= ImGui.Checkbox("Slap with hands", ref config.HandSlaps);
            }
            ImGui.Spacing();
            ImGui.TextDisabled("Who");
            changed |= ImGui.Checkbox("Yourself", ref config.Self);
            ImGui.SameLine();
            changed |= ImGui.Checkbox("Other characters", ref config.Others);
            ImGui.Spacing();
            ImGui.TextDisabled("Feel");
            ImGui.SetNextItemWidth(Width);
            changed |= Percent("Strength", ref config.Strength, 0.1f, 1.5f, "How hard slaps hit and how much grabs pull.");
            ImGui.SetNextItemWidth(Width);
            changed |= Percent("Pull limit", ref config.PullLimit, 0.2f, 2.5f, "How far a grab can stretch a part before it stops.");
            ImGui.SetNextItemWidth(Width);
            if(config.Bounce > 1f) { config.Bounce = 1f; changed = true; }
            changed |= Percent("Bounce speed", ref config.Bounce, 0.25f, 1f, "100%: quick, tight jiggle. Lower: slower, heavier wobble.");
            return changed;
        }

        private bool Parts(Settings config) {
            var changed = false;
            changed |= ImGui.Checkbox("Butt", ref config.Butt);
            ImGui.SameLine();
            changed |= ImGui.Checkbox("Breasts", ref config.Breasts);
            ImGui.SameLine();
            if(ImGui.Checkbox("Vanilla Belly", ref config.Belly)) { if(config.Belly) config.RueBelly = false; changed = true; }
            ImGui.SameLine();
            if(ImGui.Checkbox("Vanilla Thighs", ref config.Thighs)) { if(config.Thighs) config.ThighJiggleBones = false; changed = true; }
            changed |= ImGui.Checkbox("Penis", ref config.Penis);
            ImGui.SameLine();
            changed |= ImGui.Checkbox("Balls", ref config.Balls);
            if(Settings.LooseGrabOn) {
                changed |= ImGui.Checkbox("Ears", ref config.Ears);
                changed |= ImGui.Checkbox("Tail", ref config.Tail);
            }
            if(ImGui.Checkbox("Rue belly", ref config.RueBelly)) { if(config.RueBelly) config.Belly = false; changed = true; }
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("The belly's own soft bones (iv_fukubu_phys) instead of the lower spine.");
            ImGui.SameLine();
            if(ImGui.Checkbox("Thigh jiggle bones", ref config.ThighJiggleBones)) { if(config.ThighJiggleBones) config.Thighs = false; changed = true; }
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("The soft bones inside the thighs (iv_daitai_phys) instead of the thigh bone.");
            if(plugin.missingBones.Count > 0)
                ImGui.TextColored(new Vector4(1f, 0.6f, 0.3f, 1f), "Not in the skeleton (can't move): " + string.Join(", ", plugin.missingBones));
            return changed;
        }

        private bool Walking(Settings config) {
            var changed = false;
            changed |= ImGui.Checkbox("Walk hand in hand", ref config.LeadByHand);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Holding someone's hand and moving off: on your screen they come along beside you.");
            if(config.LeadByHand) {
                ImGui.Indent();
                changed |= ImGui.Checkbox("Keep NPCs with you out of range", ref config.KeepNpcsInView);
                if(config.KeepNpcsInView) changed |= ImGui.Checkbox("...and through teleports", ref config.NpcsThroughTeleports);
                changed |= ImGui.Checkbox("Test: players who aren't synced count as pairs (your screen only)", ref config.LeadStrangersTest);
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("For testing without sync: you can grab, slap, lead and leash any player -\ntheir real character held and walked by us, like a pair. Only you see it - turn off before a release.");
                ImGui.Unindent();
            }
            ImGui.Spacing();
            ImGui.Separator();
            ImGui.TextUnformatted("Test copy of you (your screen only)");
            if(plugin.testClone == 0) {
                if(ImGui.Button("Make a copy of me##testclone")) plugin.SpawnTestClone();
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("An NPC copy of you - your look and your mods - to grab, hold hands with, leash or film.\nNothing's sent: only you see it.");
            } else {
                if(ImGui.Button("Remove the copy##testclone")) plugin.RemoveTestClone();
                ImGui.SameLine();
                if(ImGui.Button("Put it here again##testclone")) plugin.PlaceTestClone();
            }
            ImGui.SetNextItemWidth(Width);
            if(ImGui.Combo("Where##testclone", ref plugin.TestCloneSpot, TestCloneSpots, TestCloneSpots.Length)) plugin.PlaceTestClone();
            ImGui.SetNextItemWidth(Width);
            if(ImGui.SliderFloat("How far (m)##testclone", ref plugin.TestCloneDistance, 0.2f, 3f, "%.2f")) plugin.PlaceTestClone();
            if(plugin.testClone != 0) {
                if(!plugin.fightDummyOn) { if(ImGui.Button("Fight the copy##testclone")) plugin.FightDummyStart(); }
                else if(ImGui.Button("Stop the fight##testclone")) plugin.FightCommand("leave");
                ImGui.SameLine();
                ImGui.Checkbox("It hits back##testclone", ref plugin.FightDummyHitsBack);
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("The copy swings at you now and then (and blocks) - so being hit, staggered and knocked out can be tried.\nAlso: /slappy fight with the copy targeted.");
            }
            if(plugin.testCloneNote.Length > 0) ImGui.TextDisabled(plugin.testCloneNote);
            return changed;
        }

        private bool Leash(Settings config) {
            var changed = false;
            ImGui.SetNextItemWidth(Width);
            changed |= LeashSpots(config);
            ImGui.Spacing();
            changed |= ImGui.Checkbox("Sounds", ref config.Sounds);
            ImGui.SameLine();
            ImGui.SetNextItemWidth(Width * 0.7f);
            changed |= Percent("Volume##sound", ref config.SoundVolume, 0f, 2f, "On top of the game's own sound effects volume.");
            ImGui.Spacing();
            ImGui.SetNextItemWidth(Width);
            changed |= Percent("Leash size", ref config.LeashSize, 0.5f, 2f, "The whole leash - chain, clip and handle - bigger or smaller (longer or shorter too).");
            ImGui.SetNextItemWidth(Width);
            changed |= Percent("Chain thickness", ref config.LeashThickness, 0.3f, 3f, "The chain's links thicker or thinner (the same length).");
            ImGui.TextDisabled($"Leash length now: {1.314f * config.LeashSize:0.00} m");
            ImGui.Spacing();
            changed |= ImGui.Checkbox("Leashes window", ref config.LeashWindow);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Opens when you clip a leash on someone: who's on which leash (drag to move them about).\n/slappy leashes opens it too.");
            changed |= ImGui.Checkbox("Yanks", ref config.LeashYank);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Click someone on your leash: a yank - their body jerked toward your hand\n(and, while you're walking, a step toward you).");
            if(config.LeashYank) {
                ImGui.Indent();
                ImGui.SetNextItemWidth(Width);
                changed |= ImGui.SliderFloat("Jerked over", ref config.LeashYankBend, 0f, 70f, "%.0f deg");
                ImGui.SetNextItemWidth(Width);
                changed |= ImGui.SliderFloat("Pulled a step", ref config.LeashYankStep, 0f, 1f, "%.2f m");
                ImGui.SetNextItemWidth(Width);
                changed |= ImGui.SliderFloat("Your arm jerks back", ref config.LeashYankArm, 0f, 60f, "%.0f deg");
                changed |= ImGui.Checkbox("Stagger animation", ref config.LeashYankAnimOn);
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("They play one of the game's own animations as they're yanked - the hard landing stagger (normal/damage), unless another's picked below.");
                if(config.LeashYankAnimOn) {
                    ImGui.SameLine();
                    ImGui.TextDisabled(plugin.YankAnimName());
                    ImGui.SetNextItemWidth(Width);
                    ImGui.InputText("Find an animation##yankfind", ref yankFind, 64);
                    if(ImGui.IsItemHovered()) ImGui.SetTooltip("Part of an animation's name (e.g. landing, damage, stagger, knock) - Try plays it on the first one\non your leash (else your target, else you); Use makes it the yank's.");
                    if(yankFind.Length >= 2) {
                        // (EndChild always - even when the box is scrolled out of sight and BeginChild says no: skipped, it
                        // broke the window - it jumped back to the top, with an error, every frame)
                        if(ImGui.BeginChild("##yankanims", new Vector2(0, 150 * Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale), true))
                            foreach(var (id, key) in plugin.FindAnimations(yankFind, 60)) {
                                if(ImGui.SmallButton($"Try##t{id}")) plugin.TryAnimation(id);
                                ImGui.SameLine();
                                if(ImGui.SmallButton($"Use##u{id}")) { config.LeashYankAnim = key; changed = true; }
                                ImGui.SameLine();
                                ImGui.TextUnformatted($"{key} ({id})");
                            }
                        ImGui.EndChild();
                    }
                    if(config.LeashYankAnim != "normal/damage" && ImGui.SmallButton("Back to normal/damage")) { config.LeashYankAnim = "normal/damage"; changed = true; }
                }
                ImGui.Unindent();
            }
            ImGui.SetNextItemWidth(Width);
            changed |= ImGui.SliderFloat("Clip on within", ref config.LeashReach, 0.6f, 4f, "%.2f m");
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Clipping a leash on (the key, or Ctrl / Alt + click): only someone this close to you.");
            changed |= ImGui.Checkbox("Tall ones bend down to the leash", ref config.LeashBend);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Someone taller than the one clipping a leash on them bends down toward the hand reaching for\ntheir throat (more the taller they are) - and straightens up again once it's on.");
            if(config.LeashBend) {
                ImGui.Indent();
                changed |= ImGui.Checkbox("Whatever their heights", ref config.LeashBendAlways);
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("To try it out: they bend the whole way even if they're not taller.");
                ImGui.SetNextItemWidth(Width);
                changed |= ImGui.SliderFloat("Bend at most", ref config.LeashBendMax, 0f, 80f, "%.0f deg");
                ImGui.SetNextItemWidth(Width);
                changed |= ImGui.SliderFloat("All the way once taller by", ref config.LeashBendRange, 0.05f, 1.2f, "%.2f m");
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("Their neck this much higher than the holder's: the full bend (less: less).");
                ImGui.SetNextItemWidth(Width);
                changed |= Percent("Head back up", ref config.LeashBendHead, 0f, 1f, "How much of the bend the head turns back up - looking at them, not the floor.");
                ImGui.SetNextItemWidth(Width);
                changed |= Percent("Arms keep hanging", ref config.LeashBendArmsHang, 0f, 1f, "100%: the arms hang as they were while the body bends (the shoulders go with it);\n0%: the arms swing along with the body.");
                ImGui.Unindent();
            }
            if(ImGui.CollapsingHeader("Carrying a free leash (the pose)")) {
                if(config.CarryPalmRoll is not { Length: 2 }) config.CarryPalmRoll = new[] { 77f, -16f };
                if(config.CarryWristUp is not { Length: 2 }) config.CarryWristUp = new[] { -53f, 0f };
                if(config.CarryWristIn is not { Length: 2 }) config.CarryWristIn = new[] { -29f, -22f };
                ImGui.SetNextItemWidth(Width);
                changed |= ImGui.SliderFloat("Upper arms out", ref config.CarryUpperOut, -30f, 60f, "%.1f deg");
                ImGui.SetNextItemWidth(Width);
                changed |= ImGui.SliderFloat("Upper arms forward", ref config.CarryUpperForward, -30f, 80f, "%.1f deg");
                ImGui.SetNextItemWidth(Width);
                changed |= ImGui.SliderFloat("Forearms in", ref config.CarryForeIn, -40f, 60f, "%.1f deg");
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("The forearms turned in toward each other (negative: out).");
                ImGui.SetNextItemWidth(Width);
                changed |= ImGui.SliderFloat("Forearms up", ref config.CarryForeUp, -40f, 70f, "%.1f deg");
                for(var hand = 0; hand < 2; hand++) {
                    ImGui.TextDisabled(hand == 0 ? "The handle hand (right)" : "The clip hand (left)");
                    ImGui.SetNextItemWidth(Width);
                    changed |= ImGui.SliderFloat($"Palm turned up##roll{hand}", ref config.CarryPalmRoll[hand], -90f, 180f, "%.0f deg");
                    if(ImGui.IsItemHovered()) ImGui.SetTooltip("0: the palm faces the other hand; 90: up; -90: down; 180: out.");
                    ImGui.SetNextItemWidth(Width);
                    changed |= ImGui.SliderFloat($"Wrist bent up##up{hand}", ref config.CarryWristUp[hand], -70f, 70f, "%.0f deg");
                    ImGui.SetNextItemWidth(Width);
                    changed |= ImGui.SliderFloat($"Wrist bent in##in{hand}", ref config.CarryWristIn[hand], -60f, 60f, "%.0f deg");
                }
                if(ImGui.Button("Reset##carry")) {
                    config.CarryUpperOut = 21.2f; config.CarryUpperForward = 15.6f; config.CarryForeIn = 8.4f; config.CarryForeUp = 6.2f;
                    config.CarryPalmRoll = new[] { 77f, -16f }; config.CarryWristUp = new[] { -53f, 0f }; config.CarryWristIn = new[] { -29f, -22f };
                    changed = true;
                }
            }
            ImGui.Spacing();
            if(ImGui.CollapsingHeader("Leash skins (the metal's look)")) changed |= SkinTuner(config);
            if(ImGui.CollapsingHeader("Leash types (where they go)")) {
                void Slider(string label, ref float value, float min, float max, string format = "%.3f m") { ImGui.SetNextItemWidth(Width); changed |= ImGui.SliderFloat(label, ref value, min, max, format); }
                ImGui.TextDisabled("Plug");
                Slider("Back from the hip joints##plug", ref config.LeashPlugBack, -0.05f, 0.2f);
                Slider("Down##plug", ref config.LeashPlugDown, -0.1f, 0.15f);
                Slider("Tipped up##plug", ref config.LeashPlugTilt, -1f, 2f, "%.2f");
                ImGui.TextDisabled("Nipple chain");
                Slider("Out from the tip##nip", ref config.LeashNippleOut, -0.03f, 0.1f);
                Slider("Down##nip", ref config.LeashNippleDown, -0.05f, 0.05f);
                Slider("Out of the skin (a picked spot)##nip", ref config.LeashNippleSkinOut, -0.02f, 0.05f, "%.3f");
                ImGui.TextDisabled("Handcuffs (from the hips)");
                Slider("Behind: back##cuff", ref config.LeashCuffBackOut, 0f, 0.35f);
                Slider("Behind: up##cuff", ref config.LeashCuffBackUp, -0.2f, 0.3f);
                Slider("In front: out##cuff", ref config.LeashCuffFrontOut, 0f, 0.45f);
                Slider("In front: up##cuff", ref config.LeashCuffFrontUp, -0.2f, 0.4f);
                ImGui.TextDisabled("Penis ring");
                Slider("Along the shaft##ring", ref config.LeashRingAlong, 0f, 1f, "%.2f");
                Slider("Ring size##ring", ref config.LeashRingSize, 0.3f, 3f, "%.2fx");
                ImGui.TextDisabled("Clipped to the crotch (chastity)");
                Slider("Out in front##crotch", ref config.LeashCrotchOut, -0.05f, 0.12f);
                Slider("Down##crotch", ref config.LeashCrotchDown, -0.08f, 0.08f);
                ImGui.TextDisabled("On a minion");
                Slider("Out of its skin##minion", ref config.LeashMinionOut, -0.02f, 0.05f, "%.3f");
                changed |= ImGui.Checkbox("Kneel down to clip it on (when it's low)##minion", ref config.LeashKneel);
                if(config.LeashKneel) Slider("...when this far below your hand##minion", ref config.LeashKneelBelow, 0.1f, 1.2f);
                ImGui.TextDisabled("Crash test");
                changed |= ImGui.Checkbox("Leash stand-in: a different, plain minion (none of our files)##vanilla", ref config.LeashVanillaTest);
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("For testing only: a new leash comes out as some other plain minion (no rope, not the Wind-Up Leviathan) -\nif the hot spring crash still happens with this, our leash files aren't the cause.");
                ImGui.TextDisabled("Retractable");
                Slider("Cord goes out to##ret", ref config.LeashRetractMax, 0.5f, 8f, "%.1f m");
                Slider("Reel size##ret", ref config.LeashReelSize, 0.3f, 3f, "%.2fx");
            }
            ImGui.Spacing();
            ImGui.TextUnformatted("The handle in the hand");
            ImGui.SetNextItemWidth(Width);
            changed |= ImGui.SliderFloat("Loop length", ref config.LeashHandleLength, 0.3f, 1.5f, "x%.2f");
            if(ImGui.IsItemHovered()) ImGui.SetTooltip($"The hand loop shorter / longer (now {21.5f * config.LeashHandleLength:0} cm).");
            ImGui.SetNextItemWidth(Width);
            changed |= ImGui.SliderFloat("Loop width", ref config.LeashHandleWidth, 0.5f, 3f, "x%.2f");
            if(ImGui.IsItemHovered()) ImGui.SetTooltip($"The hand loop narrower / wider (now {8.5f * config.LeashHandleWidth:0.0} cm across).");
            ImGui.SetNextItemWidth(Width);
            changed |= ImGui.SliderFloat("Strap width", ref config.LeashHandleThick, 0.5f, 6f, "x%.1f");
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("The hand loop's strap made thicker across (the model's is a thin flat band).");
            ImGui.SetNextItemWidth(Width);
            changed |= ImGui.SliderFloat("Handle twist", ref config.LeashHandleTwist, -90f, 90f, "%.0f deg");
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("The handle turned about its own length in the fist.");
            ImGui.SetNextItemWidth(Width);
            changed |= ImGui.SliderFloat("In the fist: out from the palm", ref config.LeashGripOut, -0.03f, 0.06f, "%.3f m");
            ImGui.SetNextItemWidth(Width);
            changed |= ImGui.SliderFloat("In the fist: toward the fingertips", ref config.LeashGripAlong, -0.05f, 0.06f, "%.3f m");
            ImGui.SetNextItemWidth(Width);
            changed |= ImGui.SliderFloat("In the fist: toward the thumb", ref config.LeashGripSide, -0.05f, 0.05f, "%.3f m");
            ImGui.SetNextItemWidth(Width);
            changed |= ImGui.SliderFloat("Fingers curled on", ref config.LeashGripCurl, -20f, 70f, "%.0f deg");
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("How much tighter than the usual grip the fingers close round the strap.");
            ImGui.SetNextItemWidth(Width);
            changed |= ImGui.SliderFloat("Thumb curled on", ref config.LeashThumbCurl, -60f, 80f, "%.0f deg");
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("The thumb bent on in over the fingers (negative: further out).");
            ImGui.Spacing();
            ImGui.SetNextItemWidth(Width);
            changed |= ImGui.SliderFloat("Keeps off the body", ref config.LeashClearance, 0f, 0.5f, "%.3f m");
            ImGui.SetNextItemWidth(Width);
            changed |= ImGui.SliderFloat("Clip forward", ref config.LeashClipForward, -0.05f, 0.2f, "%.3f m");
            ImGui.SetNextItemWidth(Width);
            changed |= ImGui.SliderFloat("Clip down", ref config.LeashClipDown, -0.1f, 0.15f, "%.3f m");
            changed |= ImGui.Checkbox("Ring slides round the collar", ref config.LeashRingSlides);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("The clip slides round the neck toward the hand pulling - walked in front of you, it's at the\nback of the neck, so the chain doesn't run back through them. Off: always at the throat.");
            if(config.LeashRingSlides) {
                ImGui.SetNextItemWidth(Width);
                changed |= ImGui.SliderFloat("Clip back", ref config.LeashClipBack, 0f, 0.2f, "%.3f m");
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("Slid round to the back of the neck: how far behind the neck bone the ring sits.");
            }
            return changed;
        }

        private bool Advanced(Settings config) {
            var changed = false;
            ImGui.SetNextItemWidth(Width);
            changed |= ImGui.SliderFloat("Reach", ref config.MaxDistance, 1.5f, 12f, "%.1f m");
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("How far the camera can be from a character (scaled by the character's size).");
            ImGui.SetNextItemWidth(Width);
            var ms = (int)MathF.Round(config.ClickTime * 1000);
            if(ImGui.SliderInt("Slap / grab time", ref ms, 80, 500, "%d ms")) { config.ClickTime = ms / 1000f; changed = true; }
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("A click shorter than this is a slap; holding longer grabs.");
            ImGui.SetNextItemWidth(Width);
            var cm = Plugin.HandDistanceLocked ? Plugin.LockedHandDistance * 100 : config.HandDistance * 100;
            ImGui.BeginDisabled(Plugin.HandDistanceLocked);
            if(ImGui.SliderFloat("Hand distance", ref cm, Plugin.HandCloser * 100, Plugin.HandFurther * 100, "%+.1f cm")) { config.HandDistance = cm / 100; changed = true; }
            ImGui.EndDisabled();
            ImGui.Spacing();
            if(ImGui.Checkbox("Logging", ref config.DebugLog)) { LoggingOn = config.DebugLog; changed = true; }
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Everything to the log (off: only errors). Anyone can turn it on with /slappy debug.");
            // (always clickable: greyed out with logging off, a ticked box couldn't be unticked)
            changed |= ImGui.Checkbox("Perf timings", ref config.PerfLog);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("The time each step takes per frame, logged every few seconds (only while Logging is on).");
            ImGui.Spacing();
            if(ImGui.Button("Tuning...")) plugin.tuningWindow.Toggle();
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Every number of every part, to try values live (/slappy tuning).");
            ImGui.SameLine();
            if(ImGui.Button("Floor watch")) plugin.StartFloorProbe();
            ImGui.SameLine();
            if(ImGui.Button(plugin.frozen != 0 ? "Unfreeze target" : "Freeze target (test)")) plugin.ToggleFreezeTest();
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("/slappy freeze: blocks the game moving your target (another player) on your screen - chat says if it works.");
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("/slappy floor: logs what changes under you (road / water) - on / off.");
            return changed;
        }

        /// <summary>The six spots the leashed walk at: drawn round you, each one's angle and distance.</summary>
        private bool LeashSpots(Settings config) {
            var changed = false;
            if(config.LeashSpotAngle is not { Length: 6 }) { config.LeashSpotAngle = new[] { 28f, 76f, 109f, 38f, 75f, 110f }; changed = true; }
            if(config.LeashSpotDistance is not { Length: 6 }) { config.LeashSpotDistance = new[] { 1.15f, 1.36f, 1.72f, 1.44f, 1.65f, 1.74f }; changed = true; }
            if(config.LeashFrontAngle is not { Length: 6 }) { config.LeashFrontAngle = new[] { 20f, 46f, 70f, 20f, 46f, 70f }; changed = true; }
            if(config.LeashFrontDistance is not { Length: 6 }) { config.LeashFrontDistance = new[] { 1.45f, 1.20f, 1.58f, 1.45f, 1.20f, 1.58f }; changed = true; }
            ImGui.TextUnformatted("Mode:");
            ImGui.SameLine();
            changed |= ImGui.RadioButton("Pulled behind", ref config.LeashMode, 0);
            ImGui.SameLine();
            changed |= ImGui.RadioButton("Walked in front", ref config.LeashMode, 1);
            ImGui.SameLine();
            changed |= ImGui.RadioButton("Free Mode", ref config.LeashMode, 2);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("/slappy cpose switches between these. Each mode has its own spots - the ones below are the mode picked here.");
            var front = config.LeashMode == 1;
            var angles = front ? config.LeashFrontAngle : config.LeashSpotAngle;
            var distances = front ? config.LeashFrontDistance : config.LeashSpotDistance;
            if(front) {
                ImGui.SetNextItemWidth(Width);
                changed |= ImGui.SliderFloat("Arms forward", ref config.LeashFrontArm, 0f, 70f, "%.0f deg");
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("Walking them in front: the arms holding leashes swung forward at the shoulder.");
                ImGui.SetNextItemWidth(Width);
                changed |= ImGui.SliderFloat("Forearms up", ref config.LeashFrontForearm, 0f, 70f, "%.0f deg");
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("...and the forearms bent on up that much more at the elbow.");
            }
            changed |= ImGui.Checkbox("Show the spots", ref config.LeashShowSpots);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("The six spots drawn on the ground round you: blue the left hand's, orange the right's,\nbright where someone's on that leash (a white line to where they really are).");
            ImGui.SameLine();
            changed |= ImGui.Checkbox("Put them there now", ref config.LeashPlaceNow);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("The leashed walk straight onto their spots and stay on them, standing too, facing your way -\nto see how it looks while you set it up. Off: they're only pulled there as you walk.");
            changed |= ImGui.Checkbox("Sized to the leashed one", ref config.LeashScaleByBody);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("The leash bigger / smaller with the one on it (race and height - their neck's height standing),\nand their spots that much nearer / further too.");
            if(config.LeashScaleByBody) {
                ImGui.SetNextItemWidth(Width);
                changed |= ImGui.SliderFloat("Made for a neck at", ref config.LeashBodyHeight, 0.8f, 2f, "%.2f m");
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("Someone whose neck is this high gets the leash at its plain size (and the spots as set).");
                foreach(var line in plugin.leashLines)
                    ImGui.TextDisabled($"  {plugin.NameOf(line.Actor)}: {plugin.LeashBodyScaleKnown(line.Actor) * 100:0}%");
            }
            ImGui.SetNextItemWidth(Width);
            changed |= ImGui.SliderFloat("Keep apart", ref config.LeashKeepApart, 0.2f, 1.2f, "%.2f m");
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("How close two leashed ones (or one and you) can stand - the rings' size.");
            ImGui.TextDisabled(front ? "Angle: round from straight ahead of you, toward that hand's side (negative: past the front).\nDistance: how far out in front they're walked."
                : "Angle: round from right behind you, toward that hand's side (negative: past behind).\nDistance: closer than it they stay put, further you pull them.");
            plugin.leashSpotHovered = -1;
            var hovered = -1;
            if(ImGui.BeginTable("##leashspots", 3, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.RowBg)) {
                ImGui.TableSetupColumn("Spot", ImGuiTableColumnFlags.WidthFixed, 40);
                ImGui.TableSetupColumn("Angle");
                ImGui.TableSetupColumn("Distance");
                ImGui.TableHeadersRow();
                for(var i = 0; i < 6; i++) {
                    var side = i / 3;
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.TextColored(side == 0 ? new Vector4(0.35f, 0.75f, 1f, 1f) : new Vector4(1f, 0.55f, 0.35f, 1f), $"{(side == 0 ? "L" : "R")}{i % 3 + 1}");
                    var rowHovered = ImGui.IsItemHovered();
                    ImGui.TableNextColumn();
                    ImGui.SetNextItemWidth(-1);
                    changed |= ImGui.SliderFloat($"##angle{i}", ref angles[i], -90f, 180f, "%.0f deg");
                    rowHovered |= ImGui.IsItemHovered() || ImGui.IsItemActive();
                    ImGui.TableNextColumn();
                    ImGui.SetNextItemWidth(-1);
                    changed |= ImGui.SliderFloat($"##distance{i}", ref distances[i], 0.3f, 2.5f, "%.2f m");
                    rowHovered |= ImGui.IsItemHovered() || ImGui.IsItemActive();
                    if(rowHovered) hovered = i;
                }
                ImGui.EndTable();
            }
            plugin.leashSpotHovered = hovered;
            var chain = 1.314f * config.LeashSize;
            for(var i = 0; i < 6; i++)
                if(distances[i] > chain + 0.25f) {
                    ImGui.TextColored(new Vector4(1f, 0.6f, 0.3f, 1f), $"Some spots are further than the chain reaches ({chain:0.00} m) - it'll stretch.");
                    break;
                }
            if(ImGui.Button("Left onto right")) {
                for(var i = 0; i < 3; i++) { angles[3 + i] = angles[i]; distances[3 + i] = distances[i]; }
                changed = true;
            }
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("The right hand's spots made the mirror of the left's.");
            ImGui.SameLine();
            if(ImGui.Button("Right onto left")) {
                for(var i = 0; i < 3; i++) { angles[i] = angles[3 + i]; distances[i] = distances[3 + i]; }
                changed = true;
            }
            ImGui.SameLine();
            if(ImGui.Button("Reset##spots")) {
                if(front) {
                    config.LeashFrontAngle = new[] { 20f, 46f, 70f, 20f, 46f, 70f };
                    config.LeashFrontDistance = new[] { 1.45f, 1.20f, 1.58f, 1.45f, 1.20f, 1.58f };
                } else {
                    config.LeashSpotAngle = new[] { 28f, 76f, 109f, 38f, 75f, 110f };
                    config.LeashSpotDistance = new[] { 1.15f, 1.36f, 1.72f, 1.44f, 1.65f, 1.74f };
                }
                changed = true;
            }
            if(ImGui.Button("Copy the numbers")) {
                static string List(float[] v, string f) => string.Join(", ", Array.ConvertAll(v, x => x.ToString(f, System.Globalization.CultureInfo.InvariantCulture) + "f"));
                ImGui.SetClipboardText($"LeashSpotAngle = {{ {List(config.LeashSpotAngle, "0")} }};\nLeashSpotDistance = {{ {List(config.LeashSpotDistance, "0.00")} }};\nLeashFrontAngle = {{ {List(config.LeashFrontAngle, "0")} }};\nLeashFrontDistance = {{ {List(config.LeashFrontDistance, "0.00")} }};\nLeashKeepApart = {config.LeashKeepApart.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}f;");
            }
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("To the clipboard - paste them to me to make them the defaults.");
            return changed;
        }

        private string tuneSkin = "steel";

        /// <summary>A skin's look tuned - put on the leashes with it as soon as a slider's let go.</summary>
        private bool SkinTuner(Settings config) {
            var changed = false;
            ImGui.SetNextItemWidth(Width);
            if(ImGui.BeginCombo("Skin##tuneskin", LeashSkinName(tuneSkin))) {
                foreach(var (id, name, _) in LeashSkins) if(id != LeashSkinClassic && ImGui.Selectable(name, id == tuneSkin)) tuneSkin = id;
                ImGui.EndCombo();
            }
            var look = plugin.SkinLook(tuneSkin).Copy();
            var edited = false;
            var apply = false;
            void Done() { if(ImGui.IsItemDeactivatedAfterEdit()) apply = true; }
            ImGui.SetNextItemWidth(Width);
            edited |= ImGui.ColorEdit3("Metal colour", ref look.Metal); Done();
            ImGui.SetNextItemWidth(Width);
            edited |= ImGui.SliderFloat("Metal roughness", ref look.MetalRough, 0.02f, 1f, "%.2f"); Done();
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Low: a sharp mirror shine; high: soft, brushed.");
            ImGui.SetNextItemWidth(Width);
            edited |= ImGui.SliderFloat("Metalness", ref look.Metalness, 0f, 1f, "%.2f"); Done();
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("1: all metal (its colour from reflections - darker where there's little to reflect);\nlower: some of its own colour lit too (brighter, less like metal).");
            ImGui.SetNextItemWidth(Width);
            edited |= ImGui.SliderFloat("Shine", ref look.Shine, 0f, 4f, "%.2f"); Done();
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("How bright its highlights are.");
            ImGui.SetNextItemWidth(Width);
            edited |= ImGui.SliderFloat("Glow", ref look.Glow, 0f, 0.5f, "%.3f"); Done();
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("A little light of its own (its colour) - lifts it out of the dark.");
            ImGui.SetNextItemWidth(Width);
            edited |= ImGui.ColorEdit3("Leather colour", ref look.Leather); Done();
            ImGui.SetNextItemWidth(Width);
            edited |= ImGui.SliderFloat("Leather roughness", ref look.LeatherRough, 0.02f, 1f, "%.2f"); Done();
            if(edited) {
                config.LeashSkinLooks ??= new();
                config.LeashSkinLooks[tuneSkin] = look;
                changed = true;
            }
            if(apply) plugin.RefreshSkin(tuneSkin);
            if(ImGui.Button("Back as it comes##skinreset")) {
                config.LeashSkinLooks?.Remove(tuneSkin);
                plugin.RefreshSkin(tuneSkin);
                changed = true;
            }
            ImGui.SameLine();
            if(ImGui.Button("Copy the numbers##skincopy")) {
                var ci = System.Globalization.CultureInfo.InvariantCulture;
                string F(float v) => v.ToString("0.###", ci) + "f";
                string V(Vector3 v) => $"new({F(v.X)}, {F(v.Y)}, {F(v.Z)})";
                ImGui.SetClipboardText($"\"{tuneSkin}\" => new() {{ Metal = {V(look.Metal)}, MetalRough = {F(look.MetalRough)}, Metalness = {F(look.Metalness)}, Shine = {F(look.Shine)}, Glow = {F(look.Glow)}, Leather = {V(look.Leather)}, LeatherRough = {F(look.LeatherRough)} }},");
            }
            ImGui.TextDisabled("Have a leash out in this skin to see it change.");
            return changed;
        }

        private static bool Percent(string label, ref float value, float min, float max, string tip) {
            var percent = (int)MathF.Round(value * 100);
            var changed = ImGui.SliderInt(label, ref percent, (int)(min * 100), (int)(max * 100), "%d%%");
            if(changed) value = percent / 100f;
            if(ImGui.IsItemHovered()) ImGui.SetTooltip(tip);
            return changed;
        }
    }
}
