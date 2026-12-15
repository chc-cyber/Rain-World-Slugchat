using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;
using RWCustom;

namespace Slugchat
{
    public sealed class RouteIntent
    {
        public RouteIntentSegment[] segments;
#if SLUGCHAT_QA
        internal QaRiskSample riskProbe;
#endif
    }

    public sealed class RouteIntentSegment
    {
        public string kind;
        public float x0, y0, x1, y1;

        internal Vector2 Start { get { return new Vector2(x0, y0); } }
        internal Vector2 End { get { return new Vector2(x1, y1); } }
    }

    public sealed class RouteHazardObservation
    {
        public string reason, kind, creatureId;
        public int tileX, tileY, segmentIndex;
        public long atTick;
        public long? action;
        public bool airborne, finishAirborneEdge;
        internal Vector2? threatPosition;
#if SLUGCHAT_QA
        internal bool projectedHit;
        internal Vector2 contactPoint;
#endif
    }

    internal struct RouteThreat
    {
        internal readonly string id;
        internal readonly Vector2 position, velocity;

        internal readonly CreatureTemplate template;
#if SLUGCHAT_QA
        internal QaDangerZone[] zones;
#endif

        internal RouteThreat(string id, Vector2 position, Vector2 velocity, CreatureTemplate template = null)
        {
            this.id = id; this.position = position; this.velocity = velocity; this.template = template;
#if SLUGCHAT_QA
            zones = null;
#endif
        }
    }

    internal static class RouteHazards
    {
        internal const string Blocked = "route_hazard_blocked";
        internal const string Invalid = "invalid_route_intent";
        internal const float PortalContactRadius = 34f;
        internal const float ContactRadius = 29f;
        private const float ProjectionTicks = 5f;

        internal static RouteIntentSegment Segment(string kind, Vector2 origin, Vector2 target)
        {
            return new RouteIntentSegment { kind = kind, x0 = origin.x, y0 = origin.y, x1 = target.x, y1 = target.y };
        }

        internal static Vector2 Head(Observation frame) { return new Vector2(frame.x, frame.y); }
        internal static Vector2 Foot(Observation frame) { return new Vector2(frame.footX, frame.footY); }

        // The first graph edge and the executor must describe the same movement.
        // A beam release can cross a predator even when its landing is clear.
        internal static RouteIntent PrimitiveRoute(Observation frame, PrimitiveStep step, bool retreat)
        {
            var tile = retreat && step.kind == "EnterPipe" ? step.takeoffTile : step.landingTile;
            var end = TileCenter(tile[0], tile[1]);
            string kind = step.kind == "JumpTo" || step.kind == "DropFromBeam" || step.kind == "PounceTo" ? "air" :
                step.kind == "ClimbBeam" ? "climb" : step.kind == "EnterPipe" ? "portal" : "ground";
            var segment = Segment(kind, Foot(frame), end);
            return new RouteIntent { segments = kind == "air" ? new[] { segment,
                Segment("landing", end, end) } : new[] { segment } };
        }
        internal static Vector2 TileCenter(IntVector2 tile) { return TileCenter(tile.x, tile.y); }
        internal static Vector2 TileCenter(int x, int y) { return new Vector2(x * 20f + 10f, y * 20f + 10f); }

        internal static bool Valid(RouteIntent intent, Observation frame)
        {
            if (intent == null) return true;
            var segments = intent.segments;
            if (segments == null || segments.Length == 0 || segments.Length > 2) return false;
            Vector2 previousEnd = Vector2.zero;
            for (int i = 0; i < segments.Length; i++)
            {
                var segment = segments[i];
                if (segment == null || !ValidKind(segment.kind) || !Finite(segment.x0) || !Finite(segment.y0) ||
                    !Finite(segment.x1) || !Finite(segment.y1) || (segment.End - segment.Start).sqrMagnitude > 260f * 260f ||
                    (i == 0 ? Math.Min((segment.Start - Head(frame)).sqrMagnitude,
                        (segment.Start - Foot(frame)).sqrMagnitude) > 95f * 95f :
                        (segment.Start - previousEnd).sqrMagnitude > 24f * 24f)) return false;
                previousEnd = segment.End;
            }
            return true;
        }

        private static bool Finite(float value)
        { return Math.Abs(value) <= 100000f; }

        private static bool ValidKind(string kind)
        {
            return kind == "ground" || kind == "climb" || kind == "landing" ||
                kind == "portal" || kind == "water" || kind == "air";
        }

        internal static void Observe(Observation frame, Creature creature, string id, ActorView view)
        {
            if (frame.routeThreats == null) frame.routeThreats = new List<RouteThreat>();
            var threat = new RouteThreat(id, creature.firstChunk.pos, creature.firstChunk.vel, creature.Template);
#if SLUGCHAT_QA
            if (QaRetreatRisk.Active) threat.zones = QaDangerZone.Read(creature, view);
#endif
            frame.routeThreats.Add(threat);
        }

        internal static RouteHazardObservation Find(RouteIntent intent, Observation frame,
            IList<RouteThreat> threats, Func<Vector2, Vector2, bool> openLine, bool retreat = false)
        {
            if (intent == null || threats == null || threats.Count == 0) return null;
            bool reachedFirst = false;
            for (int index = 0; index < intent.segments.Length; index++)
            {
                var segment = intent.segments[index];
                var origin = segment.Start;
                var target = segment.End;
                var direction = (target - origin).normalized;
                float length = Vector2.Distance(origin, target);
                bool landing = segment.kind == "landing";
                bool portal = segment.kind == "portal";

                float progress = Math.Min(Vector2.Dot(Head(frame) - origin, direction),
                    Vector2.Dot(Foot(frame) - origin, direction));
                if (!landing && (index == 0 || reachedFirst || (Head(frame) - origin).sqrMagnitude < 48f * 48f))
                {
                    // Leave tiles both chunks already crossed out of a running lease.
                    if (index == 0) reachedFirst = progress >= length - 10f;
                    if (progress > length + 12f && !portal) continue;
                    origin += direction * Mathf.Clamp(progress, 0f, length);
                }
                foreach (var threat in threats)
                {
                    Vector2 point;
#if SLUGCHAT_QA
                    bool projectedHit = false;
#endif
                    if (!Conflict(segment, origin, target, direction, threat.position, openLine, retreat && index == 0, out point))
                    {
                        var shift = Vector2.ClampMagnitude(threat.velocity * ProjectionTicks, 32f);
                        var projected = threat.position + shift;
                        if (shift.sqrMagnitude < 4f || !openLine(threat.position, projected) ||
                            !Conflict(segment, origin, target, direction, projected, openLine, retreat && index == 0, out point))
                            continue;
#if SLUGCHAT_QA
                        projectedHit = true;
#endif
                    }
                    return new RouteHazardObservation { reason = Blocked, kind = segment.kind, creatureId = threat.id,
#if SLUGCHAT_QA
                        projectedHit = projectedHit, contactPoint = point,
#endif
                        tileX = Mathf.FloorToInt(point.x / 20f), tileY = Mathf.FloorToInt(point.y / 20f),
                        atTick = frame.tick, segmentIndex = index, airborne = Airborne(frame), threatPosition = threat.position };
                }
            }
            return null;
        }

        private static bool Conflict(RouteIntentSegment segment, Vector2 origin, Vector2 target, Vector2 direction,
            Vector2 threat, Func<Vector2, Vector2, bool> openLine, bool retreat, out Vector2 point)
        {
            bool contactOnly = segment.kind == "landing";
            float forward = Vector2.Dot(threat - origin, direction);
            point = contactOnly ? target : origin + direction * Mathf.Clamp(forward, 0f, Vector2.Distance(origin, target));
            if (!contactOnly && segment.kind != "portal" && forward < -4f) return false;
            if (retreat && Vector2.Dot(threat - origin, direction) <= 0 &&
                (target - threat).sqrMagnitude > (origin - threat).sqrMagnitude + 64f) return false;
            float radius = segment.kind == "portal" ? PortalContactRadius : ContactRadius;
            if ((point - threat).sqrMagnitude <= radius * radius && openLine(threat, point)) return true;
            if (segment.kind != "ground" && segment.kind != "landing") return false;
            var upperBody = point + 14f * Vector2.up;
            return (upperBody - threat).sqrMagnitude <= ContactRadius * ContactRadius && openLine(threat, upperBody);
        }

        internal static bool KnownOpenLine(SupportTerrain terrain, Vector2 a, Vector2 b)
        {
            if (terrain == null || terrain.rows == null) return false;
            int samples = Math.Max(1, Mathf.CeilToInt(Vector2.Distance(a, b) / 5f));
            for (int i = 0; i <= samples; i++)
            {
                var p = Vector2.Lerp(a, b, i / (float)samples);
                int x = Mathf.FloorToInt(p.x / 20f) - terrain.minX;
                int y = terrain.maxY - Mathf.FloorToInt(p.y / 20f);
                if (SupportTerrain.GlyphAt(terrain.rows, x, y, outside: '#') == '#') return false;
            }
            return true;
        }

        internal static RouteIntent Toward(Observation frame, string kind, Vector2 target, Vector2? next = null,
            string nextKind = null)
        {
            var start = kind == "ground" ? Foot(frame) : Head(frame);
            var current = Segment(kind, start, target);
            return new RouteIntent { segments = next.HasValue ?
                new[] { current, Segment(nextKind ?? kind, target, next.Value) } : new[] { current } };
        }

        internal static string EdgeKind(Room room, IntVector2 from, IntVector2 to, bool jump)
        {
            if (jump || Math.Abs(to.x - from.x) > 1 || Math.Abs(to.y - from.y) > 1) return "landing";
            if (room.GetTile(from).AnyWater || room.GetTile(to).AnyWater) return "water";
            return from.x == to.x && from.y != to.y ? "climb" : "ground";
        }

        internal static bool Airborne(Observation frame)
        {
            return !frame.grounded && !frame.carried && frame.submersion <= .12f &&
                NativeMotionTracker.Support(frame) == null && frame.bodyMode != "CorridorClimb";
        }

        internal static bool CanFinishAirborne(RouteIntent intent, RouteHazardObservation hazard)
        {
            return hazard != null && hazard.airborne && hazard.segmentIndex == 1 &&
                (intent.segments[0].kind == "air" || intent.segments[0].kind == "landing");
        }

        internal static Command AirSteering(Observation frame, RouteHazardObservation hazard, Room room,
            Rect view, IList<RouteThreat> threats)
        {
            if (!Airborne(frame) || frame.jumpStun != 0 || NativeMovement.EnvironmentDrift(frame)) return null;
            var foot = Foot(frame);
            var at = room.GetTilePosition(foot);
            float best = float.MaxValue;
            Command steering = null;
            Func<Vector2, Vector2, bool> openLine = (a, b) =>
                view.Contains(a) && view.Contains(b) && room.VisualContact(a, b);
            for (int row = at.y; row >= Math.Max(1, at.y - 5); row--)
            {
                float floorY = row * 20f + 8f;
                float drop = foot.y - floorY;
                if (drop < -2f) continue;
                float ticks = (frame.vy + Mathf.Sqrt(frame.vy * frame.vy + 1.8f * Math.Max(0f, drop))) / .9f;
                if (ticks < 1f || ticks > 16f) continue;
                float coastX = foot.x + frame.vx * ticks;
                float reach = Math.Min(32f, 5f + .19f * ticks * ticks);
                int left = Math.Max(1, Mathf.FloorToInt((coastX - reach) / 20f));
                int right = Math.Min(room.TileWidth - 2, Mathf.FloorToInt((coastX + reach) / 20f));
                for (int column = left; column <= right; column++)
                {
                    // Exclude the reported contact and require a currently open both-chunk landing.
                    if (column == hazard.tileX && row == hazard.tileY) continue;
                    var candidate = new IntVector2(column, row);
                    var target = new Vector2(TileCenter(candidate).x, floorY);
                    float correction = target.x - coastX;
                    float score = Math.Abs(correction) + ticks;
                    if (score >= best || Math.Abs(correction) > reach || !view.Contains(target) ||
                        !NativeMovement.Open(room, candidate, tile => view.Contains(room.MiddleOfTile(tile))) ||
                        !NativeMovement.Open(room, new IntVector2(column, row + 1), tile => view.Contains(room.MiddleOfTile(tile))) ||
                        room.GetTile(candidate).AnyWater || room.GetTile(candidate).Terrain == Room.Tile.TerrainType.ShortcutEntrance ||
                        !view.Contains(room.MiddleOfTile(column, row - 1)) ||
                        !NativeMovement.Floor(room, new IntVector2(column, row - 1)) || !openLine(foot, target) ||
                        Find(Toward(frame, "landing", target), frame, threats, openLine) != null) continue;
                    steering = new Command { x = Math.Abs(correction) <= 5f ? 0 : Math.Sign(correction) };
                    best = score;
                }
            }
            return steering;
        }

        internal static RouteIntent Input(Observation frame, Command request, Command input, bool support = false,
            bool advertised = true)
        {
            if (request != null)
            {
                if (advertised && request.routeIntent != null) return request.routeIntent;
                if (request.flatFloor != null)
                    return Toward(frame, "ground", TileCenter(request.flatFloor.toX, request.flatFloor.row));
                if (request.beamAscent != null && request.x == 0 && request.y >= 0 &&
                    Math.Abs(frame.x - TileCenter(request.beamAscent.column, 0).x) <= 22f)
                    return Toward(frame, "climb", TileCenter(request.beamAscent.column, request.beamAscent.targetY));
                if (request.bank.HasValue && request.height.HasValue)
                    return Toward(frame, "landing", new Vector2(request.bank.Value, request.height.Value));
            }
            if (!advertised) return null;
            if (request == null && support && frame.nativeRouteIntent != null) return frame.nativeRouteIntent;
            if (input == null || input.x == 0 && input.y == 0) return null;
            bool swimming = frame.submersion > .12f;
            bool drifting = NativeMovement.EnvironmentDrift(frame);
            bool vertical = swimming || drifting || NativeMovement.OnVerticalBeam(frame) || frame.bodyMode == "CorridorClimb";
            if (input.x == 0 && !vertical) return null;
            string kind = swimming ? "water" : drifting ? "air" : vertical && input.x == 0 ? "climb" :
                Airborne(frame) ? "air" : "ground";
            Vector2 origin = kind == "ground" ? Foot(frame) : Head(frame);
            var target = origin + 34f * new Vector2(input.x, vertical ? input.y : 0).normalized;
            return Toward(frame, kind, target);
        }

        internal static void NativeEdge(Observation frame, Room room, IntVector2 from, IntVector2 to,
            bool jump, IntVector2? next = null, bool nextIsPortal = false)
        {
            frame.nativeRouteIntent = Toward(frame, EdgeKind(room, from, to, jump), room.MiddleOfTile(to),
                next.HasValue ? (Vector2?)room.MiddleOfTile(next.Value) : null,
                next.HasValue ? nextIsPortal ? "portal" : EdgeKind(room, to, next.Value, false) : null);
        }

        internal static RouteHazardObservation FindObserved(RouteIntent intent, Observation frame, Room room,
            Rect view, bool retreat = false)
        {
            return Find(intent, frame, frame.routeThreats,
                (a, b) => view.Contains(a) && view.Contains(b) && room.VisualContact(a, b), retreat);
        }

        internal static bool ClearEscapeEdge(IList<RouteThreat> threats, Room room, IntVector2 from, IntVector2 to,
            Func<Vector2, Vector2, bool> openLine, bool retreat)
        {
            if (threats == null || threats.Count == 0) return true;
            string kind = room.GetTile(to).Terrain == Room.Tile.TerrainType.ShortcutEntrance ?
                "portal" : EdgeKind(room, from, to, false);
            var origin = room.MiddleOfTile(from);
            var target = room.MiddleOfTile(to);
            var direction = (target - origin).normalized;
            var segment = Segment(kind, origin, target);
            foreach (var threat in threats)
            {
                Vector2 ignored;
                if (Conflict(segment, origin, target, direction, threat.position, openLine, retreat, out ignored))
                    return false;
                var shift = Vector2.ClampMagnitude(threat.velocity * ProjectionTicks, 32f);
                var projected = threat.position + shift;
                if (shift.sqrMagnitude >= 4f && openLine(threat.position, projected) &&
                    Conflict(segment, origin, target, direction, projected, openLine, retreat, out ignored))
                    return false;
            }
            return true;
        }
    }

    internal sealed partial class Control
    {
        private RouteHazardObservation routeHazard;
        private RouteHazardObservation routeRecovery;
        private long routeRecoverySupportTick;
        private const int RouteHazardTicks = 10;

        private RouteHazardObservation CheckRoute(Command request, Command input, bool support, long? id = null,
            Func<RouteIntent, bool, RouteHazardObservation> live = null, bool retreat = false, Observation frame = null)
        {
            frame = frame ?? latest;
            if (live == null && (frame.routeThreats == null || frame.routeThreats.Count == 0)) return null;
            var intent = RouteHazards.Input(frame, request, input, support);
            RouteIntent native = null;
            if (request != null)
            {
                if (request.routeIntent != null) native = RouteHazards.Input(frame, request, input, support, false);
            }
            if (intent == null && native == null) return null;
            var terrain = frame.habitat == null ? null : frame.habitat.supportTerrain;
            if (live == null) live = (route, withdrawing) => RouteHazards.Find(route, frame, frame.routeThreats,
                (a, b) => RouteHazards.KnownOpenLine(terrain, a, b), withdrawing);
            var blocked = intent == null ? null : live(intent, retreat);
            bool finishCurrent = RouteHazards.CanFinishAirborne(intent, blocked);
            if (native != null && (blocked == null || finishCurrent))
            {
                var nativeBlock = live(native, retreat);
                if (nativeBlock != null)
                {
                    blocked = nativeBlock;
                    finishCurrent = false;
                }
            }
            if (blocked == null) return null;
            blocked.action = id;
            blocked.finishAirborneEdge = finishCurrent;
            if (frame == latest)
            {
                routeHazard = blocked;
                incidentTimeline.RecordRouteBlock(frame, blocked);
            }
            else frame.routeHazard = blocked;
            return finishCurrent ? null : blocked;
        }

        private Command HoldForRoute(Func<RouteHazardObservation, Command> recover, RouteHazardObservation hazard)
        {
            ArmAirRecovery(hazard);
            if (routeRecovery == null) return RecordInput("idle", RouteHazards.Blocked, consumed = Neutral);
            var steer = recover == null ? null : recover(routeRecovery);
            return RecordInput("route_recovery", steer == null ? "route_air_support_unverified" : "route_air_steering",
                consumed = steer ?? Neutral);
        }

        private void ArmAirRecovery(RouteHazardObservation hazard)
        {
            if (hazard != null && hazard.airborne && !hazard.finishAirborneEdge && routeRecovery == null)
            {
                routeRecovery = hazard;
                routeRecoverySupportTick = 0;
            }
        }

        private bool RouteRecoveryActive()
        {
            return routeRecovery != null &&
                (intent == "rendezvous" ? activeRendezvous == chat.ActiveRendezvous(AgreementSlot) :
#if SLUGCHAT_QA
                    intent != "manual" || owner != 0 && Stopwatch.GetTimestamp() < deadline || huntOrder != null);
#else
                    intent != "manual" || owner != 0 && Stopwatch.GetTimestamp() < deadline);
#endif
        }

        private void ObserveInterruptedRoute(Observation next)
        {
            if (next.epoch != latest.epoch || next.status != "ready" || next.routeHazard != null) return;
            bool maneuverWasRunning = movement != null && (movement.Running || latest.maneuver == null ||
                latest.maneuver.id != activeId || latest.maneuver.status == "running");
            if (action != null && GuardManualRoute(action) && (remaining > 0 || maneuverWasRunning))
            {
                var interrupted = CheckRoute(action, action, false, activeId, frame: next);
                if (interrupted != null)
                {
                    ArmAirRecovery(interrupted);
                    InterruptRoute(next.tick);
                }
            }
        }

        private Reply RefuseOccupiedRoute()
        {
            return new Reply { error = RouteHazards.Blocked, routeHazard = routeHazard };
        }

        private void PublishRouteHazard(Observation next)
        {
            if (routeHazard != null && (next.epoch != latest.epoch || next.slot != latest.slot ||
                next.storySession != latest.storySession || next.status != "ready" ||
                next.tick - routeHazard.atTick > RouteHazardTicks)) routeHazard = null;
            if (routeRecovery != null)
            {
                bool lostScope = next.epoch != latest.epoch || next.slot != latest.slot ||
                    next.storySession != latest.storySession || next.status != "ready" || next.carried ||
                    next.submersion > .12f;
                string support = NativeMotionTracker.Support(next);
                bool supported = support != null && support != "wall" && Math.Abs(next.vy) <= 2f;
                if (!supported) routeRecoverySupportTick = 0;
                else if (routeRecoverySupportTick == 0) routeRecoverySupportTick = next.tick;
                if (lostScope || supported && next.tick - routeRecoverySupportTick >= 2) routeRecovery = null;
            }
            if (next.routeHazard != null)
            {
                routeHazard = next.routeHazard;
                incidentTimeline.RecordRouteBlock(next, routeHazard);
            }
            next.routeHazard = routeHazard;
            next.routeAirRecovery = routeRecovery != null;
        }

        private void ClearRouteHazardOnMovement(Command request)
        {
            if (request.routeIntent != null || request.x != 0 || request.y != 0 || request.jump)
            {
                routeRecovery = null;
                if (routeHazard == null || !routeHazard.finishAirborneEdge || routeHazard.atTick != latest.tick)
                    routeHazard = null;
            }
        }

        private bool GuardManualRoute(Command request)
        {
            return solo || request.avoidDanger || request.routeIntent != null || request.flatFloor != null ||
                request.corridor != null || request.op == "maneuver";
        }

        private void InterruptRoute(long tick)
        {
            primitiveExecutor.Interrupt(RouteHazards.Blocked, tick);
            if (movement != null) movement.Interrupt(RouteHazards.Blocked);
            if (debugDecision != null && debugDecision.id == activeId) debugDecision.ended = true;
            remaining = 0;
        }
    }

    public sealed partial class Plugin
    {
        private RouteHazardObservation VerifyLiveRoute(Player actor, RouteIntent intent, bool retreat)
        {
            ActorView view;
            var frame = LiveRouteFrame(actor, out view);
            if (frame == null) return null;
            var current = view.Room;
            var result = RouteHazards.FindObserved(intent, frame, current, view.Bounds, retreat);
#if SLUGCHAT_QA
            if (intent.riskProbe != null && qaCombatFrameGame != null && current.game == qaCombatFrameGame)
                intent.riskProbe.Capture(actor, frame, result, view);
#endif
            return result;
        }

        private Command RecoverAirRoute(Player actor, RouteHazardObservation hazard)
        {
            ActorView view;
            var frame = LiveRouteFrame(actor, out view);
            if (frame == null) return null;
            frame.vx = actor.mainBodyChunk.vel.x;
            frame.vy = actor.mainBodyChunk.vel.y;
            return RouteHazards.AirSteering(frame, hazard, view.Room, view.Bounds, frame.routeThreats);
        }

        private Observation LiveRouteFrame(Player actor, out ActorView view)
        {
            view = default(ActorView);
            var current = actor.room;
            if (current == null || actor.inShortcut || actor.dead) return null;
            view = RoleView(actor);
            if (view.Room != current) return null;
            var frame = new Observation { tick = tick + 1, x = actor.mainBodyChunk.pos.x, y = actor.mainBodyChunk.pos.y,
                footX = actor.bodyChunks[1].pos.x, footY = actor.bodyChunks[1].pos.y };
            ReadMotion(actor, frame);
            foreach (var layer in current.physicalObjects)
            foreach (var item in layer)
            {
                var creature = item as Creature;
                if (creature == null || creature == actor || creature is Player || creature.dead ||
                    creature.inShortcut || creature.slatedForDeletetion || creature.firstChunk == null ||
                    !view.Contains(current, creature.firstChunk.pos) || !ThreatRelationResolver.IsHostile(creature, actor)) continue;
                RouteHazards.Observe(frame, creature, ItemId(creature), view);
            }
            return frame;
        }
    }
}
