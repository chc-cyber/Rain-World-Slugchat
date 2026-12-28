using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;

namespace Slugchat
{
    // One local reader. Producers never invoke consumer code or wait for it to drain.
    public sealed class ObservationFeed : IDisposable
    {
        private static ObservationFeed active;
        internal static ObservationFeed Active { get { return Volatile.Read(ref active); } }
        private const int Capacity = 128;
        private readonly ConcurrentQueue<ObservedFrame> queue = new ConcurrentQueue<ObservedFrame>();
        private readonly bool includeChat;
        private int pending, publishing;
        private long dropped;

        private ObservationFeed(bool includeChat) { this.includeChat = includeChat; }

        public static ObservationFeed Open(int version, bool includeChat)
        {
            if (version != 1 || Active != null) return null;
            var feed = new ObservationFeed(includeChat);
            return Interlocked.CompareExchange(ref active, feed, null) == null ? feed : null;
        }

        // Detach first. Already published records remain readable after disposal.
        public void Dispose() { Interlocked.CompareExchange(ref active, null, this); }
        internal static void Close() { Interlocked.Exchange(ref active, null); }
        public bool Closed { get { return Active != this && Volatile.Read(ref publishing) == 0; } }
        public long Dropped { get { return Interlocked.Read(ref dropped); } }
        internal void Drop() { Interlocked.Increment(ref dropped); }
        internal bool Full { get { return Volatile.Read(ref pending) >= Capacity; } }

        public bool TryRead(out ObservedFrame frame)
        {
            if (!queue.TryDequeue(out frame)) return false;
            Interlocked.Decrement(ref pending);
            return true;
        }

        // Chat can be published on the bridge thread, independently of the game tick.
        internal void Publish(ObservedFrame frame)
        {
            Interlocked.Increment(ref publishing);
            try
            {
                if (Active != this) return;
                if (Interlocked.Increment(ref pending) <= Capacity)
                {
                    queue.Enqueue(frame);
                    return;
                }
                Interlocked.Decrement(ref pending);
                Drop();
            }
            finally { Interlocked.Decrement(ref publishing); }
        }

        internal void PublishChat(Speech line)
        {
            if (!includeChat) return;
            try
            {
                // Called only for committed public history. A named addressee changes wakeups, not publicity.
                if (ObservedChat.IsPublicAi(line)) Publish(new ObservedFrame(new ObservedChat(line)));
            }
            catch (Exception) { Drop(); }
        }

        internal void PublishReset(long tick, long storySession, ShelterClosure[] lastClosures)
        {
            try { Publish(new ObservedFrame(tick, storySession, lastClosures)); }
            catch (Exception) { Drop(); }
        }
    }

    public sealed partial class Plugin
    {
        private void PublishObservation(ObservationFeed feed, RainWorldGame game, string mode)
        {
            try
            {
                if (feed.Full) { feed.Drop(); return; }
                var camera = game.cameras == null || game.cameras.Length == 0 ? null : game.cameras[0];
                var follow = camera == null ? null : camera.followAbstractCreature;
                int? focus = null;
                if (follow != null)
                    for (int i = 1; i <= 4; ++i)
                    {
                        var body = roleSlots[i].actor;
                        if (body != null && ReferenceEquals(follow, body.abstractCreature)) focus = i;
                    }
                var room = renderView.Room;
                var rect = renderView.Bounds;
                var frame = new ObservedFrame(tick, storySession, mode, game.GamePaused,
                    room == null || room.abstractRoom == null ? null : room.abstractRoom.name,
                    rect.xMin, rect.yMin, rect.xMax, rect.yMax, focus);
                for (int i = 1; i <= 4; ++i) frame.SetActor(i, roleSlots[i].snapshot);
                feed.Publish(frame);
            }
            catch (Exception) { feed.Drop(); }
        }
    }

    // Only one of actors, chat and closures is populated. All arrays belong to the reader.
    public sealed class ObservedFrame
    {
        public readonly long timestamp, tick, storySession;
        public readonly string sessionMode, viewRoom;
        public readonly bool paused, reset;
        public readonly float left, bottom, right, top;
        public readonly int? follow;
        public readonly ObservedActor[] actors;
        public readonly ObservedChat chat;
        public readonly ShelterClosure[] closures;

        internal ObservedFrame(long tick, long storySession, string sessionMode, bool paused, string viewRoom,
            float left, float bottom, float right, float top, int? follow)
        {
            timestamp = Stopwatch.GetTimestamp();
            this.tick = tick; this.storySession = storySession; this.sessionMode = sessionMode;
            this.paused = paused; this.viewRoom = viewRoom; this.follow = follow;
            this.left = left; this.bottom = bottom; this.right = right; this.top = top;
            actors = new ObservedActor[4];
        }

        internal void SetActor(int slot, Observation o)
        {
            if (o != null && o.slot == slot && o.tick == tick && o.storySession == storySession &&
                o.epoch >= 0 && o.status != null && !o.status.StartsWith("no_p", StringComparison.Ordinal))
                actors[slot - 1] = new ObservedActor(o);
        }

        internal ObservedFrame(ObservedChat chat)
        {
            this.chat = chat; timestamp = chat.receivedAt; tick = chat.tick; storySession = chat.storySession;
        }

        internal ObservedFrame(long tick, long storySession, ShelterClosure[] lastClosures)
        {
            timestamp = Stopwatch.GetTimestamp();
            this.tick = tick; this.storySession = storySession; reset = true;
            closures = new ShelterClosure[4];
            for (int i = 1; i <= 4; ++i)
                closures[i - 1] = ObservedActor.CopyClosure(lastClosures[i], i, storySession);
        }
    }

    public sealed class ObservedChat
    {
        public readonly long id, tick, epoch, storySession, receivedAt;
        public readonly int speakerSlot, targetSlot;
        public readonly string room, kind, text;

        internal static bool IsPublicAi(Speech m)
        {
            return m.speakerKind == "ai" && m.storySession.HasValue && m.id > 0 &&
                (m.source == "agent" || m.source == "ai" || m.source == "local_reflex") &&
                (m.kind == "chat" || m.kind == "quick_command" || m.kind == "capture_help" ||
                 m.kind == "danger_warning" || m.kind == "capture_speech") &&
                m.speakerSlot >= 1 && m.speakerSlot <= 4 && m.targetSlot >= 0 && m.targetSlot <= 4 &&
                m.speakerSlot != m.targetSlot && !String.IsNullOrEmpty(m.text) && m.text.Length <= 512;
        }

        internal ObservedChat(Speech m)
        {
            id = m.id; tick = m.tick; epoch = m.epoch; storySession = m.storySession.Value;
            receivedAt = m.receivedAt; speakerSlot = m.speakerSlot; targetSlot = m.targetSlot;
            room = m.room; kind = m.kind; text = m.text;
        }
    }

    // Whitelist scalar evidence. Never expose a live Observation, player, chat cursor or memory.
    public sealed class ObservedActor
    {
        public readonly int slot, facing, food;
        public readonly long tick, epoch, storySession;
        public readonly string status, room, behavior, captorId, threat, threatId;
        public readonly float x, y, vx, vy;
        public readonly bool carried, defenseActive, shelter;
        public readonly int? cycle, foodNeeded, rainTicks;
        public readonly string[] held;
        public readonly Passage ownEntry, ownArrival, ownTunnelEntry, ownTunnelArrival;
        public readonly ShelterClosure lastClosure;
        public readonly CoopSettlementReceipt coopSettlement;
        public readonly FoodConsumption lastFoodEaten;
        public readonly CounterObservation counter;
        public readonly CombatActionReceipt combatAction;
        public readonly ItemInteraction[] itemInteractions;

        internal ObservedActor(Observation o)
        {
            slot = o.slot; tick = o.tick; epoch = o.epoch; storySession = o.storySession;
            status = o.status; room = o.room;
            ownEntry = CopyPassage(o.ownEntry); ownArrival = CopyPassage(o.ownArrival);
            ownTunnelEntry = CopyPassage(o.ownTunnelEntry); ownTunnelArrival = CopyPassage(o.ownTunnelArrival);
            lastClosure = CopyClosure(o.lastClosure, slot, storySession);
            var s = o.coopSettlement;
            if (s != null) coopSettlement = new CoopSettlementReceipt { tick = s.tick, storySession = s.storySession,
                cycle = s.cycle, status = s.status, outcome = s.outcome };
            if ((status != "ready" && status != "stunned") || String.IsNullOrEmpty(room)) return;

            x = o.x; y = o.y; vx = o.vx; vy = o.vy; facing = o.facing; food = o.food;
            carried = o.carried; defenseActive = o.defenseActive; behavior = o.behavior;
            var habitat = o.habitat;
            if (habitat != null)
            {
                shelter = habitat.shelter; cycle = habitat.cycle;
                foodNeeded = habitat.foodNeeded; rainTicks = habitat.rainTicks;
            }
            var capture = o.capture;
            var grip = capture == null ? null : capture.self;
            if (grip != null) captorId = grip.captorId;
            var danger = o.danger;
            if (danger != null) { threat = danger.creature; threatId = danger.creatureId; }
            var hands = o.heldItems;
            if (hands != null && hands.Length > 0)
            {
                held = new string[Math.Min(hands.Length, 2)];
                for (int i = 0; i < held.Length; ++i)
                    if (hands[i] != null) held[i] = hands[i].itemType;
            }
            var f = o.lastFoodEaten;
            if (f != null) lastFoodEaten = new FoodConsumption { tick = f.tick, slot = f.slot, epoch = f.epoch,
                storySession = f.storySession, room = f.room, itemId = f.itemId };
            var c = o.counter;
            if (c != null) counter = new CounterObservation { id = c.id, slot = c.slot, epoch = c.epoch,
                storySession = c.storySession, room = c.room, launchTick = c.launchTick,
                throwId = c.throwId, targetId = c.targetId };
            var a = o.combatAction;
            if (a != null) combatAction = new CombatActionReceipt { id = a.id, tick = a.tick, slot = a.slot,
                epoch = a.epoch, storySession = a.storySession, room = a.room, status = a.status,
                reason = a.reason, targetId = a.targetId, hits = a.hits, targetDead = a.targetDead,
                targetStunned = a.targetStunned };
            var items = o.itemInteractions;
            if (items != null && items.Length > 0) itemInteractions = Array.ConvertAll(items, CopyItem);
        }

        private static Passage CopyPassage(Passage p)
        {
            return p == null ? null : new Passage { tick = p.tick, id = p.id, room = p.room, kind = p.kind };
        }

        internal static ShelterClosure CopyClosure(ShelterClosure c, int slot, long story)
        {
            if (c == null || c.slot != slot || c.storySession != story || !c.winConfirmed) return null;
            return new ShelterClosure { tick = c.tick, storySession = story, slot = slot,
                cycle = c.cycle, room = c.room, winConfirmed = true };
        }

        private static ItemInteraction CopyItem(ItemInteraction m)
        {
            return m == null ? null : new ItemInteraction { id = m.id, tick = m.tick, slot = m.slot, epoch = m.epoch,
                storySession = m.storySession, room = m.room, kind = m.kind, throwId = m.throwId,
                targetId = m.targetId, targetType = m.targetType, targetDead = m.targetDead,
                stunBefore = m.stunBefore, stunAfter = m.stunAfter, victimId = m.victimId,
                victimHeldBefore = m.victimHeldBefore, victimHeldAfter = m.victimHeldAfter,
                victimAliveAfter = m.victimAliveAfter, combatChoice = m.combatChoice };
        }
    }
}
