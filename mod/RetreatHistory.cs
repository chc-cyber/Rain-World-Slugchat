using System;
using System.Collections.Generic;
using UnityEngine;

namespace Slugchat
{
    // One per EscapeRun. Only the native publish path writes passage evidence.
    internal sealed class RetreatHistory
    {
        internal sealed class Result
        {
            internal string room, threat;
            internal int x, y, count;
            internal long action, tick;
            internal Vector2 position;
            internal float gain, penalty;
        }

        private readonly List<Result> recent = new List<Result>(6);
        private Passage pending;
        private long priorTick, originEpoch, priorAction, priorSession, priorStory;
        private int priorSlot, mouthX, mouthY;
        private string origin;
        private Vector2? before;
        private string beforeId;
        private bool transit;
        internal bool Saturated { get; private set; }
        internal int Count { get { return recent.Count; } }
        internal Result Last { get { return recent.Count == 0 ? null : recent[recent.Count - 1]; } }

        internal void Clear()
        {
            recent.Clear();
            Saturated = false;
            ForgetPassage();
        }

        private void ForgetPassage()
        {
            pending = null;
            origin = null;
            transit = false;
        }

        private static Vector2? Seen(Observation s, string id)
        {
            if (s.routeThreats != null)
                foreach (var t in s.routeThreats) if (t.id == id) return t.position;
            return null;
        }

        private bool Matches(Observation s, PrimitiveNavigationReceipt r)
        {
            return origin != null && s.tick == priorTick + 1 && s.slot == priorSlot && s.storySession == priorStory &&
                s.sessionMode == "sandbox" && s.sandboxSessionId == priorSession && !s.carried &&
                r != null && r.id == priorAction && r.source == "defense" && r.kind == "EnterPipe" &&
                (s.room == null || s.room == origin) && (s.ownTunnelEntry == null || s.ownTunnelEntry.tick < priorTick &&
                    s.ownTunnelEntry.action != priorAction) && (s.ownTunnelArrival == null || s.ownTunnelArrival.action != priorAction) &&
                (s.ownArrival == null || s.ownArrival.action != priorAction && s.ownArrival.tick < (pending == null ? priorTick : pending.tick)) &&
                (r.arrival == null || r.arrival.action != priorAction);
        }

        private bool SameEntry(Passage e)
        {
            return e != null && !e.carried && e.kind == "exit" && e.room == origin && e.action == priorAction &&
                pending != null && pending.id == e.id && pending.tick == e.tick &&
                pending.tileX == e.tileX && pending.tileY == e.tileY;
        }

        internal void Published(Observation s, Danger threat)
        {
            var r = s.primitiveNavigation;
            if (s.status == "transition" && Matches(s, r) && s.epoch == originEpoch + 1)
            {
                var e = s.ownEntry;
                if (!transit && e != null && e.tick == priorTick && e.tileX == mouthX && e.tileY == mouthY) pending = e;
                if (SameEntry(e) && s.tick - e.tick < 16 && (r.entry == null || SameEntry(r.entry)))
                {
                    transit = true;
                    priorTick = s.tick;
                    return;
                }
            }
            ForgetPassage();
            if (s.status != "ready" || s.sessionMode != "sandbox" || !s.sandboxSessionId.HasValue || s.carried ||
                r == null || r.kind != "EnterPipe" || r.status != "running" || r.source != "defense" ||
                r.target == null || r.target.kind != "retreat" || r.target.room != s.room || r.epoch != s.epoch ||
                r.slot != s.slot || r.storySession != s.storySession || r.id <= 0) return;
            if (r.retreatDestination == null || !r.retreatDestination.exit) return;
            mouthX = r.retreatDestination.tileX;
            mouthY = r.retreatDestination.tileY;
            origin = s.room;
            priorTick = s.tick;
            priorSlot = s.slot;
            priorSession = s.sandboxSessionId.Value;
            priorStory = s.storySession;
            originEpoch = s.epoch;
            priorAction = r.id;
            beforeId = threat.creatureId;
            before = Seen(s, beforeId);
        }

        internal void Returning(Observation s, PrimitiveNavigationReceipt r, Danger threat)
        {
            if (!transit || s.status != "ready") return;
            var e = pending;
            bool valid = Matches(s, r) && s.epoch == originEpoch + 2 && s.room == origin && SameEntry(s.ownEntry) &&
                (r.entry == null || SameEntry(r.entry)) && s.tick - e.tick <= 16;
            ForgetPassage();
            if (!valid) return;
            var center = RouteHazards.TileCenter(e.tileX, e.tileY);
            if ((RouteHazards.Head(s) - center).sqrMagnitude > 400f || (RouteHazards.Foot(s) - center).sqrMagnitude > 400f) return;
            var after = Seen(s, beforeId);
            float gain = before.HasValue && after.HasValue ?
                Vector2.Distance(center, after.Value) - Vector2.Distance(center, before.Value) : 0f;
            Remember(e, s.tick, threat, after ?? EscapeRun.Point(threat), gain);
        }

        internal void Remember(Passage entry, long tick, Danger danger, Vector2 position, float gain)
        {
            if (Last != null && (tick <= Last.tick || entry.action == Last.action)) return;
            var item = recent.Find(v => v.room == entry.room && v.x == entry.tileX && v.y == entry.tileY);
            if (item != null) recent.Remove(item);
            else if (recent.Count == 6)
            {
                int old = recent.FindIndex(v => v.room != entry.room || v.threat != danger.creatureId ||
                    v.gain >= 20f || (v.position - position).sqrMagnitude >= 400f);
                Saturated = old < 0;
                recent.RemoveAt(Math.Max(0, old));
            }
            if (gain >= 20f) Saturated = false;
            recent.Add(new Result { room = entry.room, x = entry.tileX, y = entry.tileY, tick = tick, action = entry.action,
                threat = danger.creatureId, position = position, gain = gain, count = item == null ? 1 : item.count + 1,
                penalty = Math.Max(1f, .7f * (tick - entry.tick)) });
        }

        // null: untested. Zero: known same-room connection, changed danger or verified gain.
        internal float? Penalty(Observation s, Danger danger, Landmark mouth)
        {
            if (Last == null || danger == null) return null;
            var p = Seen(s, danger.creatureId);
            foreach (var v in recent)
                if (v.room == s.room && v.x == mouth.tileX && v.y == mouth.tileY)
                    return v.threat != danger.creatureId || v.gain >= 20f ||
                        p.HasValue && (p.Value - v.position).sqrMagnitude >= 400f ? 0f : v.penalty;
            return Saturated && Last.room == s.room && Last.threat == danger.creatureId &&
                (!p.HasValue || (p.Value - Last.position).sqrMagnitude < 400f) ? (float?)Last.penalty : null;
        }
    }
}
