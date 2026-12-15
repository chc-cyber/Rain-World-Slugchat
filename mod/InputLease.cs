namespace Slugchat
{
    // Legacy observation shape retained for readers of archived traces.
    public sealed class InputLeaseReceipt
    {
        public long action, previousAction, startedTick;
        public int remaining, overlapFrames;
    }

    public sealed partial class Command
    {
        internal string nativeRetreatPickupItem;
    }

    internal sealed partial class Control
    {
        internal void ObserveNavigationGrasp(ActorInputReceipt input, string item, long tick)
        {
            lock (gate)
            {
                primitiveExecutor.ObserveGrasp(input, item, tick);
                if (ReferenceEquals(input, finalInputReceipt) && primitiveExecutor.ObserveRetreatGrasp(input, item, tick) &&
                    latest.nativeEscapeRun != null) latest.nativeEscapeRun.ObserveWeaponPickup(latest, tick);
            }
        }

        internal ActorInputReceipt ApplyNavigationPickup(ActorInputReceipt before, Command keys, bool window, bool pickup)
        {
            lock (gate)
            {
                var navigation = primitiveExecutor.Read();
                if (!window || navigation == null || navigation.status != "running" ||
                    !ReferenceEquals(before, finalInputReceipt) || !ReferenceEquals(keys, consumed) ||
                    navigation.target.id != keys.nativeNavigationItem || before.source != "primitive_navigation" ||
                    before.action != consumedAction || before.action != navigation.id || before.tick != latest.tick + 1)
                    return before;
                if (!pickup) return before;
                var final = NewInput(before.source, "native_pickup_window", before.action, before.tick,
                    before.x, before.y, before.jump, true, before.toss);
                final.client = before.client;
                final.revision = before.revision;
                final.tossBySource = before.tossBySource;
                final.downBySource = before.downBySource;
                keys.pickup = true;
                inputReceipt = finalInputReceipt = finalIncidentIntended = final;
                return final;
            }
        }
    }
}
