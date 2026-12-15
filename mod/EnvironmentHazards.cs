using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace Slugchat
{
    public sealed class EnvironmentObservation
    {
        public string[] tags;
        public float? darkness;
        public float gravity, lightValueMultiplier;
        public float? oxygenReserve, windExposure;
        public bool protectLight, preferSurface;
        public int surfaceDirection;
        public string grip;
        internal int driftLookahead, landingLookahead = 4;
        internal bool firmTakeoff;
    }

    internal static class EnvironmentHazards
    {
        private sealed class Profile
        {
            internal readonly string Tag;
            internal readonly float LightValue, Oxygen;
            internal readonly bool ProtectLight;
            internal readonly int DriftLookahead, LandingLookahead;
            internal readonly bool FirmTakeoff;

            internal Profile(string tag, float lightValue = 1f, bool protectLight = false, float oxygen = 0f,
                int driftLookahead = 0, int landingLookahead = 4, bool firmTakeoff = false)
            {
                Tag = tag;
                LightValue = lightValue;
                ProtectLight = protectLight;
                Oxygen = oxygen;
                DriftLookahead = driftLookahead;
                LandingLookahead = landingLookahead;
                FirmTakeoff = firmTakeoff;
            }
        }

        private static readonly Profile Dark = new Profile("dark", 2.2f, true);
        private static readonly Profile Water = new Profile("water", oxygen: .4f);
        private static readonly Profile LethalWater = new Profile("lethal_water", oxygen: .65f);
        private static readonly Profile InvertedWater = new Profile("inverted_water");
        private static readonly Profile ZeroGravity = new Profile("zero_gravity", driftLookahead: 5);
        private static readonly Profile LowGravity = new Profile("low_gravity", landingLookahead: 5);
        private static readonly Profile StrongWind = new Profile("strong_wind", driftLookahead: 7, landingLookahead: 7,
            firmTakeoff: true);
        private static readonly MethodInfo WindOverlap = typeof(WindRect).GetMethod("EstimateOverlap",
            BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(BodyChunk) }, null);

        internal static EnvironmentObservation Observe(Player actor, bool cameraHere)
        {
            Room current = actor.room;
            var origin = actor.mainBodyChunk.pos;
            bool water = current.waterObject != null;
            string grip = actor.animation == Player.AnimationIndex.ZeroGPoleGrab ? "zero_g_pole" : null;
            if (actor.animation == Player.AnimationIndex.VineGrab && actor.vinePos != null &&
                current.climbableVines != null && current.climbableVines.VineCurrentlyClimbable(actor.vinePos)) grip = "vine";
            return Observe(cameraHere ? (float?)current.Darkness(origin) : null, actor.EffectiveRoomGravity, water,
                current.waterInverted, water && current.waterObject.WaterIsLethal, LocalWind(actor), grip);
        }

        // WeatherInertia reads the same tile-local blizzard exposure. A global wind direction alone is
        // also used by particles, so it does not trigger a propulsion constraint.
        private static float? LocalWind(Player actor)
        {
            Room current = actor.room;
            var blizzard = current.blizzardGraphics;
            var at = current.GetTilePosition(actor.mainBodyChunk.pos);
            float? exposure = current.blizzard && blizzard != null ?
                (float?)(blizzard.WindStrength * blizzard.GetBlizzardPixel(at.x, at.y).g) : null;
            if (WindOverlap == null || actor.windAffectiveness <= 0f) return exposure;
            foreach (var obj in current.updateList)
            {
                var wind = obj as WindRect;
                if (wind == null || wind.slatedForDeletetion) continue;
                var data = wind.placedObj.data as PlacedObject.WindData;
                if (data == null || !WindRect.WindAffectsObject(actor, data.affectGroup)) continue;
                float overlap = (float)WindOverlap.Invoke(wind, new object[] { actor.mainBodyChunk });
                float local = Math.Abs(data.velocity) * overlap * actor.windAffectiveness;
                if (local > exposure.GetValueOrDefault()) exposure = local;
            }
            return exposure;
        }

        internal static EnvironmentObservation Observe(float? darkness, float gravity, bool water, bool inverted,
            bool lethal, float? windExposure = null, string grip = null)
        {
            var tags = new List<string>(5);
            var result = new EnvironmentObservation { darkness = darkness, gravity = gravity, lightValueMultiplier = 1f,
                windExposure = windExposure, grip = grip };
            if (darkness > .2f) Apply(result, tags, Dark);
            if (water)
            {
                Apply(result, tags, Water);
                result.surfaceDirection = inverted ? -1 : 1;
                if (inverted) Apply(result, tags, InvertedWater);
                if (lethal) Apply(result, tags, LethalWater);
            }
            if (gravity == 0f) Apply(result, tags, ZeroGravity);
            else if (Math.Abs(gravity) <= .15f) Apply(result, tags, LowGravity);
            if (windExposure >= .5f)
            {
                Apply(result, tags, StrongWind);
                // Strong wind increases braking lead when native free drift is available.
                if (gravity != 0f) result.driftLookahead = 0;
            }
            result.tags = tags.ToArray();
            return result;
        }

        private static void Apply(EnvironmentObservation result, List<string> tags, Profile profile)
        {
            tags.Add(profile.Tag);
            result.lightValueMultiplier *= profile.LightValue;
            result.protectLight |= profile.ProtectLight;
            if (profile.Oxygen > result.oxygenReserve.GetValueOrDefault()) result.oxygenReserve = profile.Oxygen;
            result.preferSurface = result.oxygenReserve.HasValue;
            result.driftLookahead = Math.Max(result.driftLookahead, profile.DriftLookahead);
            result.landingLookahead = Math.Max(result.landingLookahead, profile.LandingLookahead);
            result.firmTakeoff |= profile.FirmTakeoff;
        }

        internal static float BreathReserve(float depth, float horizontal, float observedLoss, float observedRise,
            float minimum)
        {
            float speed = observedRise > .1f ? Mathf.Clamp(observedRise, .65f, 2.1f) : 1.8f;
            float loss = Mathf.Clamp(observedLoss, .0025f, .02f);
            float ticks = depth / speed + horizontal / 1.8f + 16f;
            return Mathf.Clamp(.14f + ticks * loss, minimum, .9f);
        }
    }
}
