using System;

namespace Slugchat
{
    // Immutable policy, shared by graph generation and execution. Concrete
    // contacts are always established by the body/terrain helpers. In
    // particular a permitted transition is not evidence that it happened.
    internal enum EntryRule { Supported, Takeoff, Charged, Mouth }
    internal enum FinishRule { Surface, Landing, SettledBank, Passage }
    internal enum RecoveryRule { NativeSupport, LowerFloor, Owned }
    internal enum DeadlineRule { Travel, Grip, Flight, Charge, Passage }

    [Flags]
    internal enum MotionContact
    {
        None = 0, Ledge = 1, BeamCapture = 2, BeamToCorridor = 4,
        RisingBank = 8, DropFloor = 16, PipeApproach = 32
    }

    internal sealed class MotionContract
    {
        internal readonly EntryRule entry;
        internal readonly MotionContact contacts;
        internal readonly RecoveryRule recovery;
        internal readonly FinishRule finish;
        internal readonly DeadlineRule deadline;
        private readonly Func<PrimitiveStep, bool> supports;

        private MotionContract(Func<PrimitiveStep, bool> supports, EntryRule entry,
            MotionContact contacts, RecoveryRule recovery, FinishRule finish, DeadlineRule deadline)
        {
            this.supports = supports;
            this.entry = entry;
            this.contacts = contacts;
            this.recovery = recovery;
            this.finish = finish;
            this.deadline = deadline;
        }

        internal bool Allows(MotionContact contact) { return (contacts & contact) == contact; }
        internal bool RequiresLaunch { get { return finish == FinishRule.Landing || finish == FinishRule.SettledBank; } }

        internal bool Expired(PrimitiveStep step, long elapsed)
        {
            return (deadline == DeadlineRule.Flight || deadline == DeadlineRule.Passage) &&
                elapsed > Math.Max(80, step.flightTicks * 3 + 30);
        }

        // A live supported handoff may cross a support boundary. Merging the
        // two graph edges would erase that observation, so it is stricter.
        internal bool CanMerge(PrimitiveStep before, PrimitiveStep after)
        {
            return finish == FinishRule.Surface && before.kind == after.kind &&
                before.launchMode != ShaftTurn.Mode && after.launchMode != ShaftTurn.Mode &&
                before.launchMode != RunningDescent.Mode && after.launchMode != RunningDescent.Mode &&
                before.fromSupport == before.toSupport && after.fromSupport == after.toSupport &&
                before.toSupport == after.fromSupport &&
                before.landingTile[0] == after.takeoffTile[0] && before.landingTile[1] == after.takeoffTile[1] &&
                Math.Sign(before.landingTile[0] - before.takeoffTile[0]) == Math.Sign(after.landingTile[0] - after.takeoffTile[0]) &&
                Math.Sign(before.landingTile[1] - before.takeoffTile[1]) == Math.Sign(after.landingTile[1] - after.takeoffTile[1]);
        }

        // Only impose graph shape on new edges. Live receipts may represent
        // the body inside a mouth or between supports, including same-tile swaps.
        internal bool AcceptsEdge(PrimitiveStep step)
        {
            return step != null && Known(step.fromSupport) && Known(step.toSupport) && supports(step) &&
                (step.risingBank == null || Allows(MotionContact.RisingBank));
        }

        private static bool Beam(string s) { return s == "beam" || s == "verticalBeam" || s == "horizontalBeam"; }
        private static bool Known(string s) { return s == "floor" || s == "corridor" || s == "pipe" || Beam(s); }
        private static bool Flat(PrimitiveStep s) { return s.fromSupport == "floor" && s.toSupport == "floor"; }

        internal static readonly MotionContract Walk = new MotionContract(Flat,
            EntryRule.Supported, MotionContact.Ledge, RecoveryRule.LowerFloor, FinishRule.Surface, DeadlineRule.Travel);
        internal static readonly MotionContract Jump = new MotionContract(
            s => s.fromSupport == "floor" || Beam(s.fromSupport),
            EntryRule.Takeoff, MotionContact.Ledge | MotionContact.BeamCapture,
            RecoveryRule.LowerFloor, FinishRule.Landing, DeadlineRule.Flight);
        internal static readonly MotionContract Pounce = new MotionContract(
            s => s.launchMode == PolePounce.Mode ?
                s.fromSupport == "floor" && s.toSupport == "beam" && s.risingBank == null : Flat(s),
            EntryRule.Charged, MotionContact.RisingBank, RecoveryRule.Owned, FinishRule.SettledBank, DeadlineRule.Charge);
        internal static readonly MotionContract Climb = new MotionContract(
            s => Beam(s.fromSupport) && s.toSupport != "pipe",
            EntryRule.Supported, MotionContact.BeamToCorridor, RecoveryRule.NativeSupport, FinishRule.Surface, DeadlineRule.Grip);
        internal static readonly MotionContract Drop = new MotionContract(
            s => s.toSupport == "floor" && (s.fromSupport == "floor") == (s.launchMode == "wall_return" || s.launchMode == "passage_drop" || s.launchMode == "platform_drop" || s.launchMode == "edge_drop"),
            EntryRule.Supported, MotionContact.DropFloor, RecoveryRule.NativeSupport, FinishRule.Landing, DeadlineRule.Flight);
        internal static readonly MotionContract Pipe = new MotionContract(s => true,
            EntryRule.Mouth, MotionContact.PipeApproach, RecoveryRule.Owned, FinishRule.Passage, DeadlineRule.Passage);
        internal static readonly MotionContract Crawl = new MotionContract(
            s => s.launchMode==ShaftTurn.Mode ? s.fromSupport=="floor" && (s.toSupport=="floor" || s.toSupport=="corridor") :
                s.toSupport == "corridor" || s.fromSupport == "corridor" && (s.toSupport == "floor" || Beam(s.toSupport)) ||
                s.fromSupport == "pipe" && s.toSupport == "floor",
            EntryRule.Supported, MotionContact.BeamToCorridor | MotionContact.PipeApproach,
            RecoveryRule.NativeSupport, FinishRule.Surface, DeadlineRule.Travel);
    }
}
