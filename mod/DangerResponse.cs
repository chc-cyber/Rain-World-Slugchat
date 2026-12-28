using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    public sealed partial class Plugin
    {
        private Danger recentDanger { get { return CurrentRole.danger; } set { CurrentRole.danger = value; } }
        private Creature observedPredator { get { return CurrentRole.predator; } set { CurrentRole.predator = value; } }
        private long returningAgreement { get { return CurrentRole.returningAgreement; } set { CurrentRole.returningAgreement = value; } }

        private const float TrackDangerRadius = 320f;

        private Danger LookForDanger(Observation state)
        {
            return ScanRoleDanger(state, body, leader, snapshot, control, entryCue, escapeRun, recentDanger);
        }

        private Danger ScanRoleDanger(Observation state, Player actor, Player partner, Observation previous,
            Control routeControl, Passage witnessed, EscapeRun escape, Danger previousDanger)
        {
            Room current = actor.room;
            Vector2 origin = actor.mainBodyChunk.pos;
            Vector2 route = DangerLevels.Travel(current, actor, state, previous, routeControl, witnessed);
            state.beamAscent = BeamAscent.Observe(current, state, previous, routeControl, position => Visible(current, position));
            Creature captor = ReadCombatPartner(state);
            Creature nearest = null;
            Danger selected = null;
            float best = float.MaxValue;
            foreach (var layer in current.physicalObjects)
            foreach (var item in layer)
            {
                var creature = item as Creature;
                if (creature == null || creature == actor || creature == partner ||
                    creature.inShortcut || creature.slatedForDeletetion || creature.firstChunk == null) continue;
                var position = creature.firstChunk.pos;
                if (!Visible(current, position)) continue;
                string knownId = memoryOfThreats.HasTracks ? ItemId(creature) : null;
                bool? predator = null;
                if (knownId != null && memoryOfThreats.IsTracked(knownId))
                {
                    predator = !creature.dead && ThreatRelationResolver.IsHostile(creature, actor);
                    if (predator.Value) RememberVisibleThreat(creature, knownId, false);
                    else memoryOfThreats.Forget(knownId);
                }
                if (creature.dead || !(predator ?? ThreatRelationResolver.IsHostile(creature, actor))) continue;
                float distance = (position - origin).sqrMagnitude;
                string id = knownId ?? ItemId(creature);
                if (!(creature is Player)) RouteHazards.Observe(state, creature, id, actorView);
                if (distance > TrackDangerRadius * TrackDangerRadius) continue;
                bool rescuable = creature == captor && captor.Consious && distance <= 185f * 185f;
                escape.WitnessBeamExitBlock(state, current, id, position);
                bool inPursuit = escape.Active && id == escape.Threat.creatureId;
                Danger candidate = DangerLevels.Observe(current, actor, state, creature, id,
                    inPursuit ? escape.Threat : previousDanger, route, rescuable);
                bool tracked = creature == observedPredator;
                float radius = inPursuit || tracked || EncounterPolicy.CautionThreat(candidate, routeControl.ConfiguredCourage) ? TrackDangerRadius :
                    candidate.blocksRoute ? 265f : rescuable ? 185f : PredatorProfiles.Of(candidate).AlertRadius;
                if (distance > radius * radius) continue;
                int rank = DangerLevels.Rank(candidate), selectedRank = DangerLevels.Rank(selected);
                float priorityDistance = candidate.beamExitBlocked && rank < 3 ? -2f :
                    rescuable ? Math.Min(distance, 45f * 45f) : inPursuit && rank < 3 ? -1f :
                    distance / PredatorProfiles.Of(candidate).DangerWeight;
                if (rank < selectedRank || rank == selectedRank && priorityDistance >= best) continue;
                nearest = creature; best = priorityDistance; selected = candidate;
            }
            state.encounterThreat = nearest;
            if (nearest != null)
            {
#if SLUGCHAT_QA
                ReadQaCombatTarget(state, nearest as Lizard);
#endif
                observedPredator = nearest;
                RememberVisibleThreat(nearest, selected.creatureId, true);
                return selected;
            }
            if (previousDanger == null || tick - previousDanger.lastSeenTick > 32)
            { observedPredator = null; return null; }
            return DangerLevels.Remember(previousDanger, tick);
        }

        private bool UpdateThreatScan(Observation s)
        {
            CurrentRole.roomHazards.SyncScope(s);
            recentDanger = s.danger = s.incidentObservedDanger = LookForDanger(s);
            s.incidentDangerSampled = true;
            if (recentDanger != null && recentDanger.visible)
                CurrentRole.roomHazards.Record(s.room, tick, DangerLevels.Rank(recentDanger));
            bool hypothesesChanged;
            s.threatMemory = ThreatMemoryObservation.WithEmergences(memoryOfThreats.Review(s.room, tick,
                HasObservedThreatSupport, CanReviewThreatHypothesis, out hypothesesChanged), s);
            var previous = snapshot == null ? null : snapshot.threatMemory;
            hypothesesChanged |= (previous == null ? 0 : previous.latestEmergence) !=
                (s.threatMemory == null ? 0 : s.threatMemory.latestEmergence);
            return hypothesesChanged;
        }

        private bool HandleDanger(Observation s)
        {
            bool authorized = snapshot != null && control.DefendsAgainstDanger;
            if (!authorized) returningAgreement = 0;
            if (UpdateEscape(s, escapeRun, recentDanger, authorized, room, known, returningToShelter: true, driver: control))
            {
                s.danger = escapeRun.Effective(recentDanger);
                if (snapshot.intent == "wait") returningAgreement = snapshot.agreementMessage;
                secondFollow.ResetMotion();
                s.navigation = "danger_hold";
                if (DefendBreath(s, escapeRun)) return true;
                RetreatFromDanger(s);
                if (!escapeRun.Active) return false;
                if (s.escape == null)
                    escapeRun.Publish(s, s.navigation == "danger_hold" ? "blocked" : "executing",
                        s.navigation == "danger_hold" ? "no_supported_next_step" : "following_native_movement");
                if (TryLocalCounter(s, body, room, control)) return true;
                var shot = s.combat != null && s.combat.partnerHeld == true &&
                    s.combat.captorId == escapeRun.Threat.creatureId ? FindRescueThrow(s) : null;
                s.tactics = EvaluateCombatOpportunity(s, shot == null ? null : "rescue");
                if (shot != null && s.tactics != null && s.tactics.selected == "rescue") CommitRescueThrow(s, shot);
                else if (s.combat != null && s.combat.partnerHeld == true)
                {
                    if (s.tactics != null && !s.tactics.activeRescueEnabled)
                        s.combat.rescueBlock = CounterReason.preference_disallows_rescue.ToString();
                    else if (shot != null)
                        s.combat.rescueBlock = s.tactics == null ? "encounter_changed" : s.tactics.reason;
                    else if (s.combat.rescueBlock == null)
                        s.combat.rescueBlock = CounterReason.rescue_target_changed.ToString();
                }
                return true;
            }
            if (TryCautionCounter(s, body, room, control)) return true;
            control.EvaluateTactics(s, null, 0, true);
            escapeRun.Publish(s, null, null);
            if (!authorized || snapshot.intent != "wait") returningAgreement = 0;
            if (returningAgreement == 0) return false;
            if (snapshot.intent != "wait" || snapshot.agreementMessage != returningAgreement ||
                snapshot.agreementRoom != s.room || !snapshot.agreementX.HasValue || !snapshot.agreementY.HasValue)
            { returningAgreement = 0; return false; }
            float dx = snapshot.agreementX.Value - s.x, dy = snapshot.agreementY.Value - s.y;
            if (Math.Abs(dx) < 10 && Math.Abs(dy) < 30 && Math.Abs(s.vx) < 1.6f)
            { returningAgreement = 0; return false; }
            s.navigation = "return_wait";
            var target = room.GetTilePosition(new Vector2(snapshot.agreementX.Value, snapshot.agreementY.Value));
            OfferWaitSupport(s, room, target, returningAgreement);
            control.SetNativeNavigation(s, new NavigationTarget { kind = "point", x = target.x, y = target.y }, "wait");
            return true;
        }

        private TacticalObservation EvaluateCombatOpportunity(Observation s, string opportunity)
        {
            var danger = s.danger;
            float distance = Vector2.Distance(new Vector2(s.x, s.y), new Vector2(danger.x, danger.y));
            float closing = 0;
            if (danger.visible && snapshot.danger != null && snapshot.danger.visible && snapshot.room == s.room &&
                snapshot.danger.episode == danger.episode && tick > snapshot.tick)
            {
                var previous = snapshot.danger;
                float lastDistance = Vector2.Distance(new Vector2(snapshot.x, snapshot.y), new Vector2(previous.x, previous.y));
                closing = Math.Max(0, (lastDistance - distance) / (tick - snapshot.tick));
            }
            int pressure = Mathf.Clamp(Mathf.RoundToInt((155 - distance) * .55f + closing * 8), 0, 100);
            bool urgent = distance < 48 || closing > 7 && distance < 90 ||
                s.habitat != null && s.habitat.campaign != null && s.habitat.rainTicks < 2200;
            if (opportunity != null)
            {
                var foot = room.GetTilePosition(body.bodyChunks[1].pos);
                int retreatX = s.RescueRetreatX;
                urgent |= retreatX == 0 || (danger.x - s.x) * retreatX >= 0 ||
                    !EscapeFloor(foot.x + retreatX, foot.y);
            }
            return control.EvaluateTactics(s, opportunity, pressure, urgent);
        }

        private static bool RockThrowInReach(float dx, float dy)
        {
            float distance = Math.Abs(dx);
            return distance >= 35f && distance <= 120f && Math.Abs(dy) <= 16f;
        }

        private static bool BehindRockThrow(float originX, float otherX, int direction)
        {
            // Keep the entire partner behind the actor, with room for movement
            // while the native input is being processed.
            return (otherX - originX) * direction <= -48f;
        }

        private void RetreatFromDanger(Observation s)
        {
            ContinueEscape(s, escapeRun, room, known, control.ReadShelterReturn(s), recentDanger, control);
        }

        private bool EscapeFloor(int x, int y)
        {
            return x > 0 && x < room.TileWidth - 1 && y > 0 && y < room.TileHeight - 1 &&
                Visible(room, room.MiddleOfTile(x, y)) &&
                !room.GetTile(x, y).Solid && !room.GetTile(x, y).wormGrass &&
                NativeMovement.Floor(room, new IntVector2(x, y - 1));
        }
    }
}
