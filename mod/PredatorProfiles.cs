using System;

namespace Slugchat
{
    internal sealed class PredatorProfile
    {
        internal readonly string Name;
        internal readonly float AlertRadius, DangerWeight, PreferredSpacing;
        internal readonly int CourageOffset;
        internal readonly string[] EffectiveWeapons;

        internal PredatorProfile(string name, float alertRadius, float dangerWeight, float preferredSpacing,
            int courageOffset, params string[] weapons)
        {
            Name = name;
            AlertRadius = alertRadius;
            DangerWeight = dangerWeight;
            PreferredSpacing = preferredSpacing;
            CourageOffset = courageOffset;
            EffectiveWeapons = weapons;
        }

        internal bool Accepts(string weapon) { return Array.IndexOf(EffectiveWeapons, weapon) >= 0; }
    }

    internal static class PredatorProfiles
    {
        internal static readonly PredatorProfile Ground = new PredatorProfile("ground", 150f, 1f, 52f, 0, "Spear", "Rock");
        private static readonly PredatorProfile Armored = new PredatorProfile("armored_front", 170f, 1.12f, 58f, 0, "Spear", "Rock");
        private static readonly PredatorProfile Airborne = new PredatorProfile("flying", 195f, 1.2f, 70f, -8, "Spear");
        private static readonly PredatorProfile Aquatic = new PredatorProfile("aquatic", 170f, 1.15f, 64f, -6, "Spear");
        private static readonly PredatorProfile Heavy = new PredatorProfile("high_resistance", 165f, 1.2f, 64f, -8, "Spear");
        private static readonly PredatorProfile LightSensitive = new PredatorProfile("light_sensitive", 145f, .95f, 53f, 0,
            "Spear", "Rock", "FlareBomb");

        internal static PredatorProfile Resolve(Creature creature)
        {
            var template = creature.Template;
            var lizard = creature as Lizard;
            bool shield = lizard != null && lizard.lizardParams.headShieldAngle > 0f;
            // The native flare applies its light effect to these two template capabilities.
            bool lightSensitive = creature is Spider || template.type == CreatureTemplate.Type.BigSpider;
            return Select(template.canFly, template.waterRelationship == CreatureTemplate.WaterRelationship.WaterOnly,
                shield, template.baseStunResistance >= 2f, lightSensitive);
        }

        internal static PredatorProfile Select(bool flies, bool aquatic, bool armored, bool resistant, bool lightSensitive)
        {
            if (lightSensitive) return LightSensitive;
            if (flies) return Airborne;
            if (aquatic) return Aquatic;
            if (armored) return Armored;
            return resistant ? Heavy : Ground;
        }

        internal static PredatorProfile Of(Danger danger)
        {
            return danger == null || danger.encounterProfile == null ? Ground : danger.encounterProfile;
        }
    }
}
