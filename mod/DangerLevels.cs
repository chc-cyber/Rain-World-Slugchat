using System;
using UnityEngine;

namespace Slugchat
{
    internal static class DangerLevels
    {
        internal const string Watch = "watch", Caution = "caution", Emergency = "emergency";
        internal const int EmergencyMemory = 8;

        internal static int Rank(Danger danger)
        {
            if (danger == null) return 0;
            if (IsEmergency(danger)) return 3;
            return danger.level == Caution ? 2 : 1;
        }

        internal static bool IsEmergency(Danger danger)
        {
            return danger != null && (danger.level == Emergency || danger.level == null);
        }

        internal static string Classify(float distance, bool openLine, bool blocksRoute, bool constrained,
            bool captor, float approach, float witnessedApproach, float routeSpeed, out string reason)
        {
            if (captor) { reason = "teammate_grabbed"; return Emergency; }
            if (openLine && distance <= 27f) { reason = "contact_range"; return Emergency; }
            if (openLine && distance <= 148f && approach >= 3.5f)
            { reason = "fast_approach"; return Emergency; }
            if (openLine && distance <= (constrained ? 128f : 105f) && approach >= 1.1f && witnessedApproach >= .9f)
            { reason = constrained ? "constricted_approach" : "closing"; return Emergency; }
            if (blocksRoute && distance <= (constrained ? 82f : 58f) && routeSpeed >= 1.3f)
            { reason = constrained ? "constricted_route" : "imminent_route_conflict"; return Emergency; }
            if (blocksRoute || distance <= 82f || openLine && approach >= 1.1f)
            { reason = blocksRoute ? "route_conflict" : distance <= 82f ? "nearby" : "approach"; return Caution; }
            reason = "visible";
            return Watch;
        }

        internal static bool VisibleLungeWindup(bool preparing, bool openLine, float distance,
            float height, float facing)
        {
            return preparing && openLine && distance <= 105f && Math.Abs(height) <= 34f && facing >= -.2f;
        }

        internal static Vector2 Travel(Room room, Player actor, Observation state, Observation previous,
            Control control, Passage entry)
        {
            if (previous != null && previous.room == state.room && previous.intent == "follow")
            {
                if (entry != null && entry.room == state.room)
                    return room.MiddleOfTile(entry.tileX, entry.tileY) - actor.mainBodyChunk.pos;
                if (state.partnerDx.HasValue)
                    return new Vector2(state.partnerDx.Value, state.partnerDy.GetValueOrDefault());
            }
            Command input = control.ThreatTravelCommand(state);
            if (input != null && (input.x != 0 || input.y != 0))
            {
                // A vertical input from ordinary floor movement is not a climb trajectory.
                var foot = room.GetTilePosition(actor.bodyChunks[1].pos);
                bool vertical = room.GetTile(foot).AnyBeam || room.GetTile(foot.x, foot.y + 1).AnyBeam ||
                    RoomTravel.InShaft(room, foot) || state.submersion > .1f || state.ownEntry != null &&
                    state.ownEntry.room == state.room && state.tick - state.ownEntry.tick < 4;
                return 90f * new Vector2(input.x, vertical ? input.y : 0);
            }
            if (previous == null || previous.room != state.room || IsEmergency(previous.danger)) return Vector2.zero;
            return Mathf.Abs(state.vx) >= 1.3f ? new Vector2(Mathf.Sign(state.vx) * 65f, 0) : Vector2.zero;
        }

        internal static Danger Observe(Room room, Player actor, Observation state, Creature creature,
            string id, Danger previous, Vector2 route, bool captor)
        {
            Vector2 origin = actor.mainBodyChunk.pos;
            var profile = PredatorProfiles.Resolve(creature);
            Vector2 point = creature.firstChunk.pos;
            Vector2 delta = point - origin;
            float distance = delta.magnitude;
            bool same = previous != null && id == previous.creatureId;
            bool openLine = room.VisualContact(origin, point) ||
                room.VisualContact(actor.bodyChunks[1].pos, point);
            Vector2 direction = route.normalized;
            float routeProjection = Vector2.Dot(delta, direction);
            bool blocks = openLine && routeProjection > 0 && routeProjection <= Mathf.Min(240f, route.magnitude + 20f) &&
                (delta - routeProjection * direction).sqrMagnitude <= 25f * 25f;
            var segment = state.beamAscent;
            bool beamExitBlocked = segment != null && BeamAscent.Occupied(segment, origin, point, openLine,
                room.VisualContact(room.MiddleOfTile(segment.column, segment.targetY), point));
            float approach = Vector2.Dot(creature.firstChunk.vel, -delta.normalized);
            float witnessedApproach = same && previous.visible && state.tick > previous.lastSeenTick ?
                Vector2.Dot(point - new Vector2(previous.x, previous.y), -delta.normalized) /
                    (state.tick - previous.lastSeenTick) : 0f;
            var at = room.GetTilePosition(actor.bodyChunks[1].pos);
            bool constrained = RoomTravel.InShaft(room, at) ||
                room.GetTile(at.x, at.y + 1).Solid && room.GetTile(at.x, at.y - 1).Solid;
            float routeSpeed = Vector2.Dot(actor.mainBodyChunk.vel, direction);
            string reason;
            string level = Classify(distance, openLine, blocks, constrained, captor, approach, witnessedApproach,
                routeSpeed, out reason);
            if (beamExitBlocked && level != Emergency)
            { level = Caution; reason = "beam_exit_occupied"; }
            var lizard = creature as Lizard;
            if (!captor && lizard != null && lizard.animation == Lizard.Animation.PrepareToLounge &&
                VisibleLungeWindup(true, openLine, distance, delta.y,
                    Vector2.Dot((point - lizard.bodyChunks[1].pos).normalized, -delta.normalized)))
            {
                level = Emergency;
                reason = "visible_lunge_windup";
            }
            long? urgentAt = level == Emergency ? state.tick : same ? previous.urgentAt : null;
            if (level != Emergency && urgentAt.HasValue && state.tick - urgentAt.Value <= EmergencyMemory)
            { level = Emergency; reason = "recent_emergency"; }
            return new Danger { episode = same ? previous.episode : state.tick, lastSeenTick = state.tick,
                creature = creature.Template.type.value, creatureId = id, x = point.x, y = point.y, visible = true,
                encounterProfile = profile, profile = profile.Name, dangerWeight = profile.DangerWeight,
                preferredSpacing = profile.PreferredSpacing,
                blocksRoute = blocks || beamExitBlocked, beamExitBlocked = beamExitBlocked,
                level = level, reason = reason, urgentAt = urgentAt, openLine = openLine,
                approach = approach, witnessedApproach = witnessedApproach };
        }

        internal static Danger Remember(Danger previous, long tick)
        {
            if (previous == null || tick - previous.lastSeenTick > 32) return null;
            bool urgent = previous.urgentAt.HasValue && tick - previous.urgentAt.Value <= EmergencyMemory;
            return new Danger { episode = previous.episode, lastSeenTick = previous.lastSeenTick,
                creature = previous.creature, creatureId = previous.creatureId, x = previous.x, y = previous.y,
                encounterProfile = previous.encounterProfile, profile = previous.profile,
                dangerWeight = previous.dangerWeight, preferredSpacing = previous.preferredSpacing,
                level = urgent ? Emergency : Watch, reason = urgent ? "recent_emergency" : "last_seen",
                urgentAt = previous.urgentAt };
        }
    }
}
