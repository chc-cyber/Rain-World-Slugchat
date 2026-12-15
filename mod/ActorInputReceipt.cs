namespace Slugchat
{
    public sealed class ActorInputReceipt
    {
        public string source, reason, room;
        public long tick, epoch, storySession, dangerGeneration;
        public long? action;
        public int slot, x, y;
        public bool jump, pickup, toss;
        internal long client, revision;
        internal bool pickupBySource, tossBySource, downBySource;
        internal bool HasKeyPress { get { return x != 0 || y != 0 || jump || pickup || toss; } }

        private static readonly ActorInputReceipt NoInput = new ActorInputReceipt();

        // Movement reads a missing receipt as released keys. Receipt attribution still checks for a real packet.
        internal static ActorInputReceipt Keys(Observation frame) { return frame.appliedInput ?? NoInput; }
    }

    internal sealed partial class Control
    {
        private ActorInputReceipt inputReceipt;
        private ActorInputReceipt finalInputReceipt;
        private ActorInputReceipt intendedIncidentInput;
        private ActorInputReceipt finalIncidentIntended;

        private ActorInputReceipt InputFor(Observation frame)
        {
            return InputAt(inputReceipt, frame, frame.tick) ? inputReceipt : null;
        }

        internal int AppliedRetreatX(Observation frame)
        {
            lock (gate)
            {
                var input = finalInputReceipt;
                if (!primitiveExecutor.Running || !primitiveExecutor.DefenseRetreat ||
                    !InputAt(input, frame, frame.tick) || input.action != primitiveExecutor.Id ||
                    input.source != "defense" || input.reason != "danger_retreat" ||
                    input.dangerGeneration != latest.dangerGeneration || input.y != 0 || input.jump || input.toss)
                    return 0;
                return input.x;
            }
        }

        private static bool InputAt(ActorInputReceipt receipt, Observation frame, long tick)
        {
            return receipt != null && receipt.tick == tick && receipt.epoch == frame.epoch &&
                receipt.storySession == frame.storySession && receipt.slot == frame.slot && receipt.room == frame.room;
        }

        private Command RecordInput(string source, string reason, Command input)
        {
            if (latest.room != null && (latest.status == "ready" || latest.status == "scripted"))
            {
                var keys = input ?? Neutral;
                inputReceipt = NewInput(source, reason, consumedAction == 0 ? (long?)null : consumedAction,
                    latest.tick + 1, keys.x, keys.y, keys.jump, keys.pickup, keys.toss);
                intendedIncidentInput = inputReceipt;
            }
            return input;
        }

        private ActorInputReceipt NewInput(string source, string reason, long? action, long tick,
            int x, int y, bool jump, bool pickup, bool toss)
        {
            return new ActorInputReceipt { source = source, reason = reason, action = action,
                tick = tick, epoch = latest.epoch, storySession = latest.storySession, slot = latest.slot,
                room = latest.room, dangerGeneration = latest.dangerGeneration,
                x = x, y = y, jump = jump, pickup = pickup, toss = toss,
                client = owner, revision = actionRevision, pickupBySource = pickup, tossBySource = toss, downBySource = y < 0 };
        }

        internal void ObserveFinalInput(int slot, string room, long tick, string source, string reason,
            int x, int y, bool jump, bool pickup, bool toss)
        { ObserveFinalPlayerInput(null, slot, room, tick, source, reason, x, y, jump, pickup, toss); }

        internal void ObserveFinalPlayerInput(Player actor, int slot, string room, long tick, string source, string reason,
            int x, int y, bool jump, bool pickup, bool toss)
        {
            lock (gate)
            {
                if (room == null || latest.room != room || latest.slot != slot || latest.tick + 1 != tick) return;
                bool active = latest.status == "ready" || latest.status == "scripted";

                // A null source means a Slugchat controller was installed for this native poll.
                var selected = active && source == null && InputAt(inputReceipt, latest, tick) ? inputReceipt : null;
                if (actor != null) primitiveExecutor.ConfirmPounceInput(actor, selected, tick, x, y, jump);
                if (!active) return;
                if (selected != null)
                {
                    finalIncidentIntended = selected;
                    if (selected.x != x || selected.y != y || selected.jump != jump ||
                        selected.pickup != pickup || selected.toss != toss)
                    {
                        reason = selected.reason ?? "native_input_adjusted";
                        inputReceipt = NewInput(selected.source, reason, selected.action, tick, x, y, jump, pickup, toss);
                        inputReceipt.client = selected.client;
                        inputReceipt.revision = selected.revision;
                        inputReceipt.pickupBySource = selected.pickup && pickup;
                        inputReceipt.tossBySource = selected.toss && toss;
                        inputReceipt.downBySource = selected.y < 0 && y < 0;
                    }
                    finalInputReceipt = inputReceipt;
                    counter.ConfirmInput(latest, finalInputReceipt);
                    primitiveExecutor.ConfirmInput(finalInputReceipt);
                    incidentTimeline.RecordFinalInput(latest, finalInputReceipt, selected, routeRecovery);
                    return;
                }

                if (source == "input_lock" && reason == "sandbox_bound_idle")
                {
                    if (x == 0 && y == 0 && !jump && !pickup && !toss && BoundSandboxIdle()) source = "idle";
                    else reason = "menu_authorization";
                }
                inputReceipt = NewInput(source ?? "idle", reason, null, tick, x, y, jump, pickup, toss);
                finalIncidentIntended = null;
                inputReceipt.client = 0;
                inputReceipt.pickupBySource = inputReceipt.tossBySource = inputReceipt.downBySource = false;
                finalInputReceipt = inputReceipt;
            }
        }

        internal void ObserveSelfRescueInput(int slot, string room, long tick, CaptureGrip grip,
            int x, int y, bool jump, bool pickup)
        {
            lock (gate)
            {
                if (room == null || latest.room != room || latest.slot != slot || latest.tick + 1 != tick ||
                    (latest.status != "ready" && latest.status != "stunned")) return;
                var applied = NewInput("self_rescue", "native_grasp_release", null, tick, x, y, jump, pickup, true);
                incidentTimeline.RecordSelfRescueInput(latest, grip, applied);
            }
        }

        internal ActorInputReceipt FinalItemInput(Observation frame, long observedTick)
        {
            lock (gate)
                return ReferenceEquals(frame, latest) && InputAt(finalInputReceipt, latest, observedTick)
                    ? finalInputReceipt : null;
        }
    }
}
