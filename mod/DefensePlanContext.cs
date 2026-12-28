using System;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    internal sealed class DefensePlanContext
    {
        private readonly Func<IntVector2, IntVector2, bool> allowEdge;
        private readonly Func<Landmark, bool> avoidReturnMouth;
        private readonly Func<RouteThreat, Vector2, Vector2?> nearestThreatPoint;
        private readonly string shelterRoom;
        private readonly IntVector2? shelterMouth;

        internal readonly string RetreatBias;
        internal readonly Vector2? SafeAlly;
        internal readonly PartnerProtection Protection;
        internal readonly bool PreferOverheadCover;
        internal readonly RetreatSample Previous;
        internal readonly Func<Landmark, float?> ReturnPenalty;
        internal readonly Func<Landmark, float> NeighborPenalty;

        internal DefensePlanContext(Func<IntVector2, IntVector2, bool> allowEdge = null,
            Func<Landmark, bool> avoidReturnMouth = null, ShelterReturnHint shelterReturnHint = null,
            string retreatBias = null, Vector2? safeAlly = null, bool preferOverheadCover = false,
            Func<RouteThreat, Vector2, Vector2?> nearestThreatPoint = null, RetreatSample previous = default(RetreatSample),
            Func<Landmark, float?> returnPenalty = null, PartnerProtection protection = null,
            Func<Landmark, float> neighborPenalty = null)
        {
            this.allowEdge = allowEdge;
            Previous = previous;
            ReturnPenalty = returnPenalty;
            NeighborPenalty = neighborPenalty;
            this.avoidReturnMouth = avoidReturnMouth;
            this.nearestThreatPoint = nearestThreatPoint;
            RetreatBias = retreatBias;
            SafeAlly = safeAlly;
            Protection = protection;
            PreferOverheadCover = preferOverheadCover;
            if (shelterReturnHint != null)
            {
                shelterRoom = shelterReturnHint.room;
                shelterMouth = new IntVector2(shelterReturnHint.mouthX, shelterReturnHint.mouthY);
            }
        }

        internal bool AllowEdge(IntVector2 from, IntVector2 to)
        { return allowEdge == null || allowEdge(from, to); }

        internal bool AvoidReturnMouth(Landmark mark)
        { return avoidReturnMouth != null && avoidReturnMouth(mark); }

        internal bool MatchesShelter(Landmark mark, string room = null)
        {
            return mark != null && mark.kind == "exit" && shelterMouth.HasValue &&
                (room == null || room == shelterRoom) && shelterMouth.Value.x == mark.tileX &&
                shelterMouth.Value.y == mark.tileY;
        }

        internal Vector2 ThreatPoint(RouteThreat threat, Vector2 near)
        { return nearestThreatPoint == null ? threat.position : nearestThreatPoint(threat, near) ?? threat.position; }
    }
}
