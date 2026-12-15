namespace Slugchat
{
    internal static class ThreatRelationResolver
    {
        internal static bool IsHostile(Creature creature, Player actor)
        {
            var lizard = creature as Lizard;
            if (lizard != null)
                return lizard.AI == null || lizard.AI.friendTracker == null || lizard.AI.friendTracker.friend != actor;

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
