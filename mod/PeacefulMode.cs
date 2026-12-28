using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Slugchat
{
    public sealed partial class Plugin
    {
        private bool peacefulMode;
        private readonly ConditionalWeakTable<World, object> peacefulWorlds = new ConditionalWeakTable<World, object>();

        private void EnablePeacefulMode(string[] args)
        {
            peacefulMode = Array.IndexOf(args, "-slugchat-peaceful") >= 0;
            if (!peacefulMode) return;
            On.WorldLoader.ReturnWorld += FilterPeacefulPopulation;
            On.Room.PlaceQuantifiedCreaturesInRoom += PlacePeacefulQuantifiedCreatures;
            On.World.MoveQuantifiedCreatureFromAbstractRoom += MovePeacefulQuantifiedCreature;
            Logger.LogInfo("Peaceful debug mode enabled for natural story populations.");
        }

        private void DisablePeacefulMode()
        {
            if (!peacefulMode) return;
            On.WorldLoader.ReturnWorld -= FilterPeacefulPopulation;
            On.Room.PlaceQuantifiedCreaturesInRoom -= PlacePeacefulQuantifiedCreatures;
            On.World.MoveQuantifiedCreatureFromAbstractRoom -= MovePeacefulQuantifiedCreature;
            peacefulMode = false;
        }

        private World FilterPeacefulPopulation(On.WorldLoader.orig_ReturnWorld orig, WorldLoader loader)
        {
            World loaded = orig(loader);
            object ignored;
            if (loaded == null || loaded.game == null || !loaded.game.IsStorySession ||
                peacefulWorlds.TryGetValue(loaded, out ignored)) return loaded;

            peacefulWorlds.Add(loaded, new object());
            int removed = 0;
            foreach (AbstractRoom area in loaded.abstractRooms)
            {
                removed += RemoveUnrealizedHostiles(area, area.entities);
                removed += RemoveUnrealizedHostiles(area, area.entitiesInDens);
            }
            Logger.LogInfo("Peaceful debug mode filtered " + removed + " hostile creatures from " + loaded.name + ".");
            return loaded;
        }

        private static int RemoveUnrealizedHostiles(AbstractRoom area, List<AbstractWorldEntity> entities)
        {
            if (entities == null) return 0;
            int removed = 0;
            for (int i = entities.Count - 1; i >= 0; i--)
            {
                var creature = entities[i] as AbstractCreature;
                if (creature == null || creature.realizedCreature != null ||
                    !NaturalHostile(creature.creatureTemplate)) continue;
                area.RemoveEntity(creature);
                removed++;
            }
            return removed;
        }

        private void PlacePeacefulQuantifiedCreatures(On.Room.orig_PlaceQuantifiedCreaturesInRoom orig,
            Room current, CreatureTemplate.Type type)
        {
            if (!current.game.IsStorySession || !NaturalHostile(StaticWorld.GetCreatureTemplate(type)))
                orig(current, type);
        }

        private void MovePeacefulQuantifiedCreature(On.World.orig_MoveQuantifiedCreatureFromAbstractRoom orig,
            World current, CreatureTemplate.Type type, AbstractRoom from, AbstractRoom to)
        {
            if (current.game == null || !current.game.IsStorySession || !NaturalHostile(StaticWorld.GetCreatureTemplate(type)))
                orig(current, type, from, to);
        }

        internal static bool NaturalHostile(CreatureTemplate template)
        {
            if (template == null || template.type == CreatureTemplate.Type.Slugcat) return false;
            return template.TopAncestor().type == CreatureTemplate.Type.LizardTemplate ||
                ThreatRelationResolver.IsHostile(template, StaticWorld.GetCreatureTemplate(CreatureTemplate.Type.Slugcat));
        }
    }
}
