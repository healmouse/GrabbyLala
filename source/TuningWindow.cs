using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace GrabbySlappy;

public sealed partial class Plugin {
    /// <summary>
    /// Tuning: every number of every part, live. Changes apply from the next touch. Nothing is saved - "Copy values"
    /// puts them all on the clipboard to paste back to whoever sets the defaults.
    /// </summary>
    private sealed class TuningWindow : Window {
        private readonly Plugin plugin;
        private int selected;

        // what each part started with, for "Reset"
        private static readonly ZoneDef[] DefaultAll = (ZoneDef[])ZoneDef.All.Clone();
        private static readonly ZoneDef DefaultRue = ZoneDef.RueBelly;
        private static readonly ZoneDef[] DefaultSoft = (ZoneDef[])ZoneDef.SoftThighs.Clone();
        private static readonly (float Up, float Down, float Side) DefaultBend = (GrabRules.BendUp, GrabRules.BendDown, GrabRules.BendSide);

        public TuningWindow(Plugin plugin) : base("Slappy & Grabby Tuning###GrabbySlappyTuning") {
            this.plugin = plugin;
            Size = new Vector2(460, 620);
            SizeCondition = ImGuiCond.FirstUseEver;
        }

        /// <summary>A tunable part: its name and every zone it covers (left and right together).</summary>
        private sealed record Part(string Label, List<(Func<ZoneDef> Get, Action<ZoneDef> Set)> Zones);

        /// <summary>The parts, left and right grouped: Butt, Breasts, Belly, Thighs, Penis, Balls, Rue belly, Thigh jiggle bones.</summary>
        private static List<Part> Parts() {
            var parts = new List<Part>();
            Part For(string label) {
                var part = parts.Find(p => p.Label == label);
                if(part == null) parts.Add(part = new Part(label, new()));
                return part;
            }
            for(var i = 0; i < ZoneDef.All.Length; i++) {
                if(ZoneDef.All[i].Kind is ZoneKind.Skin or ZoneKind.Hand) continue;
                var index = i;
                var label = ZoneDef.All[i].Kind switch {
                    ZoneKind.Belly => "Vanilla Belly", ZoneKind.Thighs => "Vanilla Thighs", var kind => kind.ToString(),
                };
                For(label).Zones.Add((() => ZoneDef.All[index], d => ZoneDef.All[index] = d));
            }
            For("Rue belly").Zones.Add((() => ZoneDef.RueBelly, d => ZoneDef.RueBelly = d));
            for(var i = 0; i < ZoneDef.SoftThighs.Length; i++) {
                var index = i;
                For("Thigh jiggle bones").Zones.Add((() => ZoneDef.SoftThighs[index], d => ZoneDef.SoftThighs[index] = d));
            }
            return parts;
        }

        public override void Draw() {
            var parts = Parts();
            selected = Math.Clamp(selected, 0, parts.Count - 1);
            ImGui.TextWrapped("Changes apply from the next grab or slap. They are not saved: use Copy values and send them over.");
            if(ImGui.Button("Copy values")) ImGui.SetClipboardText(Dump(parts));
            ImGui.SameLine();
            if(ImGui.Button("Reset all")) {
                Array.Copy(DefaultAll, ZoneDef.All, DefaultAll.Length);
                ZoneDef.RueBelly = DefaultRue;
                Array.Copy(DefaultSoft, ZoneDef.SoftThighs, DefaultSoft.Length);
                (GrabRules.BendUp, GrabRules.BendDown, GrabRules.BendSide) = DefaultBend;
            }
            ImGui.Separator();

            ImGui.SetNextItemWidth(-1);
            if(ImGui.BeginCombo("##Part", parts[selected].Label)) {
                for(var i = 0; i < parts.Count; i++)
                    if(ImGui.Selectable(parts[i].Label, i == selected)) selected = i;
                ImGui.EndCombo();
            }

            var def = parts[selected].Zones[0].Get();
            var changed = false;
            var r = def.Radius; var f = def.Frequency; var d = def.Damping; var pull = def.MaxPull * 100; var angle = def.MaxAngle;
            var move = def.MoveShare; var tilt = def.TiltShare; var kick = def.SlapKick; var spin = def.SlapSpin;
            var bulge = def.SlapBulge * 100; var squeeze = def.Squeeze * 100; var limit = def.PullLimit * 100;
            var fingerAngle = def.FingerAngle;
            ImGui.TextDisabled("Feel");
            changed |= Slider("Bounce speed (Hz)", ref f, 0.3f, 8f, "%.2f", "How fast it wobbles (before the Bounce speed setting).");
            changed |= Slider("Damping", ref d, 0.02f, 1f, "%.2f", "0 = wobbles forever, 1 = no wobble at all.");
            ImGui.TextDisabled("Grab");
            changed |= Slider("Pull limit (%)", ref limit, 5f, 300f, "%.0f", "This part's share of the Pull limit setting.");
            changed |= Slider("Max slide (cm)", ref pull, 0f, 20f, "%.1f", "How far the bone itself can be moved.");
            changed |= Slider("Max angle (deg)", ref angle, 0f, 120f, "%.0f", "How far it can tilt / twist / bend.");
            changed |= Slider("Slide share", ref move, 0f, 2f, "%.2f", "How much of a drag moves it.");
            changed |= Slider("Tilt share", ref tilt, 0f, 3f, "%.2f", "How much of a drag tilts / twists / bends it.");
            changed |= Slider("Squeeze (%)", ref squeeze, 0f, 20f, "%.1f", "How much it squashes while held.");
            ImGui.TextDisabled("Slap");
            changed |= Slider("Push (m/s)", ref kick, 0f, 5f, "%.2f", "How hard a slap pushes it.");
            changed |= Slider("Swing (deg)", ref spin, 0f, 60f, "%.0f", "How much a slap swings / twists it.");
            changed |= Slider("Bulge (%)", ref bulge, 0f, 30f, "%.1f", "How much a slap squashes it (it springs back out).");
            ImGui.TextDisabled("Hand grab");
            changed |= Slider("Finger direction (deg)", ref fingerAngle, -180f, 180f, "%.0f",
                "Where the fingers point when a hand grabs this part: 0 = up the body, 90 = toward the middle, 180 = down.");
            ImGui.TextDisabled("Circle");
            changed |= Slider("Circle size (m)", ref r, 0.02f, 0.3f, "%.3f", "The circle's radius on a normal-sized character.");
            if(changed) {
                var updated = def with {
                    Radius = r, Frequency = f, Damping = d, MaxPull = pull / 100, MaxAngle = angle, MoveShare = move, TiltShare = tilt,
                    SlapKick = kick, SlapSpin = spin, SlapBulge = bulge / 100, Squeeze = squeeze / 100, PullLimit = limit / 100,
                    FingerAngle = fingerAngle,
                };
                // left and right get the same numbers (each keeps its own bones)
                foreach(var (get, set) in parts[selected].Zones) {
                    var own = get();
                    set(updated with { Name = own.Name, Bone = own.Bone, Carry = own.Carry, Chains = own.Chains, Kind = own.Kind });
                }
            }

            if(def.Kind == ZoneKind.Penis) {
                ImGui.Separator();
                ImGui.TextDisabled("Bend limits (degrees)");
                Slider("Up", ref GrabRules.BendUp, 0f, 179f, "%.0f", "Toward the belly.");
                Slider("Down", ref GrabRules.BendDown, 0f, 179f, "%.0f", "Away from the belly.");
                Slider("Sides", ref GrabRules.BendSide, 0f, 179f, "%.0f", "Left and right.");
                ImGui.TextDisabled("(The penis's Max angle above isn't used: these limits are.)");
            }

            DrawHandTest();
        }

        private int testZone;
        private int testHand;   // 0 = nearest, 1 = left, 2 = right
        private static readonly string[] HandNames = { "Nearest hand", "Left hand", "Right hand" };

        /// <summary>Test mode for "Grab with hands": hold a hand on one of your own parts and tune it live.</summary>
        private void DrawHandTest() {
            ImGui.Spacing();
            if(!ImGui.CollapsingHeader("Hands (test mode)")) return;
            var config = plugin.config;
            var changed = ImGui.Checkbox("Show hand debug", ref config.HandDebug);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Draws the arm (blue; red = too far), the target (gold cross), the surface (gold ring)\n" +
                "and which way the palm faces (pink line). With distance / reach in metres.");
            // hold a hand on one of your own parts, no key or mouse needed
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.45f);
            if(ImGui.BeginCombo("##TestZone", ZoneDef.All[testZone].Name)) {
                for(var i = 0; i < ZoneDef.All.Length; i++)
                    if(ZoneDef.All[i].Kind is not (ZoneKind.Skin or ZoneKind.Hand) && ImGui.Selectable(ZoneDef.All[i].Name, i == testZone)) testZone = i;
                ImGui.EndCombo();
            }
            ImGui.SameLine();
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.5f);
            if(ImGui.BeginCombo("##TestHand", HandNames[testHand])) {
                for(var i = 0; i < HandNames.Length; i++)
                    if(ImGui.Selectable(HandNames[i], i == testHand)) testHand = i;
                ImGui.EndCombo();
            }
            ImGui.SameLine();
            if(plugin.TestHolding) {
                if(ImGui.Button("Let go")) plugin.TestRelease();
            } else if(ImGui.Button("Hold")) {
                plugin.TestHold(testZone, testHand);
                config.HandDebug = true;
            }
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Puts a hand on that part of your own character until you let go.");

            ImGui.Checkbox("Show skin points (test)", ref plugin.ShowSkin);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Dots where the plugin thinks your butt (pink), breasts (blue) and penis (gold) skin is,\n" +
                "read from every model you wear. They should sit on the skin and move with it.");
            if(plugin.ShowSkin) {
                ImGui.SameLine();
                if(ImGui.Button("Read again")) plugin.ForgetSkins();
                if(!string.IsNullOrEmpty(plugin.SkinNote)) {
                    ImGui.SameLine();
                    if(ImGui.Button("Copy skin note")) ImGui.SetClipboardText(plugin.SkinNote);
                    ImGui.TextWrapped(plugin.SkinNote);
                }
            }
            changed |= GripTune("Breast grip", config.TuneFor(ZoneKind.Breasts));
            changed |= GripTune("Butt grip", config.TuneFor(ZoneKind.Butt));

            var cm = Plugin.HandDistanceLocked ? Plugin.LockedHandDistance * 100 : config.HandDistance * 100;
            ImGui.BeginDisabled(Plugin.HandDistanceLocked);
            if(Slider("Hand distance (cm)", ref cm, Plugin.HandCloser * 100, Plugin.HandFurther * 100, "%+.1f", "Closer (-) or further (+) than the example grip.")) { config.HandDistance = cm / 100; changed = true; }
            ImGui.EndDisabled();
            changed |= Slider("Finger curl (deg)", ref config.FingerCurl, -20f, 90f, "%.0f", "Per finger joint. Negative opens the hand.");
            changed |= Slider("Thumb curl (deg)", ref config.ThumbCurl, -45f, 90f, "%.0f", "Per thumb joint.");
            changed |= Slider("Palm turn (deg)", ref config.PalmTurn, -180f, 180f, "%.0f", "Extra turn on every part's finger direction (set each part's own one above).");
            changed |= Slider("Elbow drop", ref config.ElbowDrop, -1f, 2f, "%.2f", "How much the elbow sinks (negative: lifts it).");
            changed |= Slider("Shoulder help", ref config.ShoulderHelp, 0f, 1f, "%.2f", "How much the shoulder (collarbone) turns toward where the hand reaches\n(0: not at all; it never turns more than 10 degrees).");
            if(ImGui.TreeNode("Grabbing others")) {
                ImGui.TextDisabled("Someone else's part below this height: your fingers point down; above it: up.");
                changed |= Slider("Butt: turns at (cm)", ref config.FlipHeightButt, -80f, 40f, "%.0f", "Below (-) / above (+) your shoulder.");
                changed |= Slider("Breasts: turns at (cm)", ref config.FlipHeightBreasts, -80f, 40f, "%.0f", "Below (-) / above (+) your shoulder.");
                changed |= Slider("Blend (cm)", ref config.FlipBlend, 1f, 60f, "%.0f", "Over how much height it turns from down to up (small: sudden, big: gradual).");
                changed |= Slider("Let go past arm's length (%)", ref config.LetGoPast, 0f, 60f, "%.0f",
                    "How far past your arm's length (shoulder to wrist) the held spot can get before the hand lets go - for 0.3 s\n" +
                    "(grabbing reaches about as far: 5 points less) " +
                    "(50: the default). It takes hold again once back 13 points inside that.\n" +
                    "Bigger: the arm stretches out further (it can look over-straight) before letting go.");
                changed |= Slider("Let go when turned away (deg)", ref config.FaceAwayAngle, 45f, 180f, "%.0f",
                    "How far round from where you face someone you're holding can be before the hand lets go\n(90: to your side, 180: never). It takes hold again when you turn back.");
                if(ImGui.Button("Reset##flip")) { config.FlipHeightButt = -40f; config.FlipHeightBreasts = -12f; config.FlipBlend = 15f; config.FaceAwayAngle = 100f; config.LetGoPast = 50f; changed = true; }
                ImGui.SameLine();
                if(ImGui.Button("Copy values##flip")) ImGui.SetClipboardText(string.Create(CultureInfo.InvariantCulture,
                    $"Flip: butt {config.FlipHeightButt:0} cm, breasts {config.FlipHeightBreasts:0} cm, blend {config.FlipBlend:0} cm, let go turned {config.FaceAwayAngle:0} deg, past arm {config.LetGoPast:0}%"));
                ImGui.TreePop();
            }
            if(ImGui.TreeNode("Thumb")) {
                ImGui.TextDisabled("The thumb is posed exactly as in the example grips; these adjust it on top.\nIts base bends a little to touch the skin; its tip stays as in the example.");
                changed |= Slider("Spread (deg)", ref config.ThumbSpread, -90f, 90f, "%.0f", "Away from (+) / toward (-) the index finger, flat along the palm.");
                changed |= Slider("Lift (deg)", ref config.ThumbLift, -90f, 90f, "%.0f", "Toward the palm side (+) / the back of the hand (-).");
                changed |= Slider("Twist (deg)", ref config.ThumbTwist, -90f, 90f, "%.0f", "Rolls the thumb round its own length (which side its pad faces).");
                changed |= Slider("Bend direction (deg)", ref config.ThumbHinge, -90f, 90f, "%.0f", "Tilts which way it bends when it curls.");
                changed |= Slider("Base joint bend", ref config.ThumbBaseBend, 0f, 90f, "%.0f", "How far the thumb's base joint can bend to reach the skin (degrees).");
                if(ImGui.Button("Reset thumb")) {
                    config.ThumbSpread = config.ThumbLift = config.ThumbTwist = config.ThumbHinge = 0;
                    config.ThumbBaseBend = 20f;
                    changed = true;
                }
                ImGui.SameLine();
                if(ImGui.Button("Copy thumb values")) ImGui.SetClipboardText(string.Create(CultureInfo.InvariantCulture,
                    $"Thumb: spread {config.ThumbSpread:0}, lift {config.ThumbLift:0}, twist {config.ThumbTwist:0}, bend direction {config.ThumbHinge:0}, " +
                    $"base bend {config.ThumbBaseBend:0}"));
                ImGui.TreePop();
            }
            if(ImGui.TreeNode("Elbow (penis grip)")) {
                changed |= Slider("Out to the side", ref config.ElbowOut, -1f, 2f, "%.2f", "How much the elbow points away from your body's middle.");
                changed |= Slider("Down", ref config.ElbowDown, -1f, 2f, "%.2f", "How much the elbow points down (negative: up).");
                changed |= Slider("Back", ref config.ElbowBack, -1f, 2f, "%.2f", "How much the elbow points back (negative: forward).");
                changed |= Slider("Turn (deg)", ref config.ElbowTurn, -180f, 180f, "%.0f", "Swings the elbow round the shoulder-to-hand line.");
                changed |= ImGui.Checkbox("Elbow bends the other way", ref config.ElbowFlip);
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("Tick if the arm bends backwards at the elbow.");
                changed |= ImGui.Checkbox("Keep the arm out of the body", ref config.AvoidBody);
                if(ImGui.IsItemHovered()) ImGui.SetTooltip("Penis grip: swings the elbow a little (75 degrees at most) if the arm would sink into your\nwaist / belly / hips. A light touch and the shoulder / armpit don't count.");
                changed |= Slider("Arm thickness", ref config.ArmClearance, 0.3f, 2.5f, "%.2f", "How thick the arm counts as when keeping it out of the body (1 = about 8 cm upper arm, 6.5 cm forearm).");
                changed |= Slider("Elbow speed", ref config.ElbowEase, 1f, 30f, "%.0f", "How quickly the elbow follows (higher: snappier, lower: smoother).");
                if(ImGui.Button("Reset elbow")) {
                    config.ElbowOut = 1f; config.ElbowDown = 0.5f; config.ElbowBack = 0.35f; config.ElbowTurn = 0;
                    config.AvoidBody = false; config.ArmClearance = 1f; config.ElbowEase = 6f;
                    changed = true;
                }
                ImGui.SameLine();
                if(ImGui.Button("Copy elbow values")) ImGui.SetClipboardText(string.Create(CultureInfo.InvariantCulture,
                    $"Elbow: out {config.ElbowOut:0.##}, down {config.ElbowDown:0.##}, back {config.ElbowBack:0.##}, turn {config.ElbowTurn:0}, " +
                    $"avoid body {config.AvoidBody}, arm thickness {config.ArmClearance:0.##}, speed {config.ElbowEase:0}"));
                ImGui.TreePop();
            }
            var thick = config.PenisRadius * 200;
            if(Slider("Penis thickness (cm)", ref thick, 1.2f, 12f, "%.1f", "The tube the hand wraps round (across), when it couldn't be measured from the model.\nGrows with the shaft's Customize+ scale.")) { config.PenisRadius = thick / 200; changed = true; }
            changed |= Slider("Penis fit", ref config.PenisFit, 0.5f, 2f, "%.2f", "When measured from the model: 1 = its measured thickness, more = looser. The mouse wheel sets it while holding.");
            var penisGap = config.PenisHandDistance * 100;
            if(Slider("Penis hand distance (cm)", ref penisGap, -2f, 2f, "%.2f", "The penis grip's own hand distance (not the general one): 0 = the palm right on the shaft,\nless = tighter, more = looser.")) { config.PenisHandDistance = penisGap / 100; changed = true; }
            changed |= ImGui.Checkbox("More elbow examples", ref config.MoreArmExamples);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("On: where none of the posed example arms is near the way a hand reaches (hips, thighs, shoulders from the side...),\nworked-out ones give the elbow. Off: only the posed ones, as before - to compare.");
            changed |= ImGui.Checkbox("Steady elbows", ref config.SteadyElbows);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("On: an arm holding something keeps its elbow where it was - it leans and turns with your upper body,\nbut an emote's arm swing doesn't drag it about. Off: the elbow follows the animation's (as before).");
            changed |= ImGui.Checkbox("Penis grip follows the arm", ref config.PenisAdaptiveGrip);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("On: the hand wraps it as a hand would from wherever your arm comes - in front, behind, the side, above,\nyour own - the thumb toward the tip or the base. Off: always the one grip from the animation.");
            if(config.PenisAdaptiveGrip) changed |= Slider("Penis grip slant (deg)", ref config.PenisGripTilt, 0f, 60f, "%.0f", "How slanted the hand is along the shaft (the thumb's way) - a little more the more your arm runs along it (30 at most).");
            if(!string.IsNullOrEmpty(plugin.measureNote)) ImGui.TextDisabled(plugin.measureNote);
            changed |= ImGui.Checkbox("Snap hands to the skin", ref config.SnapToSkin);
            changed |= ImGui.Checkbox("Undo Customize+ on the grabbing arm", ref config.CancelArmChanges);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("While a hand grabs, your Customize+ profile's changes to that arm (rotations on the arm,\n" +
                "hand and finger bones, carried down the chain) are undone, so the arm is drawn exactly as posed.\nOff: the hand is aimed around them instead (less exact).");
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("The palm lands on the real skin (read from your models) and lies flat on it;\n" +
                "the fingers curl until they touch it. The wheel then moves the palm closer / further.");
            changed |= ImGui.Checkbox("Wrap fingers", ref config.WrapFingers);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("On: each finger bends (only its own way) until it touches the tube.\nOff: the animation's grip as it is, the hand just sits at the measured thickness.");
            if(ImGui.Button("Measure again")) plugin.ForgetMeasurements();
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("Forgets the measured thickness; it's measured again on the next grab (after changing body mods).");
            changed |= ImGui.Checkbox("Flip palm", ref config.FlipPalm);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip("If the back of the hand faces the part instead of the palm.");
            if(changed) plugin.Save();

            for(var side = 0; side < 2; side++) {
                var d = plugin.handDebug[side];
                if(!d.Valid) continue;
                ImGui.TextUnformatted(string.Create(CultureInfo.InvariantCulture,
                    $"{(side == 0 ? "Left" : "Right")} hand: {d.Distance:0.00} m to reach, arm {d.Reach:0.00} m - {(d.InReach ? "in reach" : "TOO FAR")}"));
            }
            if(ImGui.Button("Copy hand values")) ImGui.SetClipboardText(string.Create(CultureInfo.InvariantCulture,
                $"Hands: distance {config.HandDistance * 100:0.#} cm, finger curl {config.FingerCurl:0}, thumb curl {config.ThumbCurl:0}, " +
                $"palm turn {config.PalmTurn:0}, elbow drop {config.ElbowDrop:0.##}, penis thickness {config.PenisRadius * 200:0.#} cm, flip palm {config.FlipPalm}"));
        }

        private static readonly (string Label, float Min, float Max, string Tip)[] TuneRows = {
            ("Side (cm)", -10, 10, "Hand toward the outside (+) or the middle (-)."),
            ("Up (cm)", -10, 10, "Hand up (+) or down (-)."),
            ("Forward (cm)", -10, 10, "Hand forward (+) or back (-)."),
            ("Turn (deg)", -180, 180, "Turns the hand round the way the palm faces (spins it flat on the part)."),
            ("Tilt (deg)", -180, 180, "Tips the fingers toward (+) or away from (-) the part."),
            ("Roll (deg)", -180, 180, "Rolls the hand round the fingers' direction (thumb side / little finger side)."),
            ("Finger curl (deg)", -45, 60, "Per finger joint, on top of the example pose. Negative opens."),
            ("Thumb curl (deg)", -45, 60, "Per thumb joint, on top of the example pose. Negative opens."),
            ("Elbow (deg)", -180, 180, "Swings the elbow round the arm's line."),
        };

        /// <summary>The breast / butt grip's tuning, on top of the example pose. Both sides tune alike (mirrored).</summary>
        private static bool GripTune(string name, float[] tune) {
            if(!ImGui.TreeNode(name)) return false;
            var changed = false;
            for(var i = 0; i < TuneRows.Length && i < tune.Length; i++)
                changed |= Slider($"{TuneRows[i].Label}##{name}", ref tune[i], TuneRows[i].Min, TuneRows[i].Max, "%.1f", TuneRows[i].Tip);
            if(ImGui.Button($"Reset##{name}")) { Array.Clear(tune); changed = true; }
            ImGui.SameLine();
            if(ImGui.Button($"Copy values##{name}")) {
                var text = new StringBuilder($"{name}: ");
                for(var i = 0; i < TuneRows.Length && i < tune.Length; i++)
                    text.Append(string.Create(CultureInfo.InvariantCulture, $"{TuneRows[i].Label} {tune[i]:0.#}{(i + 1 < TuneRows.Length ? ", " : string.Empty)}"));
                ImGui.SetClipboardText(text.ToString());
            }
            ImGui.TreePop();
            return changed;
        }

        private static bool Slider(string label, ref float value, float min, float max, string format, string tip) {
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X * 0.55f);
            var changed = ImGui.SliderFloat(label, ref value, min, max, format);
            if(ImGui.IsItemHovered()) ImGui.SetTooltip(tip + "\nCtrl+click to type a value.");
            return changed;
        }

        private static string Dump(List<Part> parts) {
            var text = new StringBuilder("Slappy & Grabby tuning\n");
            foreach(var part in parts) {
                var label = part.Label;
                var d = part.Zones[0].Get();
                text.Append(string.Create(CultureInfo.InvariantCulture,
                    $"{label}: hz {d.Frequency:0.##}, damping {d.Damping:0.##}, pull limit {d.PullLimit * 100:0}%, slide {d.MaxPull * 100:0.#} cm, " +
                    $"angle {d.MaxAngle:0}, slide share {d.MoveShare:0.##}, tilt share {d.TiltShare:0.##}, squeeze {d.Squeeze * 100:0.#}%, " +
                    $"push {d.SlapKick:0.##}, swing {d.SlapSpin:0}, bulge {d.SlapBulge * 100:0.#}%, circle {d.Radius:0.###}, fingers {d.FingerAngle:0}\n"));
            }
            text.Append(string.Create(CultureInfo.InvariantCulture,
                $"Penis bend: up {GrabRules.BendUp:0}, down {GrabRules.BendDown:0}, sides {GrabRules.BendSide:0}\n"));
            return text.ToString();
        }
    }
}
