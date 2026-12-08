using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;

namespace GrabbySlappy;

// Hand signs: the hand that isn't holding the phone comes up between your face and the phone - toward its camera - and
// makes a sign (a finger heart, peace, ...), or flexes (a fist by the head, the bicep bulging). Each finger joint's way
// (and its roll) is kept in the hand's own frame - fingers / out of the palm / across - as made in Blender (the Hand
// Signs add-on exports them). Pairs are sent only which sign and where it's held; their plugin has the shapes.
public sealed partial class Plugin {
    // (each sign: for these joints in turn, the joint's way and its "across" way in the hand's frame - a right hand's)
    internal static readonly string[] SignJoints = {
        "j_oya_a", "j_oya_b", "j_hito_a", "j_hito_b", "iv_hito_c", "j_naka_a", "j_naka_b", "iv_naka_c",
        "j_kusu_a", "j_kusu_b", "iv_kusu_c", "j_ko_a", "j_ko_b", "iv_ko_c",
    };
    internal static readonly string[] SignKeys = { "heart", "ily", "peace", "ok", "middle", "l", "crossed", "fist" };
    internal static readonly string[] SignLabels = { "Heart", "Horns", "Peace", "OK", "Middle", "L", "Crossed", "Flex" };
    private const int FlexSign = 8;   // (1-based: the last - the fist by the head)

    private static readonly Dictionary<string, float[]> BuiltInSignShapes = new() {
        ["heart"] = new float[] { 0.8601f, 0.4501f, -0.24f, -0.1695f, -0.1931f, -0.9667f, 0.8026f, 0.2006f, 0.5618f, 0.5553f, 0.0908f, -0.8269f, 0.435f, 0.9f, -0.0211f, -0.0476f, -0.0005f, -0.999f, 0.0666f, 0.9977f, -0.0032f, -0.0474f, -0.0002f, -0.999f, -0.0728f, 0.9972f, 0.0035f, -0.0474f, -0.0001f, -0.999f, 0.1355f, 0.9906f, 0.0124f, 0.0921f, -0.0003f, -0.9959f, -0.9945f, 0.0492f, -0.091f, 0.0913f, 0.001f, -0.996f, -0.6106f, -0.7898f, -0.0558f, 0.0904f, 0.0007f, -0.9961f, 0.1355f, 0.9906f, 0.0124f, 0.0921f, -0.0003f, -0.9959f, -0.9945f, 0.0492f, -0.091f, 0.0913f, 0.001f, -0.996f, -0.6106f, -0.7898f, -0.0558f, 0.0904f, 0.0007f, -0.9961f, 0.1355f, 0.9906f, 0.0124f, 0.0921f, -0.0003f, -0.9959f, -0.9945f, 0.0492f, -0.091f, 0.0913f, 0.001f, -0.996f, -0.6106f, -0.7898f, -0.0558f, 0.0904f, 0.0007f, -0.9961f },
        ["ily"] = new float[] { 0.3518f, 0.0503f, -0.9347f, -0.8018f, -0.5001f, -0.3279f, 0.4507f, -0.0501f, -0.8913f, -0.8088f, -0.4467f, -0.3831f, 0.998f, 0.038f, -0.0484f, -0.0485f, -0.001f, -0.999f, 0.998f, 0.038f, -0.0484f, -0.0485f, -0.001f, -0.999f, 0.998f, 0.038f, -0.0484f, -0.0485f, -0.001f, -0.999f, 0.1355f, 0.9906f, 0.0124f, 0.0921f, -0.0003f, -0.9959f, -0.9945f, 0.0492f, -0.091f, 0.0913f, 0.001f, -0.996f, -0.6106f, -0.7898f, -0.0558f, 0.0904f, 0.0007f, -0.9961f, 0.1355f, 0.9906f, 0.0124f, 0.0921f, -0.0003f, -0.9959f, -0.9945f, 0.0492f, -0.091f, 0.0913f, 0.001f, -0.996f, -0.6106f, -0.7898f, -0.0558f, 0.0904f, 0.0007f, -0.9961f, 0.9434f, 0.038f, 0.329f, 0.3293f, -0.001f, -0.9444f, 0.9434f, 0.038f, 0.329f, 0.3293f, -0.001f, -0.9444f, 0.9434f, 0.038f, 0.329f, 0.3293f, -0.001f, -0.9444f },
        ["peace"] = new float[] { 0.5514f, 0.7018f, 0.4511f, 0.337f, 0.3067f, -0.8904f, 0.2519f, 0.6046f, 0.7557f, 0.5002f, 0.5868f, -0.6371f, 0.9922f, 0.038f, -0.1179f, -0.1181f, -0.001f, -0.9932f, 0.9922f, 0.038f, -0.1179f, -0.1181f, -0.001f, -0.9932f, 0.9922f, 0.038f, -0.1179f, -0.1181f, -0.001f, -0.9932f, 0.9641f, 0.038f, 0.2624f, 0.2626f, -0.001f, -0.9651f, 0.9641f, 0.038f, 0.2624f, 0.2626f, -0.001f, -0.9651f, 0.9641f, 0.038f, 0.2624f, 0.2626f, -0.001f, -0.9651f, 0.1355f, 0.9906f, 0.0124f, 0.0921f, -0.0003f, -0.9959f, -0.9945f, 0.0492f, -0.091f, 0.0913f, 0.001f, -0.996f, -0.6106f, -0.7898f, -0.0558f, 0.0904f, 0.0007f, -0.9961f, 0.1355f, 0.9906f, 0.0124f, 0.0921f, -0.0003f, -0.9959f, -0.9945f, 0.0492f, -0.091f, 0.0913f, 0.001f, -0.996f, -0.6106f, -0.7898f, -0.0558f, 0.0904f, 0.0007f, -0.9961f },
        ["ok"] = new float[] { 0.7796f, 0.5498f, -0.2999f, -0.2191f, -0.2102f, -0.953f, 0.8575f, 0.5044f, -0.1009f, -0.0493f, -0.1159f, -0.9922f, 0.6768f, 0.7334f, 0.0619f, 0.0917f, -0.0008f, -0.9959f, -0.21f, 0.9774f, -0.0192f, 0.0921f, 0.0001f, -0.9959f, -0.7303f, 0.6796f, -0.0668f, 0.0919f, 0.0006f, -0.9959f, 0.9763f, 0.1767f, 0.1238f, 0.1258f, -0.001f, -0.9922f, 0.9424f, 0.3119f, 0.1195f, 0.126f, -0.001f, -0.9922f, 0.9185f, 0.3774f, 0.1165f, 0.126f, -0.001f, -0.9922f, 0.9474f, 0.2109f, 0.2402f, 0.2459f, -0.001f, -0.9695f, 0.8975f, 0.3774f, 0.2275f, 0.246f, -0.001f, -0.9694f, 0.8622f, 0.4567f, 0.2186f, 0.2461f, -0.0009f, -0.9694f, 0.8909f, 0.2449f, 0.3823f, 0.3945f, -0.001f, -0.919f, 0.8382f, 0.4095f, 0.3597f, 0.3947f, -0.001f, -0.919f, 0.8023f, 0.4875f, 0.3443f, 0.3948f, -0.0009f, -0.9189f },
        ["middle"] = new float[] { 0.5514f, 0.7018f, 0.4511f, 0.337f, 0.3067f, -0.8904f, 0.2519f, 0.6046f, 0.7557f, 0.5002f, 0.5868f, -0.6371f, 0.1355f, 0.9906f, 0.0124f, 0.0921f, -0.0003f, -0.9959f, -0.9945f, 0.0492f, -0.091f, 0.0913f, 0.001f, -0.996f, -0.6106f, -0.7898f, -0.0558f, 0.0904f, 0.0007f, -0.9961f, 0.995f, 0.038f, 0.091f, 0.091f, -0.001f, -0.996f, 0.995f, 0.038f, 0.091f, 0.091f, -0.001f, -0.996f, 0.995f, 0.038f, 0.091f, 0.091f, -0.001f, -0.996f, 0.1355f, 0.9906f, 0.0124f, 0.0921f, -0.0003f, -0.9959f, -0.9945f, 0.0492f, -0.091f, 0.0913f, 0.001f, -0.996f, -0.6106f, -0.7898f, -0.0558f, 0.0904f, 0.0007f, -0.9961f, 0.1355f, 0.9906f, 0.0124f, 0.0921f, -0.0003f, -0.9959f, -0.9945f, 0.0492f, -0.091f, 0.0913f, 0.001f, -0.996f, -0.6106f, -0.7898f, -0.0558f, 0.0904f, 0.0007f, -0.9961f },
        ["l"] = new float[] { 0.1496f, 0.0499f, -0.9875f, -0.8176f, -0.5559f, -0.1513f, 0.2493f, -0.0499f, -0.9672f, -0.8479f, -0.4945f, -0.1924f, 0.9989f, 0.038f, 0.0214f, 0.0213f, -0.001f, -0.9999f, 0.9989f, 0.038f, 0.0214f, 0.0213f, -0.001f, -0.9999f, 0.9989f, 0.038f, 0.0214f, 0.0213f, -0.001f, -0.9999f, 0.1355f, 0.9906f, 0.0124f, 0.0921f, -0.0003f, -0.9959f, -0.9945f, 0.0492f, -0.091f, 0.0913f, 0.001f, -0.996f, -0.6106f, -0.7898f, -0.0558f, 0.0904f, 0.0007f, -0.9961f, 0.1355f, 0.9906f, 0.0124f, 0.0921f, -0.0003f, -0.9959f, -0.9945f, 0.0492f, -0.091f, 0.0913f, 0.001f, -0.996f, -0.6106f, -0.7898f, -0.0558f, 0.0904f, 0.0007f, -0.9961f, 0.1355f, 0.9906f, 0.0124f, 0.0921f, -0.0003f, -0.9959f, -0.9945f, 0.0492f, -0.091f, 0.0913f, 0.001f, -0.996f, -0.6106f, -0.7898f, -0.0558f, 0.0904f, 0.0007f, -0.9961f },
        ["crossed"] = new float[] { 0.6084f, 0.7098f, 0.3549f, 0.2733f, 0.2318f, -0.9338f, 0.4534f, 0.6549f, 0.6046f, 0.4414f, 0.4238f, -0.7912f, 0.937f, 0.2953f, 0.186f, 0.1949f, -0.001f, -0.981f, 0.9082f, 0.3774f, 0.1802f, 0.195f, -0.001f, -0.981f, 0.9082f, 0.3774f, 0.1802f, 0.195f, -0.001f, -0.981f, 0.9552f, -0.0666f, -0.2879f, -0.2888f, -0.001f, -0.9575f, 0.9571f, 0.0206f, -0.2885f, -0.2888f, -0.001f, -0.9576f, 0.9571f, 0.0206f, -0.2885f, -0.2888f, -0.001f, -0.9576f, 0.1355f, 0.9906f, 0.0124f, 0.0921f, -0.0003f, -0.9959f, -0.9945f, 0.0492f, -0.091f, 0.0913f, 0.001f, -0.996f, -0.6106f, -0.7898f, -0.0558f, 0.0904f, 0.0007f, -0.9961f, 0.1355f, 0.9906f, 0.0124f, 0.0921f, -0.0003f, -0.9959f, -0.9945f, 0.0492f, -0.091f, 0.0913f, 0.001f, -0.996f, -0.6106f, -0.7898f, -0.0558f, 0.0904f, 0.0007f, -0.9961f },
        ["fist"] = new float[] { 0.4963f, 0.7444f, 0.4467f, 0.3093f, 0.3285f, -0.8927f, 0.1483f, 0.5934f, 0.7911f, 0.4826f, 0.6546f, -0.5823f, 0.1355f, 0.9906f, 0.0124f, 0.0921f, -0.0003f, -0.9959f, -0.9945f, 0.0492f, -0.091f, 0.0913f, 0.001f, -0.996f, -0.6106f, -0.7898f, -0.0558f, 0.0904f, 0.0007f, -0.9961f, 0.1355f, 0.9906f, 0.0124f, 0.0921f, -0.0003f, -0.9959f, -0.9945f, 0.0492f, -0.091f, 0.0913f, 0.001f, -0.996f, -0.6106f, -0.7898f, -0.0558f, 0.0904f, 0.0007f, -0.9961f, 0.1355f, 0.9906f, 0.0124f, 0.0921f, -0.0003f, -0.9959f, -0.9945f, 0.0492f, -0.091f, 0.0913f, 0.001f, -0.996f, -0.6106f, -0.7898f, -0.0558f, 0.0904f, 0.0007f, -0.9961f, 0.1355f, 0.9906f, 0.0124f, 0.0921f, -0.0003f, -0.9959f, -0.9945f, 0.0492f, -0.091f, 0.0913f, 0.001f, -0.996f, -0.6106f, -0.7898f, -0.0558f, 0.0904f, 0.0007f, -0.9961f },
    };
    private Dictionary<string, float[]> signShapes = new(BuiltInSignShapes);

    internal int mySign;                                   // (0: none; 1..8 - SignKeys[n - 1])
    private readonly Dictionary<nint, float> signWeight = new();
    private readonly Dictionary<nint, float[]> signShown = new();      // (the fingers as drawn - eased toward the sign's)
    private readonly Dictionary<nint, int> signLastOf = new();         // (the sign drawn - held while it eases out)
    private readonly Dictionary<nint, SignPlace> signPlaceShown = new(); // (where it's held as drawn - eased)
    private readonly Dictionary<nint, int> signPlaceOf = new();

    private void ForgetSign(nint who) {
        signWeight.Remove(who); signShown.Remove(who); signLastOf.Remove(who); signPlaceShown.Remove(who); signPlaceOf.Remove(who);
    }

    internal static SignPlace SignDefault(int sign) => sign switch {
        1 => new SignPlace { Dist = 0.04f, Side = 0.219f, Up = -0.04f, Turn = -75f },                            // heart
        2 => new SignPlace { Dist = 0.046f, Side = 0.219f, Up = -0.04f },                                        // horns
        3 => new SignPlace { Dist = 0.046f, Side = 0.219f, Up = -0.04f },                                        // peace
        4 => new SignPlace { Dist = 0.046f, Side = 0.219f, Up = -0.04f, Turn = -51f, Tilt = -13f },              // ok
        5 => new SignPlace { Dist = 0.145f, Side = 0.086f, Up = -0.04f, Turn = -75f, Tilt = -50f, UpperTwist = -5f, ForeTwist = -123f },   // middle
        6 => new SignPlace { Dist = 0.023f, Side = 0.272f, Up = -0.04f },                                        // l
        7 => new SignPlace { Dist = 0.023f, Side = 0.206f, Up = -0.04f },                                        // crossed
        FlexSign => new SignPlace { Dist = 0.036f, Side = 0.64f, Up = 0.87f, Turn = 71f, Tilt = -6f, Bulge = 0.2f, UpperTwist = -42f, ForeTwist = -39f },
        _ => new SignPlace { Dist = 0.046f, Side = 0.219f, Up = -0.04f },
    };

    /// <summary>A sign you can make: the heart's only for the dev for now (it's being remade).</summary>
    internal bool SignOffered(int sign) => sign != 1 || IsDev();

    internal SignPlace MySignPlace(int sign) {
        if(sign < 1 || sign > SignKeys.Length) return SignDefault(1);
        if(!config.SignPlaces.TryGetValue(SignKeys[sign - 1], out var place)) config.SignPlaces[SignKeys[sign - 1]] = place = SignDefault(sign);
        return place;
    }

    /// <summary>The side the signs are made with: the hand not holding the phone.</summary>
    private int SignSideOf(nint actor) => 1 - PhoneSideOf(actor);

    /// <summary>Added to your state: the sign you're making and where it's held.</summary>
    private string SignState() {
        if(mySign == 0 || !phoneUp) return string.Empty;
        var p = MySignPlace(mySign);
        var d = SignDefault(mySign);
        static bool Same(float a, float b) => MathF.Abs(a - b) < 1e-4f;
        // (where it's held only if not as it comes - pairs have the defaults themselves)
        if(Same(p.Dist, d.Dist) && Same(p.Side, d.Side) && Same(p.Up, d.Up) && Same(p.Turn, d.Turn) && Same(p.Tilt, d.Tilt) && Same(p.Bulge, d.Bulge)
           && Same(p.UpperTwist, d.UpperTwist) && Same(p.ForeTwist, d.ForeTwist))
            return FormattableString.Invariant($",\"sg\":[{mySign}]");
        return FormattableString.Invariant($",\"sg\":[{mySign},{p.Dist:0.###},{p.Side:0.###},{p.Up:0.###},{p.Turn:0.#},{p.Tilt:0.#},{p.Bulge:0.###},{p.UpperTwist:0.#},{p.ForeTwist:0.#}]");
    }

    private static void ReceiveSign(RemotePlayer remote, System.Text.Json.JsonElement d) {
        remote.Sign = 0;
        if(!d.TryGetProperty("sg", out var a) || a.ValueKind != System.Text.Json.JsonValueKind.Array || a.GetArrayLength() < 1) return;
        var full = a.GetArrayLength() >= 7;
        float V(int i, float lo, float hi, float fallback) => (i == 0 || full) && a[i].TryGetSingle(out var v) && float.IsFinite(v) ? Math.Clamp(v, lo, hi) : fallback;
        var sign = (int)V(0, 0, SignKeys.Length, 0);
        if(sign < 1) return;
        var def = SignDefault(sign);
        remote.SignHeld = new SignPlace {
            Dist = V(1, -0.5f, 1.5f, def.Dist), Side = V(2, -1f, 1.5f, def.Side), Up = V(3, -1f, 1.5f, def.Up),
            Turn = V(4, -360f, 360f, def.Turn), Tilt = V(5, -180f, 180f, def.Tilt), Bulge = V(6, 0f, 1f, def.Bulge),
            UpperTwist = a.GetArrayLength() > 7 ? V(7, -180f, 180f, def.UpperTwist) : def.UpperTwist,
            ForeTwist = a.GetArrayLength() > 8 ? V(8, -180f, 180f, def.ForeTwist) : def.ForeTwist,
        };
        remote.Sign = sign;
    }

    /// <summary>Every frame (before the phones): the signs being made - yours and pairs'.</summary>
    private unsafe void ApplySigns() {
        var wanted = new List<(nint Who, int Sign, SignPlace Place)>();
        if(mySign != 0 && !SignOffered(mySign)) mySign = 0;
        if(SelfActor() is { } self && phoneUp && mySign != 0) wanted.Add((self.Address, mySign, MySignPlace(mySign)));
        foreach(var remote in remotes.Values)
            if(remote.Owner != 0 && remote.PhoneUp && remote.Sign != 0 && remote.SignHeld != null && ObjectAlive(remote.Owner))
                wanted.Add((remote.Owner, remote.Sign, remote.SignHeld));
        foreach(var (who, _, _) in wanted) if(!signWeight.ContainsKey(who)) signWeight[who] = 0;
        var dt = Math.Clamp(lastDt, 0, 0.1f);
        var recorded = new List<nint>();
        foreach(var who in new List<nint>(signWeight.Keys)) {
            if(!ObjectAlive(who)) { ForgetSign(who); continue; }
            var item = wanted.Find(w => w.Who == who);
            var target = item.Who != 0 ? item.Sign : 0;
            // (the sign drawn: another one's eased into - the fingers and where it's held; to / from the flex (the arm
            // somewhere else altogether) it's eased out first, then the new one in)
            var last = signLastOf.TryGetValue(who, out var l) ? l : 0;
            if(last == 0) last = target;
            var fading = target == 0 || last != target && (last == FlexSign || target == FlexSign);
            var w = Math.Clamp(signWeight[who] + (fading ? -dt : dt) / 0.25f, 0, 1);
            signWeight[who] = w;
            if(target != 0 && last != target && (!fading || w <= 0)) last = target;
            if(last == 0) { ForgetSign(who); continue; }
            signLastOf[who] = last;
            var key = SignKeys[last - 1];
            if(!signShapes.TryGetValue(key, out var shape)) shape = BuiltInSignShapes[key];
            var k = 1 - MathF.Exp(-dt * 12);
            if(!signShown.TryGetValue(who, out var shown) || shown.Length != shape.Length) signShown[who] = shown = (float[])shape.Clone();
            else for(var i = 0; i < shown.Length; i++) shown[i] += (shape[i] - shown[i]) * k;
            var placeTo = last == target ? item.Place : SignDefault(last);
            if(!signPlaceShown.TryGetValue(who, out var place) || (signPlaceOf.TryGetValue(who, out var placeSign) && (placeSign == FlexSign) != (last == FlexSign)))
                signPlaceShown[who] = place = placeTo.Copy();
            else place.EaseTo(placeTo, k);
            signPlaceOf[who] = last;
            var done = w <= 0 && fading && target == 0;
            PoseSign(who, last, place, shown, SmoothStep(w), done);
            if(done) { ForgetSign(who); continue; }
            recorded.Add(who);
        }
        if(recorded.Count > 0) {
            var all = new List<nint>(deltaActors);
            foreach(var who in recorded) { RecordPre(who); if(!all.Contains(who)) all.Add(who); }
            deltaActors = all.ToArray();
        }
    }

    /// <summary>One sign on one character: the arm up, the hand turned toward the camera, the fingers as the sign has them.</summary>
    private unsafe void PoseSign(nint actor, int sign, SignPlace place, float[] shape, float weight, bool done) {
        var pose = Pose(actor, out _);
        if(pose == null || pose->ModelInSync == 0 || !Root(actor, out _, out _, out _)) return;
        var body = HandBody(actor);
        var side = SignSideOf(actor);
        var s = SideName[side];
        int upper = BoneIndex(body, pose, $"j_ude_a_{s}"), fore = BoneIndex(body, pose, $"j_ude_b_{s}"), hand = BoneIndex(body, pose, $"j_te_{s}");
        int chestIndex = BoneIndex(body, pose, "j_sebo_c"), headIndex = BoneIndex(body, pose, "j_kao");
        if(upper < 0 || fore < 0 || hand < 0 || headIndex < 0) return;
        var touched = new HashSet<int>();
        var starts = new Dictionary<int, hkQsTransformf>();
        foreach(var index in Subtree(body, pose, upper)) {
            var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) continue;
            var start = StartAfterHands(body, actor, index, *bone);
            *bone = start;
            starts[index] = start;
        }
        if(done) {
            foreach(var index in starts.Keys) if(!HandsPosed(actor, index)) body.Last.Remove(index);
            return;
        }
        // (the arm and hand from the skeleton's own rest, off the shoulder as animated - not the animation's twists)
        ResetToReference(body, pose, upper, touched);
        if(!Read(pose, headIndex, out var head, out _) || !Read(pose, upper, out var shoulder, out _)
           || !Read(pose, fore, out var elbow, out _) || !Read(pose, hand, out var wrist, out _)) return;
        // (the body's way round: the chest's, as animated)
        var heading = Quaternion.Identity;
        if(chestIndex >= 0 && Read(pose, chestIndex, out _, out var chestTurn))
            heading = Quaternion.Normalize(chestTurn * Quaternion.Inverse(RestTurn(pose, chestIndex)));
        Vector3 Body(Vector3 v) => Vector3.Transform(v, heading);
        var outward = side == 0 ? 1f : -1f;   // (model +X: the character's left)
        var upperLength = Vector3.Distance(shoulder, elbow);
        var foreLength = Vector3.Distance(elbow, wrist);
        var handLength = PalmNormal(body, pose, side, out _, out var fingersNow, out _) ? fingersNow.Length() : 0.08f;
        Vector3 spot, fingersWay, palmWay, pole;
        if(sign == FlexSign) {
            // the flex: the upper arm out to the side, the forearm straight up, the fist by the head - the palm toward it
            spot = shoulder + Body(new Vector3(outward * place.Side * upperLength, place.Up * foreLength, place.Dist));
            fingersWay = SafeNormal(Body(Vector3.Transform(Vector3.UnitY, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -outward * place.Tilt * MathF.PI / 180))), Vector3.UnitY);
            palmWay = SafeNormal(Body(new Vector3(-outward, 0, -0.35f)), -Vector3.UnitX * outward);
            palmWay = Vector3.Transform(palmWay, Quaternion.CreateFromAxisAngle(fingersWay, outward * place.Turn * MathF.PI / 180));   // (mirrored in the right hand)
            pole = Body(new Vector3(outward * 1.5f, -1.5f, -0.4f));
        } else {
            // a sign: between your face and the phone (its camera) - out toward it, to the hand's side, the palm toward it
            var camAt = head + Body(SignCameraOffset(actor));
            var toCam = SafeNormal(camAt - head, Body(Vector3.UnitZ));
            var bodyUp = Body(Vector3.UnitY);
            var upWay = SafeNormal(bodyUp - toCam * Vector3.Dot(bodyUp, toCam), bodyUp);                // (up, square to the camera's line)
            var across = SafeNormal(Vector3.Cross(upWay, toCam), Body(Vector3.UnitX));
            if(Vector3.Dot(across, Body(Vector3.UnitX)) * outward < 0) across = -across;                // (toward the sign hand's side)
            var palmAt = head + toCam * place.Dist + across * place.Side + upWay * place.Up;
            // the palm toward the camera, the fingers up - tipped to the side as set, turned round the fingers as set
            fingersWay = Vector3.Transform(upWay, Quaternion.CreateFromAxisAngle(toCam, -outward * place.Tilt * MathF.PI / 180));
            palmWay = SafeNormal(camAt - palmAt, toCam);
            palmWay = SafeNormal(palmWay - fingersWay * Vector3.Dot(palmWay, fingersWay), toCam);
            palmWay = Vector3.Transform(palmWay, Quaternion.CreateFromAxisAngle(fingersWay, outward * place.Turn * MathF.PI / 180));
            spot = palmAt;
            pole = Body(new Vector3(outward * 1.2f, -2f, -0.6f));
        }
        // the wrist where the palm's middle lands on the spot, the arm reaching it, then the hand turned
        var wristGoes = spot - fingersWay * handLength * 0.6f;
        ReachArm(body, pose, upper, fore, hand, wristGoes, pole, touched);
        if(PalmNormal(body, pose, side, out var palm, out var fingers, out _) && Read(pose, hand, out var wristNow, out _))
            RotateSubtree(body, pose, hand, wristNow, TurnFrame(fingers, palm, fingersWay, palmWay), touched);
        PoseSignFingers(body, pose, side, shape, touched);
        // the upper arm twisted round its own length as set - that bone alone (its skin): nothing below it moves. The
        // forearm's twist carries the hand round with it (fingers too) - the wrist stays where it is
        TwistBoneAlone(pose, upper, fore, place.UpperTwist * outward, touched);
        if(place.ForeTwist != 0 && Read(pose, fore, out var foreAt, out _) && Read(pose, hand, out var wristAt, out _) && (wristAt - foreAt).LengthSquared() > 1e-8f)
            RotateSubtree(body, pose, fore, foreAt, Degrees(Vector3.Normalize(wristAt - foreAt), Math.Clamp(place.ForeTwist, -180, 180) * outward), touched);
        // the flex: the bicep bulging (the upper arm's own bone grown round, not along - the elbow stays)
        if(sign == FlexSign && place.Bulge > 0) BulgeBone(pose, upper, fore, Math.Clamp(place.Bulge, 0, 1), touched);
        foreach(var (index, start) in starts) {
            var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null || weight >= 0.999f || !touched.Contains(index)) continue;
            *bone = Blend(start, *bone, weight);
        }
        if(config.CancelArmChanges && BodyFor(actor).LocalDelta != null && CancelAfterUs(BodyFor(actor), body, pose, upper, hand, out _, fingers: false))
            foreach(var index in Subtree(body, pose, upper)) touched.Add(index);
        foreach(var (index, start) in starts) {
            var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
            if(bone == null) continue;
            RememberAfterHands(body, actor, index, start, *bone, touched.Contains(index));
        }
        // (the phone, later this frame, carries on from the sign's arm - not putting it back as the game had it)
        if(!handsPosedNow.TryGetValue(actor, out var posedNow)) handsPosedNow[actor] = posedNow = new HashSet<int>();
        posedNow.UnionWith(touched);
    }

    /// <summary>Where the camera the sign's shown to is, from the head (the body's frame): the phone - yours as it is
    /// held, a pair's as sent. No phone: straight out in front.</summary>
    private Vector3 SignCameraOffset(nint actor) {
        if(SelfActor() is { } me && me.Address == actor) {
            if(!phoneUp) return new Vector3(0, 0, 0.6f);
            return phoneCam == 0 && myArmKnown && float.IsFinite(myLiveOffset.X) ? myLiveOffset : phoneOffset;
        }
        return RemoteFor(actor) is { PhoneUp: true } r && float.IsFinite(r.PhoneOffsetShown.X) ? r.PhoneOffsetShown : new Vector3(0, 0, 0.6f);
    }

    /// <summary>Each finger joint turned so it points (and rolls) the way the sign has it, in the hand's frame now.</summary>
    private unsafe void PoseSignFingers(Body body, hkaPose* pose, int side, float[] shape, HashSet<int> touched) {
        if(shape.Length < SignJoints.Length * 6 || !HandFrame(body, pose, side, out var f, out var n, out var sAxis)) return;
        var s = SideName[side];
        var mirror = side == 0 ? -1f : 1f;   // (the shapes are a right hand's)
        Vector3 InHand(float x, float y, float z) => SafeNormal(f * x + n * y + sAxis * z * mirror, f);
        // (the hand at rest: across the knuckles - each joint's roll is kept against it)
        int wristI = BoneIndex(body, pose, $"j_te_{s}"), indexI = BoneIndex(body, pose, $"j_hito_a_{s}"), littleI = BoneIndex(body, pose, $"j_ko_a_{s}");
        if(wristI < 0 || indexI < 0 || littleI < 0) return;
        var restAcross = RestTransform(pose, indexI).At - RestTransform(pose, littleI).At;
        for(var j = 0; j < SignJoints.Length; j++) {
            var name = SignJoints[j];
            var index = BoneIndex(body, pose, $"{name}_{s}");
            if(index < 0 || !Read(pose, index, out var at, out var turnNow)) continue;
            var rest = RestTransform(pose, index);
            var delta = Quaternion.Normalize(turnNow * Quaternion.Inverse(rest.Turn));
            // (its way: to the next joint - the last of a finger: on along the line it had at rest from the one before)
            var nextName = j + 1 < SignJoints.Length && SameFinger(name, SignJoints[j + 1]) ? SignJoints[j + 1] : null;
            Vector3 dirNow, restDir;
            var nextIndex = nextName != null ? BoneIndex(body, pose, $"{nextName}_{s}") : -1;
            if(nextIndex >= 0 && Read(pose, nextIndex, out var nextAt, out _)) {
                dirNow = nextAt - at;
                restDir = RestTransform(pose, nextIndex).At - rest.At;
            } else {
                var prevIndex = j > 0 && SameFinger(name, SignJoints[j - 1]) ? BoneIndex(body, pose, $"{SignJoints[j - 1]}_{s}") : -1;
                if(prevIndex < 0) continue;
                restDir = rest.At - RestTransform(pose, prevIndex).At;
                dirNow = Vector3.Transform(restDir, delta);
            }
            if(dirNow.LengthSquared() < 1e-12f || restDir.LengthSquared() < 1e-12f) continue;
            var restSide = restAcross - Vector3.Normalize(restDir) * Vector3.Dot(restAcross, Vector3.Normalize(restDir));
            var sideNow = Vector3.Transform(restSide, delta);
            var o = j * 6;
            var wantDir = InHand(shape[o], shape[o + 1], shape[o + 2]);
            var wantSide = InHand(shape[o + 3], shape[o + 4], shape[o + 5]);
            // (the way exact, the roll as near as it goes)
            RotateSubtree(body, pose, index, at, TurnFrame(sideNow, dirNow, wantSide, wantDir), touched);
        }
    }

    private static bool SameFinger(string a, string b) => a[(a.IndexOf('_') + 1)..a.LastIndexOf('_')] == b[(b.IndexOf('_') + 1)..b.LastIndexOf('_')];

    /// <summary>A bone twisted round its own length (toward <paramref name="next"/>) - only it, its skin: what hangs
    /// off it stays exactly where it is.</summary>
    private static unsafe void TwistBoneAlone(hkaPose* pose, int index, int next, float degrees, HashSet<int> touched) {
        if(degrees == 0 || !Read(pose, index, out var from, out _) || !Read(pose, next, out var to, out _)) return;
        var length = to - from;
        if(length.LengthSquared() < 1e-8f) return;
        var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
        if(bone == null) return;
        var twist = Degrees(Vector3.Normalize(length), Math.Clamp(degrees, -180, 180));
        var rotation = Quaternion.Normalize(twist * new Quaternion(bone->Rotation.X, bone->Rotation.Y, bone->Rotation.Z, bone->Rotation.W));
        bone->Rotation.X = rotation.X; bone->Rotation.Y = rotation.Y; bone->Rotation.Z = rotation.Z; bone->Rotation.W = rotation.W;
        touched.Add(index);
    }

    /// <summary>A bone grown round (its two short ways) - only it, its skin: what hangs off it stays put.</summary>
    private static unsafe void BulgeBone(hkaPose* pose, int index, int next, float amount, HashSet<int> touched) {
        if(!Read(pose, index, out var from, out var turn) || !Read(pose, next, out var to, out _)) return;
        var length = SafeNormal(to - from, Vector3.UnitX);
        var bone = BoneAt(pose, index, hkaPose.PropagateOrNot.DontPropagate);
        if(bone == null) return;
        // (which of its own ways runs along it)
        float ax = MathF.Abs(Vector3.Dot(Vector3.Transform(Vector3.UnitX, turn), length));
        float ay = MathF.Abs(Vector3.Dot(Vector3.Transform(Vector3.UnitY, turn), length));
        float az = MathF.Abs(Vector3.Dot(Vector3.Transform(Vector3.UnitZ, turn), length));
        var round = 1 + amount;
        var along = 1 + amount * 0.1f;
        bone->Scale.X *= ax >= ay && ax >= az ? along : round;
        bone->Scale.Y *= ay > ax && ay >= az ? along : round;
        bone->Scale.Z *= az > ax && az > ay ? along : round;
        touched.Add(index);
    }

    /// <summary>Signs from a Blender export (the Hand Signs add-on's JSON) - only on your screen till they're built in.</summary>
    internal string LoadSignShapes(string path) {
        try {
            using var doc = System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllText(path));
            if(!doc.RootElement.TryGetProperty("signs", out var signs)) return "No \"signs\" in it.";
            var got = new Dictionary<string, float[]>(BuiltInSignShapes);
            var count = 0;
            foreach(var sign in signs.EnumerateObject()) {
                if(Array.IndexOf(SignKeys, sign.Name) < 0) continue;
                var values = new float[SignJoints.Length * 6];
                var ok = true;
                for(var j = 0; j < SignJoints.Length && ok; j++) {
                    if(!sign.Value.TryGetProperty(SignJoints[j], out var v) || v.GetArrayLength() != 6) { ok = false; break; }
                    for(var i = 0; i < 6; i++) values[j * 6 + i] = v[i].TryGetSingle(out var x) && float.IsFinite(x) ? x : 0;
                }
                if(ok) { got[sign.Name] = values; count++; }
            }
            signShapes = got;
            return $"{count} sign(s) loaded.";
        } catch(Exception e) {
            return "Couldn't read it: " + e.Message;
        }
    }

    internal void BuiltInSigns() => signShapes = new Dictionary<string, float[]>(BuiltInSignShapes);

    /// <summary>The signs' bar: above the phone's.</summary>
    private void DrawSignBar(Vector2 phoneBarAt, float width) {
        var scale = ImGuiHelpers.GlobalScale;
        var height = 34 * scale;
        var at = new Vector2(phoneBarAt.X, phoneBarAt.Y - height - 6 * scale);
        DrawExpressionBar(at, width);
        DrawTorchButton(at, width, Faces().Count > 0 ? MathF.Min(width, 320 * scale) : 0);
        ImGui.SetNextWindowPos(at, ImGuiCond.Always);
        ImGui.SetNextWindowSize(new Vector2(width, height), ImGuiCond.Always);
        ImGui.SetNextWindowBgAlpha(0.35f);
        var flags = ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing |
                    ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoNav;
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, 17 * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 11 * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(8 * scale, 5 * scale));
        if(ImGui.Begin("##slappysigns", flags)) {
            var spacing = ImGui.GetStyle().ItemSpacing.X;
            var shownCount = 0;
            for(var i = 0; i < SignKeys.Length; i++) if(SignOffered(i + 1)) shownCount++;
            var each = (ImGui.GetContentRegionAvail().X - spacing * (shownCount - 1)) / shownCount;
            var size = new Vector2(each, ImGui.GetContentRegionAvail().Y);
            var case4 = new Vector4(config.PhoneCaseColor ?? new Vector3(1f, 0.74545455f, 0.9884299f), 1);
            var first = true;
            for(var i = 0; i < SignKeys.Length; i++) {
                if(!SignOffered(i + 1)) continue;
                if(!first) ImGui.SameLine();
                first = false;
                var on = mySign == i + 1;
                if(on) ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(case4.X * 0.8f, case4.Y * 0.8f, case4.Z * 0.8f, 1));
                if(ImGui.Button(SignLabels[i] + "##sign" + i, size)) mySign = on ? 0 : i + 1;
                if(on) ImGui.PopStyleColor();
                if(ImGui.IsItemHovered()) ImGui.SetTooltip(on ? "Click again to drop it." : $"Make the sign with your {(config.PhoneRightHand ? "left" : "right")} hand.");
            }
        }
        ImGui.End();
        ImGui.PopStyleVar(3);
    }
}

/// <summary>Where a sign's held (the flex: Side - out along the upper arm, Up - up along the forearm, Dist - forward).</summary>
public sealed class SignPlace {
    public float Dist, Side, Up, Turn, Tilt, Bulge;
    public float UpperTwist, ForeTwist;   // (the upper arm twisted round its length alone; the forearm's carries the hand)
    public SignPlace Copy() => (SignPlace)MemberwiseClone();
    public void EaseTo(SignPlace to, float k) {
        Dist += (to.Dist - Dist) * k; Side += (to.Side - Side) * k; Up += (to.Up - Up) * k;
        Turn += (to.Turn - Turn) * k; Tilt += (to.Tilt - Tilt) * k; Bulge += (to.Bulge - Bulge) * k;
        UpperTwist += (to.UpperTwist - UpperTwist) * k; ForeTwist += (to.ForeTwist - ForeTwist) * k;
    }
}
