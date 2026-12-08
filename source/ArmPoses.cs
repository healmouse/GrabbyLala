using System;
using System.Numerics;

namespace GrabbySlappy;

// Where the elbow goes, from example poses (two characters, posed in Blender): hugs face to face
// and from behind - round the upper back, round the waist, low on the waist, hands on the breasts / the butt - and
// reaching across yourself to the other side (breast, waist, cheek). Each: the way from the shoulder to the wrist and the
// elbow's way round that line (model space: X your left, Y up, Z forward; the left arm - the right one mirrored).
// The nearest examples to where the hand is going give the elbow - round the other body, not through it; then the
// arm's kept out of both bodies (SkinTrack.cs: ClearPole).
public sealed partial class Plugin {
    private sealed record ArmExample(string Name, bool Self, Vector3 Reach, Vector3 Pole);

    private static readonly ArmExample[] ArmExamples = {
        new("from behind, hands on the breasts", false, new(0.038f, -0.261f, 0.755f), new(0.821f, -0.525f, -0.224f)),
        new("hug from behind, round the waist", false, new(-0.032f, -0.571f, 0.667f), new(0.635f, -0.601f, -0.485f)),
        new("from behind, hands low on the waist", false, new(0.034f, -0.735f, 0.641f), new(0.630f, -0.494f, -0.600f)),
        new("face to face, hands on the butt", false, new(-0.010f, -0.728f, 0.655f), new(0.787f, -0.419f, -0.454f)),
        new("face to face, hands on the butt", false, new(-0.033f, -0.696f, 0.639f), new(0.747f, -0.468f, -0.472f)),
        new("hug face to face, round the upper back", false, new(-0.046f, -0.176f, 0.751f), new(0.764f, -0.637f, -0.102f)),
        new("hug face to face, round the upper back", false, new(-0.027f, -0.084f, 0.765f), new(0.826f, -0.563f, -0.033f)),
        new("hug face to face, round the waist", false, new(-0.046f, -0.556f, 0.645f), new(0.587f, -0.634f, -0.505f)),
        new("hug face to face, round the waist", false, new(-0.027f, -0.577f, 0.637f), new(0.594f, -0.609f, -0.526f)),
        new("yourself, each hand on the other breast", true, new(-0.306f, -0.286f, 0.453f), new(0.865f, -0.338f, 0.371f)),
        new("yourself, each hand on the other cheek", true, new(-0.342f, -0.768f, -0.253f), new(0.584f, 0.008f, -0.812f)),
        new("yourself, each hand on the other side of the waist", true, new(-0.380f, -0.559f, 0.257f), new(0.835f, -0.388f, 0.390f)),
        // (posed in Blender with the same two characters, kept out of both bodies, elbows down where they can be:
        // side by side, hands on shoulders / cheek / breasts face to face, and hugs with one taller than the other)
        new("from behind, hands on the shoulders", false, new(-0.010f, 0.110f, 0.655f), new(0.866f, -0.491f, 0.096f)),
        new("hug from behind, a shorter one's waist", false, new(-0.047f, -0.759f, 0.649f), new(0.765f, -0.445f, -0.465f)),
        new("hug from behind, a taller one's waist", false, new(-0.019f, -0.100f, 0.995f), new(0.766f, -0.641f, -0.050f)),
        new("face to face, hands on the breasts", false, new(-0.098f, -0.404f, 0.546f), new(0.495f, -0.739f, -0.458f)),
        new("face to face, a hand on the cheek", false, new(-0.170f, 0.220f, 0.822f), new(0.170f, -0.942f, 0.288f)),
        new("hug face to face, a taller one's waist", false, new(-0.028f, -0.070f, 0.916f), new(0.866f, -0.501f, -0.012f)),
        new("face to face, hands on the shoulders", false, new(-0.013f, 0.053f, 0.998f), new(0.766f, -0.641f, 0.044f)),
        new("yourself, a hand on the other shoulder", true, new(-0.515f, 0.058f, 0.142f), new(0.247f, -0.149f, 0.957f)),
        new("side by side, an arm round the shoulders", false, new(0.917f, 0.130f, -0.116f), new(-0.120f, -0.038f, -0.992f)),
        new("side by side, an arm round the waist", false, new(0.879f, -0.457f, -0.027f), new(-0.231f, -0.392f, -0.890f)),
    };

    // More of them, worked out (a solver over both bodies: wrist, forearm twist, elbow and shoulder kept comfortable,
    // the arm out of both bodies) - only for reaches none of the posed ones above is near (26 degrees or more away),
    // one per direction, standing. The posed ones stay what's used wherever they are.
    private static readonly ArmExample[] ArmExamplesSolved = {
        new("breast from the side", false, new(0.304f, -0.294f, 0.468f), new(0.086f, -0.817f, -0.570f)),
        new("from above (they kneel), cheek from in front", false, new(0.439f, -0.119f, 0.301f), new(-0.179f, -0.976f, -0.123f)),
        new("head top from behind", false, new(-0.273f, -0.211f, 0.306f), new(0.775f, -0.547f, 0.315f)),
        new("head top from the side at an angle", false, new(0.227f, 0.473f, 0.395f), new(0.906f, -0.423f, -0.015f)),
        new("hip from behind at an angle", false, new(0.434f, -0.708f, 0.102f), new(-0.514f, -0.423f, -0.746f)),
        new("hug face to face, round the waist (small of back)", false, new(0.311f, 0.102f, 0.655f), new(0.888f, 0.129f, -0.441f)),
        new("kneeling (kneel), hip from in front", false, new(0.522f, -0.673f, 0.391f), new(-0.191f, -0.600f, -0.777f)),
        new("kneeling (kneel), tail from behind", false, new(-0.672f, -0.525f, -0.143f), new(0.208f, -0.000f, -0.978f)),
        new("side by side, arm round the waist (forearm)", false, new(-0.505f, 0.400f, 0.434f), new(0.592f, -0.119f, 0.797f)),
        new("side by side, arm round the waist (forearm)", false, new(-0.654f, -0.328f, 0.292f), new(0.492f, -0.235f, 0.839f)),
        new("tail base from behind at an angle", false, new(0.126f, -0.866f, 0.163f), new(-0.362f, -0.224f, -0.905f)),
        new("underboob from in front at an angle", false, new(0.477f, 0.431f, 0.567f), new(0.723f, -0.686f, -0.087f)),
        new("upper back from the side", false, new(0.059f, 0.588f, 0.582f), new(0.669f, -0.556f, 0.494f)),
        new("yourself, hip, both hands (hip)", true, new(0.044f, -0.681f, -0.001f), new(-0.622f, -0.040f, -0.782f)),
        new("yourself, underboob", true, new(0.030f, -0.358f, 0.348f), new(0.446f, -0.605f, -0.659f)),
    };

    private static readonly ArmExample[] ArmExamplesAll = System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Concat(ArmExamples, ArmExamplesSolved));
    /// <summary>The worked-out examples used too (the settings' "More elbow examples") - off: only the posed ones.</summary>
    internal static bool MoreArmExamples = true;

    /// <summary>The elbow's way (round the shoulder-to-wrist line, model space) the examples give for a reach this way
    /// (<paramref name="reach"/>: shoulder to wrist) - the nearest few, blended; and how sure (0: no example near).
    /// <paramref name="self"/>: on yourself (else someone else).</summary>
    private static Vector3 ArmExamplePole(Vector3 reach, int side, bool self, out float sure) {
        sure = 0;
        if(reach.LengthSquared() < 1e-8f) return Vector3.Zero;
        var examples = MoreArmExamples ? ArmExamplesAll : ArmExamples;
        var mirror = side == 0 ? new Vector3(1, 1, 1) : new Vector3(-1, 1, 1);
        var way = Vector3.Normalize(reach * mirror);
        // (the three nearest by angle)
        Span<float> near = stackalloc float[3];
        Span<int> which = stackalloc int[3];
        for(var k = 0; k < 3; k++) { near[k] = -2; which[k] = -1; }
        for(var i = 0; i < examples.Length; i++) {
            if(examples[i].Self != self) continue;
            var c = Vector3.Dot(way, Vector3.Normalize(examples[i].Reach));
            for(var k = 0; k < 3; k++) {
                if(c <= near[k]) continue;
                for(var m = 2; m > k; m--) { near[m] = near[m - 1]; which[m] = which[m - 1]; }
                near[k] = c; which[k] = i;
                break;
            }
        }
        if(which[0] < 0) return Vector3.Zero;
        var pole = Vector3.Zero;
        for(var k = 0; k < 3; k++) {
            if(which[k] < 0) continue;
            var w = MathF.Pow(MathF.Max(1e-3f, near[k] - 0.5f), 4);
            pole += examples[which[k]].Pole * w;
        }
        if(pole.LengthSquared() < 1e-8f) return Vector3.Zero;
        // (sure when one's within about 20 degrees; none past about 40)
        sure = Math.Clamp((near[0] - 0.75f) / 0.2f, 0, 1);
        return Vector3.Normalize(pole) * mirror;
    }
}
