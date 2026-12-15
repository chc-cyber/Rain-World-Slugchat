using System;

namespace Slugchat
{
    public sealed class TacticalObservation
    {
        public int? courage, activeCourage, activeRescueCourage;
        public int pressure;
        public bool activeRescueEnabled;
        public string targetId, selected, activePreference, profile, reason;
    }

    // Holds courage and counter preference for the encounter. Rescue can be enabled during it.
    internal sealed class EncounterPolicy
    {
        private const int MinRescueCourage = 45;
        internal const string NativeDefault = "native_default", EvadeFirst = "evade_first",
            DeterWithRock = "deter_with_rock", SpearCounter = "spear_counter", PrioritizeRescue = "prioritize_rescue";
        private int? configured, active;
        private int slot, preferenceSlot;
        private long epoch, story, episode, preferenceStory;
        private string preference, activePreference, retreatBias, loadout;
        private bool? configuredRescue, activeRescueOverride;
        private string room, creature;

        internal void Reset()
        {
            configured = null;
            preference = retreatBias = loadout = null;
            configuredRescue = null;
            ClearEncounter();
        }

        private void ClearEncounter()
        {
            episode = 0;
            room = creature = null;
            activeRescueOverride = null;
        }

        internal void SetCourage(int value, Observation frame)
        {
            if (configured == null && DangerLevels.IsEmergency(frame.danger) && !SameEncounter(frame)) Begin(frame, null);
            configured = value;
        }
        internal int? Courage { get { return configured; } }

        internal static bool ValidPreference(string value)
        {
            return value == NativeDefault || value == EvadeFirst || value == DeterWithRock ||
                value == SpearCounter || value == PrioritizeRescue;
        }

        internal static bool ValidLoadout(string value)
        {
            return value == "light" || value == "deter" || value == "armed";
        }

        internal void SetPreference(Observation frame, string value, string bias = null, bool? rescue = null,
            string newLoadout = null)
        {
            if (!PreferenceScope(frame))
            {
                preference = retreatBias = loadout = null;
                configuredRescue = null;
            }
            if (value != null) preference = value;
            if (bias != null) retreatBias = bias;
            if (newLoadout != null) loadout = newLoadout;
            if (rescue.HasValue) configuredRescue = rescue;
            if (rescue == true && SameEncounter(frame)) activeRescueOverride = true;
            preferenceSlot = frame.slot;
            preferenceStory = frame.storySession;
        }

        private bool PreferenceScope(Observation frame)
        { return preferenceSlot == frame.slot && preferenceStory == frame.storySession; }

        internal string RetreatBias(Observation frame)
        {
            return PreferenceScope(frame) ? retreatBias : null;
        }

        internal bool RetreatPickupEnabled(Observation frame)
        {
            var configuredLoadout = Loadout(frame);
            return configuredLoadout == "deter" || configuredLoadout == "armed";
        }

        internal string Loadout(Observation frame)
        { return PreferenceScope(frame) ? loadout : null; }

        internal string Preference(Observation frame)
        {
            return PreferenceScope(frame) ? preference ?? NativeDefault : NativeDefault;
        }

        internal bool ExplicitRescueEnabled(Observation frame)
        { return (SameEncounter(frame) ? activeRescueOverride : RescueOverride(frame)) == true; }

        internal bool? RescueOverride(Observation frame)
        { return PreferenceScope(frame) ? configuredRescue : null; }

        private bool ActiveRescueEnabled
        { get { return activeRescueOverride ?? (activePreference == PrioritizeRescue); } }

        private int ActiveRescueCourage
        {
            get
            {
                int courage = active ?? 60;
                return activeRescueOverride == true ? Math.Max(courage, MinRescueCourage) : courage;
            }
        }

        private bool SameEncounter(Observation frame)
        {
            return frame.danger != null && frame.danger.episode == episode && frame.danger.creatureId == creature &&
                frame.slot == slot && frame.storySession == story && frame.room == room && frame.epoch == epoch;
        }

        private void Begin(Observation frame, int? value)
        {
            ClearEncounter();
            episode = frame.danger.episode;
            creature = frame.danger.creatureId;
            room = frame.room;
            slot = frame.slot;
            story = frame.storySession;
            epoch = frame.epoch;
            active = value;
            activePreference = Preference(frame);
            activeRescueOverride = RescueOverride(frame);
        }

        internal CounterReason CounterPolicyBlock(Observation frame, string weapon, int rawPressure)
        {
            if (!CounterThreat(frame)) return CounterReason.not_emergency;
            if (!frame.danger.visible) return CounterReason.target_not_visible;
            if (frame.status != "ready") return CounterReason.actor_not_ready;
            if (!SameEncounter(frame)) Begin(frame, configured);
            var profile = PredatorProfiles.Of(frame.danger);
            int courage = active ?? (activePreference == NativeDefault ? 0 : 60);
            if (!profile.Accepts(weapon)) return CounterReason.weapon_ineffective;
            if (rawPressure >= CounterPressureLimit(courage, profile)) return CounterReason.pressure_exceeds_courage;
            switch (activePreference)
            {
                case PrioritizeRescue:
                case NativeDefault: return CounterReason.none;
                case DeterWithRock: return weapon == "Rock" ? CounterReason.none : CounterReason.preference_weapon_mismatch;
                case SpearCounter: return weapon == "Spear" || weapon == "Rock" && !HasThrowableSpear(frame) ?
                    CounterReason.none : CounterReason.preference_weapon_mismatch;
                default: return CounterReason.preference_disallows_counter;
            }
        }

        private static bool HasThrowableSpear(Observation frame)
        {
            return frame.heldItems != null && Array.Exists(frame.heldItems, item => item.throwable && item.itemType == "Spear");
        }

        internal bool CounterThreat(Observation frame)
        {
            if (DangerLevels.IsEmergency(frame.danger)) return true;
            var danger = frame.incidentObservedDanger ?? frame.danger;
            int courage = SameEncounter(frame) ? active.GetValueOrDefault() : configured.GetValueOrDefault();
            return frame.danger != null && danger != null && danger.creatureId == frame.danger.creatureId &&
                CautionThreat(danger, courage);
        }

        internal static bool CautionThreat(Danger danger, int courage)
        {
            return courage >= 80 && danger != null && danger.visible && danger.level == DangerLevels.Caution &&
                danger.openLine && danger.approach > 1.1f;
        }

        internal static float CounterPressureLimit(int courage, PredatorProfile profile)
        {
            return 1.08f * courage * (1f + profile.CourageOffset / 100f);
        }

        private CounterReason TacticalBlock(Observation frame, string candidate, int pressure)
        {
            if (candidate == "rescue")
            {
                if (!ActiveRescueEnabled) return CounterReason.preference_disallows_rescue;
                return ActiveRescueCourage >= MinRescueCourage ? CounterReason.none : CounterReason.courage_below_rescue_minimum;
            }
            return candidate == "face" || candidate == "counter" ?
                CounterPolicyBlock(frame, frame.tacticalWeaponType, pressure) : CounterReason.no_tactical_candidate;
        }

        internal TacticalObservation Evaluate(Observation frame, string candidate, int pressure, bool forcedRetreat)
        {
            var danger = frame.danger;
            if (!CounterThreat(frame) || frame.status != "ready")
            {
                ClearEncounter();
                return null;
            }

            if (!SameEncounter(frame)) Begin(frame, configured);
            var reason = forcedRetreat ? CounterReason.forced_retreat : !danger.visible ? CounterReason.target_not_visible :
                TacticalBlock(frame, candidate, pressure);
            return new TacticalObservation { courage = configured, activeCourage = active, pressure = pressure,
                activeRescueCourage = ActiveRescueEnabled ? (int?)ActiveRescueCourage : null,
                targetId = creature, selected = reason == CounterReason.none ? candidate : "retreat",
                reason = reason == CounterReason.none ? null : reason.ToString(),
                activePreference = activePreference, activeRescueEnabled = ActiveRescueEnabled, profile = danger.profile };
        }

        internal CounterReason CommitBlock(Observation frame, string requested)
        {
            if (!SameEncounter(frame)) return CounterReason.encounter_changed;
            return frame.tactics == null || frame.tactics.selected != requested ? CounterReason.tactic_not_selected :
                TacticalBlock(frame, requested, frame.tactics.pressure);
        }
    }
}
