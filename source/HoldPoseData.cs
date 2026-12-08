using System;
using System.Collections.Generic;
using System.Numerics;

namespace GrabbySlappy;

// More ways of holding hands, switched between with /slappy cpose while a hand is held. Each is two solved example
// poses - the two the same size, and one 1.3x the other - kept the way HandMeet keeps its own: in the pair's frame
// (X: the smaller one's holding shoulder to the other's, Y: up, Z: back), lengths in arm lengths, every finger joint
// against its hand. In between the two sizes: blended. A = the smaller one (the lead), B = the other.
// On the body (arms round each other): each hand lies on the other one's body instead - a spot kept against one of
// their joints, in their own axes, in their arm lengths.
public sealed partial class Plugin {
    private sealed class HoldHand {
        public int ASide, BSide;                       // which hand of each it was solved for (0 left, 1 right)
        public float Along, BelowA, BelowB, Forward;   // the meeting spot: how far along between the shoulders, how far below each (its own arms), how far forward
        public string AOnJoint = string.Empty, BOnJoint = string.Empty;   // on the body: the other one's joint each hand lies by (APalm / BPalm: from it)
        public Vector3 APalm, AFace, AFingers, BPalm, BFace, BFingers;
        public Quaternion[] AJoints = Array.Empty<Quaternion>(), BJoints = Array.Empty<Quaternion>();
    }

    private sealed class HoldKind {
        public string Name = string.Empty;
        public bool OnBody;                  // each hand on the other's body, not hand in hand
        public float ApartSame, ApartTall;   // how far apart they stand for it (centre to centre, the solved sizes) - 0: as ever
        public HoldHand[] Same = Array.Empty<HoldHand>(), Tall = Array.Empty<HoldHand>();
    }

    private static readonly string[] HoldJoints = { "j_hito_a", "j_hito_b", "iv_hito_c", "j_naka_a", "j_naka_b", "iv_naka_c", "j_kusu_a", "j_kusu_b", "iv_kusu_c", "j_ko_a", "j_ko_b", "iv_ko_c", "j_oya_a", "j_oya_b" };

    // (-1: the plain one, as it's always been - HandMeet / FaceMeet)
    private static readonly int[] SideKinds = { -1, 0, 1 };
    private static readonly int[] FaceKinds = { -1 };

    private static readonly HoldKind[] HoldKinds = {
        new HoldKind { Name = "held by the fingers",
            Same = new[] {
                new HoldHand { ASide = 1, BSide = 0, Along = 0.216f, BelowA = 0.514f, BelowB = 0.527f, Forward = 0.19f,
                APalm = new(-0.0087f, -0.0692f, -0.0028f), AFace = new(-0.0587f, 0.8031f, -0.5929f), AFingers = new(0.6673f, -0.4102f, -0.6217f), BPalm = new(0.0087f, 0.0692f, 0.0028f), BFace = new(0.5262f, -0.5763f, 0.6253f), BFingers = new(-0.3542f, -0.817f, -0.4549f),
                AJoints = new Quaternion[] { new(-0.0063f, 0.0063f, 0.5384f, 0.8426f), new(-0.0113f, 0.0113f, 0.9609f, 0.2764f), new(-0.0116f, 0.0116f, 0.9881f, -0.1527f), new(-0.0064f, 0.0064f, 0.544f, 0.8391f), new(-0.0113f, 0.0113f, 0.9648f, 0.2627f), new(-0.0116f, 0.0116f, 0.9854f, -0.1697f), new(-0.0067f, 0.0067f, 0.5666f, 0.824f), new(-0.0115f, 0.0115f, 0.9785f, 0.2055f), new(-0.0114f, 0.0114f, 0.9737f, -0.2274f), new(-0.0061f, 0.0061f, 0.5177f, 0.8555f), new(-0.0103f, 0.0103f, 0.8761f, 0.482f), new(-0.0115f, 0.0115f, 0.9821f, 0.1876f), new(-0.0547f, -0.1675f, 0.0291f, 0.9839f), new(-0.0325f, -0.1279f, 0.1036f, 0.9858f) },
                BJoints = new Quaternion[] { new(0.0006f, 0.0006f, 0.0523f, 0.9986f), new(0.0006f, 0.0006f, 0.0523f, 0.9986f), new(0.0006f, 0.0006f, 0.0523f, 0.9986f), new(0.0006f, 0.0006f, 0.0523f, 0.9986f), new(0.0006f, 0.0006f, 0.0523f, 0.9986f), new(0.0001f, 0.0001f, 0.0087f, 1f), new(0.0006f, 0.0006f, 0.0523f, 0.9986f), new(0.0001f, 0.0001f, 0.0049f, 1f), new(-0.0009f, -0.0009f, -0.0742f, 0.9972f), new(0.0006f, 0.0006f, 0.0523f, 0.9986f), new(0.0006f, 0.0006f, 0.0523f, 0.9986f), new(0.0006f, 0.0006f, 0.0523f, 0.9986f), new(0.0295f, 0.2516f, -0.0497f, 0.9661f), new(0.0295f, 0.2516f, -0.0497f, 0.9661f) } } },
            Tall = new[] {
                new HoldHand { ASide = 1, BSide = 0, Along = 0.684f, BelowA = 0.475f, BelowB = 0.999f, Forward = 0.405f,
                APalm = new(0.0072f, -0.0652f, 0.0239f), AFace = new(-0.185f, 0.4864f, -0.8539f), AFingers = new(0.7926f, -0.4399f, -0.4223f), BPalm = new(-0.0072f, 0.0652f, -0.0239f), BFace = new(0.5858f, -0.1594f, 0.7946f), BFingers = new(-0.1232f, -0.9866f, -0.1071f),
                AJoints = new Quaternion[] { new(-0.0057f, 0.0057f, 0.4861f, 0.8739f), new(-0.0108f, 0.0108f, 0.9162f, 0.4003f), new(-0.0117f, 0.0117f, 0.9996f, 0.0211f), new(-0.0057f, 0.0057f, 0.4828f, 0.8757f), new(-0.0107f, 0.0107f, 0.913f, 0.4078f), new(-0.0117f, 0.0117f, 0.9994f, 0.0319f), new(-0.0054f, 0.0054f, 0.4577f, 0.8891f), new(-0.0106f, 0.0106f, 0.9015f, 0.4326f), new(-0.0117f, 0.0117f, 0.9981f, 0.0586f), new(-0.0033f, 0.0033f, 0.2797f, 0.9601f), new(-0.0103f, 0.0103f, 0.8743f, 0.4852f), new(-0.0117f, 0.0117f, 0.9974f, 0.0702f), new(-0.0819f, -0.2806f, 0.066f, 0.954f), new(-0.0819f, -0.2806f, 0.066f, 0.954f) },
                BJoints = new Quaternion[] { new(0.0006f, 0.0006f, 0.0523f, 0.9986f), new(0.0006f, 0.0006f, 0.0523f, 0.9986f), new(0.0001f, 0.0001f, 0.0087f, 1f), new(0.0006f, 0.0006f, 0.0523f, 0.9986f), new(-0.0019f, -0.0019f, -0.1653f, 0.9862f), new(-0.0043f, -0.0043f, -0.3649f, 0.931f), new(0.0006f, 0.0006f, 0.0523f, 0.9986f), new(-0.0053f, -0.0053f, -0.451f, 0.8925f), new(0.0092f, 0.0092f, 0.7844f, -0.6202f), new(0.0006f, 0.0006f, 0.0523f, 0.9986f), new(-0.0042f, -0.0042f, -0.3545f, 0.935f), new(-0.0067f, -0.0067f, -0.5739f, 0.8189f), new(-0.0547f, 0.1675f, -0.0291f, 0.9839f), new(-0.0325f, 0.1279f, -0.1036f, 0.9858f) } } } },
        new HoldKind { Name = "arms round each other", OnBody = true, ApartSame = 0.4f, ApartTall = 0.46f,
            Same = new[] {
                new HoldHand { ASide = 1, BSide = 0, AOnJoint = "j_kosi", BOnJoint = "j_ude_a_l",
                APalm = new(-0.2228f, 0.2011f, 0.012f), AFace = new(-0.9599f, 0.1593f, -0.2305f), AFingers = new(0.1564f, -0.3778f, -0.9126f), BPalm = new(-0.0108f, 0.0941f, 0.0427f), BFace = new(0.2908f, -0.8422f, 0.4539f), BFingers = new(-0.6568f, -0.5207f, -0.5454f),
                AJoints = new Quaternion[] { new(-0.0033f, 0.0033f, 0.2842f, 0.9588f), new(-0.0074f, 0.0074f, 0.6319f, 0.775f), new(-0.0093f, 0.0094f, 0.7965f, 0.6044f), new(-0.0029f, 0.0029f, 0.2489f, 0.9685f), new(-0.0067f, 0.0067f, 0.5687f, 0.8225f), new(-0.0086f, 0.0086f, 0.729f, 0.6844f), new(-0.0023f, 0.0023f, 0.1986f, 0.9801f), new(-0.0056f, 0.0056f, 0.4736f, 0.8807f), new(-0.0073f, 0.0073f, 0.6205f, 0.7841f), new(-0.0009f, 0.0009f, 0.0808f, 0.9967f), new(-0.0027f, 0.0027f, 0.2335f, 0.9723f), new(-0.0038f, 0.0038f, 0.3228f, 0.9465f), new(-0.3717f, -0.1244f, -0.0326f, 0.9194f), new(-0.2852f, 0.05f, 0.1392f, 0.947f) },
                BJoints = new Quaternion[] { new(-0.0027f, -0.0027f, -0.2343f, 0.9721f), new(-0.0063f, -0.0064f, -0.5417f, 0.8405f), new(-0.0082f, -0.0082f, -0.699f, 0.715f), new(-0.0024f, -0.0024f, -0.2051f, 0.9787f), new(-0.0057f, -0.0057f, -0.486f, 0.8739f), new(-0.0074f, -0.0074f, -0.6351f, 0.7723f), new(-0.0025f, -0.0025f, -0.217f, 0.9762f), new(-0.006f, -0.006f, -0.5089f, 0.8608f), new(-0.0078f, -0.0078f, -0.6617f, 0.7497f), new(-0.0029f, -0.0029f, -0.2462f, 0.9692f), new(-0.0066f, -0.0066f, -0.5637f, 0.8259f), new(0.0085f, 0.0085f, 0.7235f, -0.6902f), new(-0.226f, 0.2089f, -0.028f, 0.9511f), new(-0.1653f, 0.0531f, -0.2284f, 0.958f) } } },
            Tall = new[] {
                new HoldHand { ASide = 1, BSide = 0, AOnJoint = "j_kosi", BOnJoint = "j_ude_a_l",
                APalm = new(-0.0912f, 0.0298f, -0.1436f), AFace = new(-0.106f, -0.5227f, -0.8459f), AFingers = new(0.9416f, 0.2206f, -0.2543f), BPalm = new(-0.0084f, 0.1015f, 0.0467f), BFace = new(0.2872f, -0.8422f, 0.4562f), BFingers = new(-0.2144f, -0.5207f, -0.8264f),
                AJoints = new Quaternion[] { new(-0.0003f, 0.0003f, 0.0236f, 0.9997f), new(-0.0013f, 0.0013f, 0.1117f, 0.9937f), new(-0.0019f, 0.0019f, 0.1642f, 0.9864f), new(-0.0025f, 0.0025f, 0.2139f, 0.9768f), new(-0.006f, 0.006f, 0.5146f, 0.8574f), new(-0.0079f, 0.0079f, 0.671f, 0.7413f), new(-0.0025f, 0.0025f, 0.2133f, 0.977f), new(-0.0059f, 0.0059f, 0.5019f, 0.8649f), new(-0.0077f, 0.0077f, 0.6536f, 0.7568f), new(-0.0022f, 0.0022f, 0.1867f, 0.9824f), new(-0.0053f, 0.0053f, 0.4502f, 0.8929f), new(-0.007f, 0.007f, 0.5928f, 0.8053f), new(-0.4671f, -0.2291f, -0.0443f, 0.8529f), new(-0.4671f, -0.2291f, -0.0443f, 0.8529f) },
                BJoints = new Quaternion[] { new(-0.0022f, -0.0022f, -0.1857f, 0.9826f), new(-0.0053f, -0.0053f, -0.4484f, 0.8938f), new(-0.0069f, -0.0069f, -0.5906f, 0.8069f), new(-0.0034f, -0.0034f, -0.286f, 0.9582f), new(-0.0074f, -0.0074f, -0.6351f, 0.7724f), new(0.0094f, 0.0094f, 0.7998f, -0.6002f), new(-0.0033f, -0.0033f, -0.2797f, 0.9601f), new(-0.0073f, -0.0073f, -0.624f, 0.7813f), new(0.0092f, 0.0092f, 0.7884f, -0.6151f), new(-0.0033f, -0.0033f, -0.2842f, 0.9588f), new(-0.0074f, -0.0074f, -0.6319f, 0.775f), new(0.0093f, 0.0093f, 0.7965f, -0.6044f), new(-0.332f, 0.3069f, -0.0412f, 0.891f), new(-0.3225f, 0.2497f, -0.1043f, 0.9071f) } } } },
    };
}
