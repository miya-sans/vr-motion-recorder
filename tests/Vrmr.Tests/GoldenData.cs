using System.Collections.Generic;

namespace VRMR.Tests
{
    /// <summary>The recorded result of the synthetic solve (see SyntheticSolveTests.BonePositionsMatchTheRecordedOnes).</summary>
    public static class GoldenData
    {
        /// <summary>Standing, deepest in the squat, after the turn, waving.</summary>
        public static readonly double[] Times = { 1.0, 2.25, 4.6, 5.7 };

        public static readonly string[] Bones =
            { "Hips", "Head", "LeftHand", "RightHand", "LeftLowerLeg", "RightFoot" };

        public static IEnumerable<object[]> Rows => new[]
        {
            new object[] { 1.0, "Hips", 0.00058f, 0.91656f, -0.14269f },
            new object[] { 1.0, "Head", 0.00006f, 1.49704f, -0.13269f },
            new object[] { 1.0, "LeftHand", -0.67428f, 1.37631f, -0.09181f },
            new object[] { 1.0, "RightHand", 0.67467f, 1.37627f, -0.09241f },
            new object[] { 1.0, "LeftLowerLeg", -0.08436f, 0.47176f, -0.13060f },
            new object[] { 1.0, "RightFoot", 0.08513f, 0.07744f, -0.15787f },
            new object[] { 2.25, "Hips", 0.00053f, 0.56934f, -0.14275f },
            new object[] { 2.25, "Head", 0.00030f, 1.14947f, -0.13281f },
            new object[] { 2.25, "LeftHand", -0.53189f, 1.02745f, 0.21698f },
            new object[] { 2.25, "RightHand", 0.53282f, 1.02741f, 0.21667f },
            new object[] { 2.25, "LeftLowerLeg", -0.08418f, 0.28377f, 0.17929f },
            new object[] { 2.25, "RightFoot", 0.08525f, 0.07734f, -0.15791f },
            new object[] { 4.6, "Hips", -0.05742f, 0.91655f, -0.08466f },
            new object[] { 4.6, "Head", -0.04804f, 1.49698f, -0.08447f },
            new object[] { 4.6, "LeftHand", -0.00860f, 1.37606f, 0.58588f },
            new object[] { 4.6, "RightHand", 0.00372f, 1.43875f, -0.75628f },
            new object[] { 4.6, "LeftLowerLeg", -0.07020f, 0.47702f, -0.06454f },
            new object[] { 4.6, "RightFoot", 0.08319f, 0.08928f, -0.15793f },
            new object[] { 5.7, "Hips", -0.05741f, 0.91663f, -0.08452f },
            new object[] { 5.7, "Head", -0.04806f, 1.49700f, -0.08438f },
            new object[] { 5.7, "LeftHand", -0.01267f, 1.37562f, 0.57413f },
            new object[] { 5.7, "RightHand", 0.04991f, 1.94041f, -0.27318f },
            new object[] { 5.7, "LeftLowerLeg", -0.07016f, 0.47707f, -0.06440f },
            new object[] { 5.7, "RightFoot", 0.08308f, 0.08936f, -0.15802f }
        };
    }
}
