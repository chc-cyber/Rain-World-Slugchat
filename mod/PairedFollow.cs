using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    public sealed partial class Plugin
    {
        private FollowTrack secondFollow { get { return CurrentRole.follow; } }

        internal sealed class FollowTrack
        {
            internal readonly List<IntVector2> trail = new List<IntVector2>(8);
            internal long seenAt, noRouteSince = -1, progressAt;
            private long routeAction;
            private int furthestStep;
            internal IntVector2 anchor;
            internal float bestDistance;
            internal bool hasAnchor, approaching;
            internal readonly FollowGoals goals = new FollowGoals();
            private WeakReference witnessedPartner;
            private long witnessedRevision, witnessedStory, witnessedEpoch;
            private Passage witnessedTunnel;

            internal Passage WitnessTunnel(Passage entry, Player traveler, Observation observer)
            {
                witnessedPartner = new WeakReference(traveler);
                witnessedRevision = observer.actionRevision;
                witnessedStory = observer.storySession;
                witnessedEpoch = observer.epoch;
                // The mouth was visible. The other player's control receipt was not.
                return witnessedTunnel = new Passage { id = entry.id, kind = entry.kind, room = entry.room,
                    tick = entry.tick, tileX = entry.tileX, tileY = entry.tileY,
                    inwardX = entry.inwardX, inwardY = entry.inwardY };
            }

            internal bool KeepEntry(Passage cue, Observation state, Observation previous, Player partner, bool seen)
            {
                if (!UsableFollowEntry(cue, state, state.tick)) return false;
                if (cue.kind == "exit") return !seen || state.tick - cue.tick <= 6;
                if (cue.kind != "tunnel" || cue != witnessedTunnel || previous.defenseActive ||
                    witnessedRevision != previous.actionRevision || witnessedStory != state.storySession ||
                    witnessedEpoch != state.epoch || partner != null && !ReferenceEquals(partner, witnessedPartner.Target))
                    return false;
                // A local tunnel keeps both actors in one room. Reappearance
                // across the room is expected and does not revoke the sighting.
                var own = state.ownTunnelEntry;
                return !(own != null && own.tick >= cue.tick && own.room == cue.room &&
                    own.tileX == cue.tileX && own.tileY == cue.tileY);
            }
            internal long revision;
            internal string waitReason;
            internal void ResetMotion() { approaching = false; waitReason = null; goals.Reset(); }

            internal void WaitForGoal(Observation state, string cause, bool transient)
            {
                if (noRouteSince < 0 || cause != waitReason) noRouteSince = state.tick;
                state.followWaitReason = waitReason = cause;
                state.navigation = state.tick - noRouteSince >= (transient ? 160 : 24) ?
                    "follow_blocked" : transient ? cause : "waiting_for_follow_route";
                approaching = false;
            }

            internal void Reset()
            {
                trail.Clear();
                ResetMotion();
                seenAt = 0;
                noRouteSince = -1;
                hasAnchor = approaching = false;
            }

            internal void Remember(IntVector2 point)
            {
                if (trail.Count > 0 && trail[trail.Count - 1] == point) return;
                if (trail.Count == 8) trail.RemoveAt(0);
                trail.Add(point);
            }

            internal void Hold(string reason, Observation state)
            {
                goals.Reset();
                hasAnchor = approaching = false;
                noRouteSince = -1;
                state.navigation = reason;
            }

            // A route can climb away from its goal. Count a newly reached step once,
            // never a plan restart, a repeated publication or a different action.
            internal void ObserveProgress(PrimitiveNavigationReceipt route, long now)
            {
                if (!hasAnchor || route == null || route.status != "running" || route.source != "follow" ||
                    route.inputTick == 0 || route.target == null ||
                    Math.Abs(anchor.x - route.target.x) + Math.Abs(anchor.y - route.target.y) > 1)
                { routeAction = 0; return; }
                if (routeAction != route.id)
                {
                    routeAction = route.id;
                    furthestStep = route.stepIndex;
                }
                else if (route.stepIndex > furthestStep)
                {
                    furthestStep = route.stepIndex;
                    progressAt = now;
                }
            }

            internal bool ContinueToward(IntVector2 target, Vector2 current, Vector2 destination, long now)
            {
                float distance = Vector2.Distance(current, destination);
                if (!hasAnchor || Math.Abs(anchor.x - target.x) + Math.Abs(anchor.y - target.y) > 1)
                {
                    hasAnchor = true;
                    routeAction = 0;
                    anchor = target;
                    bestDistance = distance;
                    progressAt = now;
                }
                else if (bestDistance - distance >= 12f)
                {
                    bestDistance = distance;
                    progressAt = now;
                }
                return now - progressAt < 72;
            }
        }

        private static bool FollowMayUsePartner(Player partner)
        {
            return partner != null && !partner.dead && partner.Consious && partner.onBack == null &&
                partner.grabbedBy.Count == 0;
        }

        private static float Feet(Player actor)
        { return Math.Min(actor.mainBodyChunk.pos.y, actor.bodyChunks[1].pos.y); }

        private static bool InLine(float headY, float rearY, float partnerHeadY, float partnerRearY)
        { return Math.Abs(Math.Min(headY, rearY) - Math.Min(partnerHeadY, partnerRearY)) <= 23f; }

        internal static float FollowGap(float head, float rear, float headRadius, float rearRadius,
            float partnerHead, float partnerRear, float partnerHeadRadius, float partnerRearRadius, int side)
        {
            return Math.Min(side * partnerHead - partnerHeadRadius, side * partnerRear - partnerRearRadius) -
                Math.Max(side * head + headRadius, side * rear + rearRadius);
        }

        private static float FollowGap(Player actor, Player partner, int side)
        {
            var head = actor.mainBodyChunk;
            var tail = actor.bodyChunks[1];
            var partnerHead = partner.mainBodyChunk;
            var partnerTail = partner.bodyChunks[1];
            return FollowGap(head.pos.x, tail.pos.x, head.rad, tail.rad, partnerHead.pos.x, partnerTail.pos.x,
                partnerHead.rad, partnerTail.rad, side);
        }

        private bool FollowTileKnown(Room current, HashSet<IntVector2> observed, IntVector2 tile)
        {
            return tile.x >= 0 && tile.y >= 0 && tile.x < current.TileWidth && tile.y < current.TileHeight &&
                (observed.Contains(tile) || Visible(current, current.MiddleOfTile(tile)));
        }

        private bool FollowSupport(Room current, HashSet<IntVector2> observed, IntVector2 point)
        {
            if (!FollowTileKnown(current, observed, point)) return false;
            var tile = current.GetTile(point);
            if (tile.Solid || tile.AnyWater || tile.wormGrass || tile.Terrain == Room.Tile.TerrainType.ShortcutEntrance)
                return false;
            var below = new IntVector2(point.x, point.y - 1);
            return tile.AnyBeam || tile.Terrain == Room.Tile.TerrainType.Slope ||
                FollowTileKnown(current, observed, below) && HasFloor(current, below.x, below.y);
        }

        private bool FinishFollowArrival(Observation state, Player actor, Player visiblePartner, Room current)
        {
            var arrival = state.ownArrival;
            if (state.ownTunnelArrival != null && (arrival == null || state.ownTunnelArrival.tick > arrival.tick))
                arrival = state.ownTunnelArrival;
            if (arrival == null || arrival.carried || arrival.room != state.room || tick - arrival.tick > 85 ||
                !current.shortCutsReady) return false;
            var mouth = new IntVector2(arrival.tileX, arrival.tileY);
            var outward = current.ShorcutEntranceHoleDirection(mouth);
            if (outward.x == 0 && outward.y == 0 || current.GetTile(mouth).Terrain != Room.Tile.TerrainType.ShortcutEntrance)
                return false;
            var point = current.MiddleOfTile(mouth);
            var axis = new Vector2(outward.x, outward.y);
            Vector2 head = actor.mainBodyChunk.pos - point, rear = actor.bodyChunks[1].pos - point;
            if (head.sqrMagnitude > 70 * 70 || rear.sqrMagnitude > 70 * 70 ||
                Math.Min(Vector2.Dot(head, axis), Vector2.Dot(rear, axis)) >= 31) return false;
            state.navigation = "clear_arrival_exit";
            var step = mouth + outward * 2;
            if (visiblePartner != null && Vector2.Distance(visiblePartner.mainBodyChunk.pos, current.MiddleOfTile(step)) < 30f)
            {
                state.navigation = "queue_partner";
                return true;
            }
            if (!current.GetTile(step).Solid && !current.GetTile(step).wormGrass)
            {
                QueueNativeNavigation(state, actor,
                    new NavigationTarget { kind = "point", x = step.x, y = step.y }, "follow");
            }
            return true;
        }

        private static bool UsableFollowEntry(Passage cue, Observation state, long now)
        {
            return cue != null && cue.room == state.room && !cue.carried && now >= cue.tick &&
                now - cue.tick <= 800 && Math.Abs(cue.inwardX) + Math.Abs(cue.inwardY) == 1;
        }

        private static bool ActorHasSupport(Observation state)
        {
            return state.grounded || NativeMovement.EscapeSupported(state) || state.bodyMode == "CorridorClimb";
        }

        private bool FollowToward(Observation state, Player actor, Player visiblePartner, Room current,
            HashSet<IntVector2> observed, FollowTrack follow, IntVector2 target, string reason, bool toWitnessedMouth = false)
        {
            if (!follow.ContinueToward(target, actor.mainBodyChunk.pos, current.MiddleOfTile(target), tick))
            { follow.Hold("follow_blocked", state); return false; }
            int direction = Math.Sign(current.MiddleOfTile(target).x - state.x);
            if (ActorHasSupport(state) && visiblePartner != null && visiblePartner.room == current && direction != 0 &&
                InLine(state.y, state.footY, visiblePartner.mainBodyChunk.pos.y, visiblePartner.bodyChunks[1].pos.y) &&
                FollowGap(actor, visiblePartner, direction) < 36f &&
                FollowGoals.SharedSupport(current, actorView, actor.bodyChunks[1].pos, visiblePartner.bodyChunks[1].pos) &&
                Math.Sign(visiblePartner.mainBodyChunk.pos.x - state.x) == direction)
            { follow.Hold("queue_partner", state); return false; }
            var entry = toWitnessedMouth ? state.seenEntry : null;
            var goal = new NavigationTarget { kind = entry == null ? "point" : entry.kind,
                x = entry == null ? target.x : entry.tileX, y = entry == null ? target.y : entry.tileY };
            state.navigation = reason;
            QueueNativeNavigation(state, actor, goal, "follow");
            follow.noRouteSince = -1;
            return true;
        }

        private void OfferFollowSupport(Observation state, Player actor, Player partner, Room current,
            IntVector2 target, bool toWitnessedMouth)
        {
            if (partner != null && partner.room == current &&
                Vector2.Distance(actor.mainBodyChunk.pos, partner.mainBodyChunk.pos) < 52f) return;
            var passage = toWitnessedMouth ? state.seenEntry : null;
            OfferSupportNavigation(state, current, target, "follow", passage == null ? SupportPointId(target) : passage.id,
                passage);
        }

        private void PlanFollow(Observation state, Observation previous, Player actor, Player partner, Room current,
            HashSet<IntVector2> observed, FollowTrack follow, ref Passage cue)
        {
            if (previous.defenseActive || previous.actionRevision != follow.revision)
            {
                follow.Reset();
                follow.revision = previous.actionRevision;
            }
            bool seen = state.partnerDx.HasValue && FollowMayUsePartner(partner);
            if (state.carried)
            {
                follow.ResetMotion();
                follow.Hold("follow_hold", state);
                return;
            }
            if (state.breathSurfacing) { SurfaceForAir(state, 0); return; }
            follow.ObserveProgress(previous.primitiveNavigation, tick);
            if (!follow.KeepEntry(cue, state, previous, partner, seen)) cue = null;
            state.seenEntry = cue;
            // Never replace a launch in flight with a queue, sighting or a new
            // spacing goal. The executor owns it until contact or invalidation.
            var committed = control.CommittedFollowPoint(state);
            if (committed != null)
            {
                state.navigation = "following";
                control.SetNativeNavigation(state, committed, "follow");
                return;
            }
            if (FinishFollowArrival(state, actor, seen ? partner : null, current)) return;
            if (cue != null)
            {
                var mouth = new IntVector2(cue.tileX, cue.tileY);
                var inward = new IntVector2(cue.inwardX, cue.inwardY);
                var approach = mouth - inward;
                // A shortcut occupant can remain assigned to the source room while travelling.
                if (partner != null && partner.room == current && partner.inShortcut)
                { follow.Hold("queue_partner", state); return; }
                if (!current.shortCutsReady || !FollowTileKnown(current, observed, mouth) ||
                    current.GetTile(mouth).Terrain != Room.Tile.TerrainType.ShortcutEntrance ||
                    cue.kind == "exit" && current.shortcutData(mouth).shortCutType != ShortcutData.Type.RoomExit ||
                    cue.kind == "tunnel" && current.shortcutData(mouth).shortCutType != ShortcutData.Type.Normal ||
                    !FollowTileKnown(current, observed, approach))
                { follow.Hold("follow_blocked", state); return; }
                Vector2 point = current.MiddleOfTile(approach), position = actor.mainBodyChunk.pos;
                float aside = Math.Abs((position.x - point.x) * inward.y - (position.y - point.y) * inward.x);
                if (Vector2.Distance(point, position) < 24f && aside < 13f)
                {
                    bool progressing = follow.ContinueToward(mouth, position, current.MiddleOfTile(mouth), tick);
                    state.navigation = progressing ? "enter_partner_exit" : "follow_blocked";
                    if (progressing)
                    {
                        QueueNativeNavigation(state, actor,
                            new NavigationTarget { kind = cue.kind, x = mouth.x, y = mouth.y }, "follow");
                    }
                    return;
                }
                FollowToward(state, actor, seen ? partner : null, current, observed, follow, approach,
                    "approach_partner_exit", toWitnessedMouth: true);
                return;
            }
            if (!seen)
            {
                if (follow.trail.Count > 0 && tick - follow.seenAt < 160)
                {
                    int index = follow.trail.Count - 1;
                    while (index >= 0 && !FollowSupport(current, observed, follow.trail[index])) --index;
                    if (index < 0) { follow.Hold("out_of_sight", state); return; }
                    var point = follow.trail[index];
                    if (Vector2.Distance(actor.mainBodyChunk.pos, current.MiddleOfTile(point)) < 20f)
                        follow.Hold("search_last_seen", state);
                    else FollowToward(state, actor, null, current, observed, follow, point, "search_last_seen");
                }
                else follow.Hold("out_of_sight", state);
                return;
            }

            follow.seenAt = tick;
            if (NativeMovement.EnvironmentDrift(state))
            {
                follow.Hold("unsupported_physics", state);
                return;
            }
            var partnerHeadTile = current.GetTilePosition(partner.mainBodyChunk.pos);
            var partnerRearTile = current.GetTilePosition(partner.bodyChunks[1].pos);
            bool partnerStable = partner.mainBodyChunk.ContactPoint.y < 0 || partner.bodyChunks[1].ContactPoint.y < 0 ||
                partner.animation.value == "ClimbOnBeam" || partner.animation.value == "HangFromBeam" ||
                partner.animation.value == "StandOnBeam";
            if (!partnerStable || Math.Abs(partner.mainBodyChunk.vel.y) > 5f)
            {
                if (ActorHasSupport(state) || control.CommittedFollowPoint(state) == null)
                { follow.WaitForGoal(state, "waiting_for_partner_support", true); return; }
                return;
            }
            if (FollowSupport(current, observed, partnerRearTile)) follow.Remember(partnerRearTile);
            else if (FollowSupport(current, observed, partnerHeadTile)) follow.Remember(partnerHeadTile);
            bool onHBeam = NativeMovement.OnHorizontalBeam(state);
            Vector2 actorAnchor = onHBeam ? actor.mainBodyChunk.pos : actor.bodyChunks[1].pos;
            float actorLevel = onHBeam ? actor.mainBodyChunk.pos.y : Feet(actor);
            int side = Math.Sign(partner.mainBodyChunk.pos.x - actor.mainBodyChunk.pos.x);
            bool sameLevel = Math.Abs(actorLevel - Feet(partner)) <= 23f;
            if (ActorHasSupport(state) && sameLevel && side != 0 &&
                FollowGoals.SharedSupport(current, actorView, actorAnchor, partner.bodyChunks[1].pos))
            {
                float approachSpeed = Math.Max(0, (actor.mainBodyChunk.vel.x - partner.mainBodyChunk.vel.x) * side);
                float stop = 35f + Math.Min(30f, approachSpeed * 4f);
                if (FollowGap(actor, partner, side) <= stop + (follow.approaching ? 0f : 24f))
                { follow.Hold("follow_hold", state); return; }
            }

            FollowVisiblePartner(state, previous, actor, partner, current, observed, follow);
        }
    }
}
