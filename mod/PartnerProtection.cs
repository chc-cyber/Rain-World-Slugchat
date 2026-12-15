using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    public sealed partial class Observation
    {
        internal Vector2? nativePartnerFoot;
    }

    // One role-local observation. Never retain the partner's Player or follow target.
    internal sealed class PartnerProtection
    {
        internal readonly string reason, partnerId, threatId;
        internal readonly Vector2 point;
        private readonly Vector2? groundedRear;
        internal readonly float clearance;
        internal bool active { get { return reason == "protect_ally" || reason == "rescue_support"; } }

        private PartnerProtection(string reason, Observation s = null, Vector2 point = default(Vector2), float clearance = 0)
        {
            this.reason = reason;
            this.point = point;
            this.clearance = clearance;
            if (s == null) return;
            partnerId = s.combat.partnerId;
            threatId = s.danger.creatureId;
            if (s.combat.partnerHeld == false && !DangerLevels.IsEmergency(s.danger))
                groundedRear = s.nativePartnerFoot;
        }

        internal static PartnerProtection Observe(Observation s, string bias, bool rescue)
        {
            if (bias != "stay_near_ally" || !s.defenseActive) return null;
            var ally = s.combat;
            var danger = s.danger;
            if (!s.partnerOnScreen || !s.partnerDx.HasValue || !s.partnerDy.HasValue ||
                ally == null || ally.partnerId == null || ally.partnerAlive != true)
                return new PartnerProtection("partner_unavailable");
            if (danger == null || !danger.visible || danger.creatureId == null)
                return new PartnerProtection("threat_unseen");
            bool held = ally.partnerHeld == true;
            if (held && !rescue) return new PartnerProtection("rescue_disabled");
            if (held && ally.captorId != danger.creatureId) return new PartnerProtection("other_captor");
            var partner = new Vector2(s.x + s.partnerDx.Value, s.y + s.partnerDy.Value);
            var threat = new Vector2(danger.x, danger.y);
            if (!held && !s.nativeRetreatAlly.HasValue)
                return new PartnerProtection("partner_clear");

            float margin = Mathf.Max(100f, danger.preferredSpacing.GetValueOrDefault() + 40f) +
                Mathf.Max(0f, danger.approach) * 10f;
            if (s.status != "ready" || s.carried || s.breathControl || s.breathSurfacing || s.submersion > .12f ||
                danger.reason == "visible_lunge_windup" || danger.reason == "fast_approach" ||
                danger.reason == "constricted_approach" || danger.reason == "contact_margin" ||
                danger.blocksRoute || danger.beamExitBlocked || danger.profile == "unstoppable_reach" ||
                s.habitat != null && (s.habitat.campaign != null || s.habitat.rainTicks > 0) && s.habitat.rainTicks < 2200 ||
                Mathf.Min(Vector2.Distance(RouteHazards.Head(s), threat), Vector2.Distance(RouteHazards.Foot(s), threat)) < margin)
                return new PartnerProtection("self_preservation");
            if (s.routeThreats != null)
                foreach (var other in s.routeThreats)
                    if (other.id != danger.creatureId && Vector2.Distance(RouteHazards.Head(s), other.position) < 220f)
                        return new PartnerProtection("multiple_threats");
            return new PartnerProtection(held ? "rescue_support" :
                Vector2.Distance(partner, threat) > 150f ? "partner_clear" : "protect_ally", s, partner, margin);
        }

        // Current ground contact only. The other player is not a terrain obstacle.
        internal int CrowdedSide(Observation s)
        {
            if (!groundedRear.HasValue || !s.grounded || s.animation != "None" ||
                DangerLevels.IsEmergency(s.danger) || Mathf.Abs(groundedRear.Value.y - s.footY) > 11f) return 0;
            float dx = groundedRear.Value.x - s.footX;
            if (Mathf.Abs(dx) > 32f || (point.x - s.x) * dx <= 0f) return 0;
            return Math.Sign(dx);
        }

        internal static bool Changed(PrimitivePlan plan, PartnerProtection next)
        {
            var prior = plan.protection;
            if (next == null || !next.active) return plan.protecting;
            return prior == null || prior.reason != next.reason || prior.partnerId != next.partnerId ||
                prior.threatId != next.threatId || plan.protecting && (prior.point - next.point).sqrMagnitude > 100f * 100f;
        }
    }

    internal static partial class PrimitivePlanner
    {
        // Compare only supports already reached by the same search. Preserve the
        // ordinary winner verbatim if none qualifies. Surplus distance beyond a
        // safe buffer has diminishing value when it would break contact.
        private static float ProtectionScore(Session session, PartnerProtection protection, PrimitiveNode node,
            float score, float risk)
        {
            if (node.support != "floor" || risk > 30f) return float.NegativeInfinity;
            var grid = session.grid;
            var point = grid.room.MiddleOfTile(node.tile);
            float gap = Vector2.Distance(point, protection.point);
            float height = Mathf.Abs(point.y - protection.point.y);
            if (gap < 45f || gap > 180f || height > 80f) return float.NegativeInfinity;
            float distance = ThreatDistance(session.latest, session.latestDefense, point);
            if (distance < protection.clearance || InAllyThrowLine(session.latest, point, protection.point))
                return float.NegativeInfinity;
            int ways = 0;
            foreach (var offset in adjacent)
                if (grid.At(node.tile + offset).Count > 0) ways++;
            if (ways < 2) return float.NegativeInfinity;
            // A low wall can screen two actors who are both visible in this view.
            // Keeping contact behind cover is useful, but never certifies a clear shot.
            bool direct = grid.VisualContact(point + Vector2.up * session.physics.bodyLength, protection.point);
            float value = Mathf.Max(0f, (direct ? 180f : 105f) - Mathf.Abs(gap - 100f) - height * 1.5f);
            if (value <= 0f) return float.NegativeInfinity;
            return score - SurplusDistance(distance) + value;
        }

        private static float SurplusDistance(float distance)
        { return Mathf.Clamp(distance - 150f, 0f, 900f) * .85f; }
    }

    internal sealed partial class PrimitiveExecutor
    {
        private ActorInputReceipt partnerWalkInput;
        private long crowdTick;
        private PrimitiveStep crowdStep;
        private string crowdPartner;
        private float crowdStartX;
        private int crowdSamples;

        private bool PartnerStallsWalk(Observation live, PartnerProtection next)
        {
            var step = Step;
            int side = next.CrowdedSide(live);
            var input = partnerWalkInput;
            if (side == 0 || receipt.partnerYielded || !ValidStep(step) || step.kind != "Walk" ||
                step.takeoffTile[1] != step.landingTile[1] ||
                Math.Sign(step.landingTile[0] - step.takeoffTile[0]) != side ||
                input == null || input.tick != live.tick || input.action != receipt.id || input.source != "defense" ||
                input.dangerGeneration != live.dangerGeneration || input.x != side ||
                input.y != 0 || input.jump || input.toss || input.pickup || input.reason != "danger_retreat")
                return false;
            if (crowdStep != step || crowdPartner != next.partnerId || crowdTick + 1 != live.tick ||
                (live.footX - crowdStartX) * side > 3f)
            {
                crowdStep = step;
                crowdPartner = next.partnerId;
                crowdStartX = live.footX;
                crowdSamples = 0;
            }
            crowdTick = live.tick;
            return ++crowdSamples >= 6;
        }

        private string ReconsiderProtection(Observation live, Player actor, Room room, HashSet<IntVector2> seen, Rect view)
        {
            if (plan == null || plan.status != "complete" || receipt.lastReplanTick == live.tick ||
                receipt.protectionReplans >= 2 || receipt.localReplans >= MaxLocalReplans - 1 ||
                receipt.stageReplans >= MaxStageReplans - 1 || EnteringPipe || CommittedFlight || pendingHazard != null ||
                HasPendingRetreatWeapon || live.nativeDefensePlan == null) return null;
            var next = live.nativeDefensePlan.Protection;
            bool occupied = next != null && PartnerStallsWalk(live, next);
            if (!occupied && !PartnerProtection.Changed(plan, next)) return null;
            if (!CanReconsiderRetreat(actor, live, room, seen, view) ||
                live.grounded && live.animation != "None" && !BeamPose(live)) return null;
            receipt.protectionReplans++;
            if (occupied) receipt.partnerYielded = true;
            return occupied ? "partner_walk_occupied" : "partner_protection_changed";
        }
    }
}
