using System;
using System.Drawing;

namespace SlugcatLinux.Creatures
{
    /// <summary>
    /// Per-breed lizard tuning, from the behaviour spec (specs/lizard.md). Field names are
    /// deliberately plain descriptions of what each value does, not copies of the game's
    /// internal parameter names (see docs/BehaviorCompatibility.md).
    /// </summary>
    internal sealed class LizardBreed
    {
        internal string Name;
        internal Color Head;
        internal Color Body;
        internal int HeadGraphic;

        // Body and movement
        internal double WalkSpeed;      // simulation units per tick at a walk
        internal double SizeScale;      // overall size relative to a green lizard
        internal double SpineStiffness; // how hard a folded spine is straightened
        internal double Muscle;         // extra push when blocked (desperation)
        internal bool ClimbsWalls;

        // Legs (visual gait)
        internal double StepLength;
        internal double FootLift;
        internal double LimbSpeed;
        internal double LimbQuickness;
        internal double LegSpacing;
        internal double WalkBob;
        internal bool SmoothSteps;

        // Tail
        internal int TailSegments;
        internal double TailStiffness;
        internal double TailStiffnessFalloff;
        internal double TailLengthScale;

        // Head and jaw
        internal double HeadSize;
        internal double NeckStiffness;
        internal double JawAngle;
        internal double LowerJawShare;
        internal double JawSeparation;

        // Senses
        internal double SightRange;
        internal double PerfectSightCosine;
        internal double PeripheralSightCosine;

        // Playful hunt
        internal double BiteReach;
        internal double BiteForward;
        internal int BiteDelay;

        internal static readonly LizardBreed Green = new LizardBreed
        {
            Name = "green", Head = Color.FromArgb(255, 51, 255, 0), Body = Color.FromArgb(255, 38, 150, 30), HeadGraphic = 0,
            WalkSpeed = 1.35, SizeScale = 1.2, SpineStiffness = 0.5, Muscle = 16, ClimbsWalls = false,
            StepLength = 0.9, FootLift = 0.5, LimbSpeed = 3, LimbQuickness = 0.3, LegSpacing = 1.0, WalkBob = 4.0, SmoothSteps = false,
            TailSegments = 9, TailStiffness = 300, TailStiffnessFalloff = 0.6, TailLengthScale = 0.9,
            HeadSize = 1.0, NeckStiffness = 1.0, JawAngle = 50, LowerJawShare = 0.5, JawSeparation = 14,
            SightRange = 850, PerfectSightCosine = 1.0, PeripheralSightCosine = -0.44,
            BiteReach = 100, BiteForward = 40, BiteDelay = 20
        };

        internal static readonly LizardBreed Pink = new LizardBreed
        {
            Name = "pink", Head = Color.FromArgb(255, 255, 0, 255), Body = Color.FromArgb(255, 28, 22, 34), HeadGraphic = 1,
            WalkSpeed = 1.15, SizeScale = 1.0, SpineStiffness = 0.2, Muscle = 5, ClimbsWalls = false,
            StepLength = 0.5, FootLift = 0.3, LimbSpeed = 5, LimbQuickness = 0.5, LegSpacing = 0.2, WalkBob = 4.0, SmoothSteps = true,
            TailSegments = 9, TailStiffness = 250, TailStiffnessFalloff = 0.2, TailLengthScale = 1.2,
            HeadSize = 1.0, NeckStiffness = 0.2, JawAngle = 90, LowerJawShare = 0.66, JawSeparation = 23,
            SightRange = 900, PerfectSightCosine = 1.0, PeripheralSightCosine = -0.44,
            BiteReach = 80, BiteForward = 25, BiteDelay = 12
        };

        internal static readonly LizardBreed Blue = new LizardBreed
        {
            Name = "blue", Head = Color.FromArgb(255, 0, 130, 255), Body = Color.FromArgb(255, 24, 26, 40), HeadGraphic = 2,
            WalkSpeed = 1.05, SizeScale = 0.9, SpineStiffness = 0.0, Muscle = 2, ClimbsWalls = true,
            StepLength = 0.4, FootLift = 0.0, LimbSpeed = 6, LimbQuickness = 0.6, LegSpacing = 0.0, WalkBob = 0.4, SmoothSteps = true,
            TailSegments = 9, TailStiffness = 400, TailStiffnessFalloff = 0.1, TailLengthScale = 1.0,
            HeadSize = 0.9, NeckStiffness = 0.0, JawAngle = 105, LowerJawShare = 0.55, JawSeparation = 20,
            SightRange = 950, PerfectSightCosine = 0.89, PeripheralSightCosine = 0.08,
            BiteReach = 90, BiteForward = 20, BiteDelay = 14
        };

        internal static readonly LizardBreed White = new LizardBreed
        {
            Name = "white", Head = Color.FromArgb(255, 245, 245, 245), Body = Color.FromArgb(255, 225, 225, 230), HeadGraphic = 3,
            WalkSpeed = 1.2, SizeScale = 1.0, SpineStiffness = 0.15, Muscle = 5, ClimbsWalls = true,
            StepLength = 0.6, FootLift = 0.2, LimbSpeed = 8, LimbQuickness = 0.8, LegSpacing = 0.0, WalkBob = 0.8, SmoothSteps = false,
            TailSegments = 9, TailStiffness = 800, TailStiffnessFalloff = 0.1, TailLengthScale = 1.2,
            HeadSize = 1.0, NeckStiffness = 0.05, JawAngle = 110, LowerJawShare = 0.5, JawSeparation = 23,
            SightRange = 1300, PerfectSightCosine = 0.67, PeripheralSightCosine = -0.06,
            BiteReach = 85, BiteForward = 25, BiteDelay = 15
        };

        internal static bool TryParse(string name, out LizardBreed breed)
        {
            foreach (LizardBreed b in new[] { Green, Pink, Blue, White })
                if (string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase)) { breed = b; return true; }
            breed = null;
            return false;
        }
    }
}
