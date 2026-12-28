namespace Slugchat
{
    internal static class ThreatRelationResolver
    {
        internal const float NeedleWormHostileTempLike = -.25f;

        internal static bool IsDynamicCreatureHostile(bool hasAi, bool attacking, float? tempLike, bool holdingOffspring,
            bool templateFallback)
        {
            if (!hasAi) return templateFallback;
            if (attacking || holdingOffspring) return true;
            return tempLike.HasValue && tempLike.Value < NeedleWormHostileTempLike;
        }

        internal static bool IsBigNeedleWormHostile(BigNeedleWorm worm, Player actor)
        {
            var ai = worm.BigAI;
            if (ai == null) return IsHostile(worm.Template, actor.Template);
            bool attacking = ai.behavior == NeedleWormAI.Behavior.Attack ||
                worm.chargingAttack > 0f || worm.swishCounter > 0 || worm.attackReady > 0f;
            bool holdingOffspring = false;
            if (actor.grasps != null)
                for (int i = 0; i < actor.grasps.Length; i++)
                {
                    var grasp = actor.grasps[i];
                    if (grasp != null && (grasp.grabbed is SmallNeedleWorm || grasp.grabbed is NeedleEgg))
                    { holdingOffspring = true; break; }
                }
            float? tempLike = null;
            var state = worm.abstractCreature == null ? null : worm.abstractCreature.state;
            if (state != null && state.socialMemory != null && actor.abstractCreature != null)
                tempLike = state.socialMemory.GetTempLike(actor.abstractCreature.ID);
            return IsDynamicCreatureHostile(true, attacking, tempLike, holdingOffspring, false);
        }

        internal static bool IsFriendlyLizard(Creature creature)
        {
            var lizard = creature as Lizard;
            return lizard != null && lizard.AI != null && lizard.AI.friendTracker != null &&
                lizard.AI.friendTracker.friend is Player;
        }

        private static bool IsHostileViolence(ScavengerAI.ViolenceType violence)
        {
            return violence == ScavengerAI.ViolenceType.Lethal ||
                violence == ScavengerAI.ViolenceType.NonLethal;
        }

        internal static bool IsScavengerHostile(Scavenger scav, Player actor)
        {
            if (scav == null || scav.AI == null) return false;
            var ai = scav.AI;
            bool focusingPlayer = ai.focusCreature != null && ai.focusCreature.representedCreature != null &&
                ai.focusCreature.representedCreature.realizedCreature is Player;
            if (focusingPlayer && IsHostileViolence(ai.currentViolenceType))
                return true;
            if (ai.relationshipTracker != null && ai.relationshipTracker.relationships != null)
            {
                for (int i = 0; i < ai.relationshipTracker.relationships.Count; i++)
                {
                    var rel = ai.relationshipTracker.relationships[i];
                    if (rel == null || rel.trackerRep == null || rel.trackerRep.representedCreature == null) continue;
                    var rep = rel.trackerRep.representedCreature;
                    bool isPlayer = rep.realizedCreature is Player || (actor != null && rep == actor.abstractCreature);
                    if (!isPlayer) continue;
                    var t = rel.currentRelationship.type;
                    if (t == CreatureTemplate.Relationship.Type.Eats)
                        return true;
                    if (t == CreatureTemplate.Relationship.Type.Attacks)
                    {
                        var trackState = rel.state as ScavengerAI.ScavengerTrackState;
                        if (trackState == null || IsHostileViolence(trackState.taggedViolenceType))
                            return true;
                    }
                }
            }
            return false;
        }

        internal static bool IsProtectedFriendlyCreature(Creature creature, Player actor)
        {
            if (creature == null) return false;
            if (IsFriendlyLizard(creature)) return true;
            var scav = creature as Scavenger;
            return scav != null && !IsScavengerHostile(scav, actor);
        }

        internal static bool IsHostile(Creature creature, Player actor)
        {
            var lizard = creature as Lizard;
            if (lizard != null)
                return !IsFriendlyLizard(lizard);

            var scav = creature as Scavenger;
            if (scav != null)
                return IsScavengerHostile(scav, actor);

            var needle = creature as BigNeedleWorm;
            if (needle != null && actor != null)
                return IsBigNeedleWormHostile(needle, actor);

            return IsHostile(creature.Template, actor.Template);
        }

        internal static bool IsHostile(CreatureTemplate template, CreatureTemplate player)
        {
            var relation = template.CreatureRelationship(player);
            return template.dangerousToPlayer >= .5f || relation.intensity > 0 &&
                (relation.type == CreatureTemplate.Relationship.Type.Eats || relation.type == CreatureTemplate.Relationship.Type.Attacks);
        }
    }
}
