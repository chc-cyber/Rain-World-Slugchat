using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    internal enum ControlOwner
    {
        Idle,
        MenuLock,
        Breath,
        Escape,
        Combat,
        PipeContinuation,
        Companion,
        Lease
    }

    internal struct ActiveCombatRedlineInput
    {
        internal bool breathControl;
        internal bool hasSecondFlankingThreat;
        internal bool targetPointBlank;
        internal bool canFireThisTick;
        internal bool hasUsableWeapon;
        internal bool flightInProgress;
        internal bool threatApproaching;
    }

    internal static class ActiveCombatRedlines
    {
        internal static string ShouldYieldToEscape(ActiveCombatRedlineInput input)
        {
            if (input.breathControl) return "breath_recovery";
            if (input.hasSecondFlankingThreat) return "multi_threat_flank";
            if (input.targetPointBlank && !input.canFireThisTick) return "point_blank_lethal";
            if (!input.hasUsableWeapon && !input.flightInProgress && input.threatApproaching) return "unarmed_threat";
            return null;
        }
    }

    internal sealed class ActiveCombatSession
    {
        internal readonly long id, client, epoch, storySession, startedTick;
        internal readonly int slot, maxThrows;
        internal readonly string room, targetId, mode;
        internal string targetCreature;
        internal string phase = "positioning";
        internal int throws, hits;
        internal bool targetDead, targetStunned, everHit;

        internal Weapon trackedWeapon;
        internal long trackedThrowId, throwStartTick;
        internal long? flightEndedTick;
        internal readonly HashSet<long> throwIds = new HashSet<long>();

        internal int deterStreak;
        internal float lastTargetDist = float.MaxValue;
        internal IntVector2? committedPos;
        internal long lastPlanTick = long.MinValue / 2;
        internal int noPosTicks;
        internal int allyBlockTicks;
        internal int armoredWaitTicks;
        internal string lastDetail;

        internal bool HasActiveFlight
        {
            get { return trackedThrowId != 0; }
        }

        internal ActiveCombatSession(long id, long client, Observation frame,
            string targetId, string targetCreature, string mode, int maxThrows)
        {
            this.id = id;
            this.client = client;
            this.slot = frame.slot;
            this.room = frame.room;
            this.epoch = frame.epoch;
            this.storySession = frame.storySession;
            this.startedTick = frame.tick;
            this.targetId = targetId;
            this.targetCreature = targetCreature;
            this.mode = mode;
            this.maxThrows = maxThrows;
        }
    }

    internal sealed class ActiveCombatController
    {
        internal const int CombatTimeoutTicks = 560; // 14s @ 40Hz (< L1 20s deadline)
        internal const int FlightSettlementMaxTicks = 25;
        internal const int FlightImpactBufferTicks = 3;
        internal const int DeterHoldTicks = 24;
        internal const float DeterSafeDistance = 180f;
        internal const int RepositionCooldownTicks = 20;
        internal const int NoPositionMaxTicks = 20;
        internal const int AllyBlockMaxTicks = 20;
        internal const int ArmoredHeadWaitTicks = 140; // 3.5s @ 40Hz before reporting armored_head_blocked

        private ActiveCombatSession session;
        private CombatActionReceipt lastReceipt;

        internal bool Running { get { return session != null; } }
        internal long ActiveId { get { return session == null ? 0 : session.id; } }
        internal long Client { get { return session == null ? 0 : session.client; } }
        internal ActiveCombatSession Session { get { return session; } }

        internal void Start(long id, long client, Observation frame,
            string targetId, string targetCreature, string mode, int maxThrows)
        {
            session = new ActiveCombatSession(id, client, frame, targetId, targetCreature, mode, maxThrows);
            lastReceipt = Snapshot(session, "running", null, frame.tick, frame.dangerGeneration, frame.actionRevision);
        }

        internal void Finish(string status, string reason, long tick, long dangerGeneration, long actionRevision)
        {
            if (session == null) return;
            lastReceipt = Snapshot(session, status, reason, tick, dangerGeneration, actionRevision);
            session = null;
        }

        internal string ScopeProblem(Observation frame)
        {
            if (session == null) return null;
            if (frame == null || frame.slot != session.slot || frame.room != session.room ||
                frame.epoch != session.epoch || frame.storySession != session.storySession)
                return "scope_changed";
            return null;
        }

        internal bool OwnsFlight(ItemInteraction launch)
        {
            if (session == null || launch == null) return false;
            return launch.slot == session.slot && launch.room == session.room &&
                launch.epoch == session.epoch && launch.storySession == session.storySession &&
                session.throwIds.Contains(launch.throwId);
        }

        internal void RecordThrow(long actionId, Weapon weapon, ItemInteraction receipt, long tick)
        {
            if (session == null || receipt == null || session.id != actionId) return;
            session.throws++;
            session.phase = "throwing";
            session.trackedWeapon = weapon;
            session.trackedThrowId = receipt.throwId;
            session.throwStartTick = tick;
            session.flightEndedTick = null;
            session.throwIds.Add(receipt.throwId);
        }

        internal void RecordHit(ItemInteraction launch, ItemInteraction result)
        {
            if (!OwnsFlight(launch) || result == null) return;
            session.hits++;
            session.everHit = true;
            if (result.targetDead == true) session.targetDead = true;
            if (result.stunAfter.HasValue && result.stunAfter.Value > 0) session.targetStunned = true;
        }

        internal bool IsFlightSettling(Room current, long tick)
        {
            if (session == null || !session.HasActiveFlight) return false;
            var w = session.trackedWeapon;
            bool ended = w == null || w.slatedForDeletetion || w.room != current || w.mode != Weapon.Mode.Thrown;
            if (ended && !session.flightEndedTick.HasValue) session.flightEndedTick = tick;

            bool settled = session.flightEndedTick.HasValue
                ? tick - session.flightEndedTick.Value >= FlightImpactBufferTicks
                : tick - session.throwStartTick >= FlightSettlementMaxTicks;
            if (settled)
            {
                session.trackedWeapon = null;
                session.trackedThrowId = 0;
                session.flightEndedTick = null;
                return false;
            }
            return true;
        }

        internal static string EvaluateStunOutcome(string mode, bool everHit, bool targetStunned,
            int liveStun, int throws, int maxThrows, bool hasUsableWeapon, bool settling)
        {
            bool stunnedNow = liveStun > 0;
            if (mode == "deter" && everHit && stunnedNow)
                return "target_stunned";
            if (!settling && (throws >= maxThrows || !hasUsableWeapon) && (targetStunned || stunnedNow && everHit))
                return "target_stunned";
            return null;
        }

        internal CombatActionReceipt Read(Observation frame)
        {
            if (frame == null) return null;
            if (session != null)
                return Snapshot(session, "running", null, frame.tick, frame.dangerGeneration, frame.actionRevision);
            if (lastReceipt != null && lastReceipt.slot == frame.slot && lastReceipt.room == frame.room &&
                lastReceipt.epoch == frame.epoch && lastReceipt.storySession == frame.storySession)
                return lastReceipt;
            return null;
        }

        private static CombatActionReceipt Snapshot(ActiveCombatSession s, string status, string reason,
            long tick, long dangerGeneration, long actionRevision)
        {
            return new CombatActionReceipt
            {
                id = s.id,
                slot = s.slot,
                room = s.room,
                epoch = s.epoch,
                storySession = s.storySession,
                tick = tick,
                dangerGeneration = dangerGeneration,
                actionRevision = actionRevision,
                status = status,
                phase = s.phase,
                reason = reason,
                detail = s.lastDetail,
                targetId = s.targetId,
                targetCreature = s.targetCreature,
                mode = s.mode,
                throws = s.throws,
                hits = s.hits,
                targetDead = s.targetDead,
                targetStunned = s.targetStunned
            };
        }
    }

    public sealed partial class Plugin
    {
        private static readonly Command NeutralCombatInput = new Command();

        private bool UpdateActiveCombat(Observation obs)
        {
            if (!control.ActiveCombatRunning) return false;
            var session = control.ActiveCombatSession;
            if (session == null) return false;

            string scopeProblem = control.ScopeProblem(obs);
            if (scopeProblem != null)
            {
                control.ExitCombat("interrupted", scopeProblem, obs.tick);
                return false;
            }
            if (obs.tick - session.startedTick >= ActiveCombatController.CombatTimeoutTicks)
            {
                control.ExitCombat("blocked", "combat_timeout", obs.tick);
                return false;
            }

            bool settling = control.IsCombatFlightSettling(room, obs.tick);
            Creature target = FindCreatureById(room, session.targetId);

            if (target != null && (target == body || target == leader || target is Player ||
                ThreatRelationResolver.IsFriendlyLizard(target)))
            {
                control.ExitCombat("blocked", "target_is_ally", obs.tick);
                return false;
            }
            if (target != null && target.Template != null && session.targetCreature == null)
                session.targetCreature = target.Template.type.value;
            if (target != null && target.dead)
            {
                session.targetDead = true;
                control.ExitCombat("succeeded", "target_killed", obs.tick);
                return false;
            }
            if (target != null && session.everHit && target.stun > 0)
                session.targetStunned = true;
            if (target != null && session.mode == "deter" && session.everHit && target.stun > 0)
            {
                control.ExitCombat("succeeded", "target_stunned", obs.tick);
                return false;
            }
            if (target == null || target.slatedForDeletetion || target.room != room || target.inShortcut)
            {
                if (settling)
                {
                    session.phase = "throwing";
                    obs.combatPhase = session.phase;
                    obs.combatActionId = session.id;
                    obs.combatInput = NeutralCombatInput;
                    return true;
                }
                control.ExitCombat("blocked", "target_left_room", obs.tick);
                return false;
            }
            if (target.firstChunk == null || !Visible(room, target.firstChunk.pos))
            {
                if (settling)
                {
                    session.phase = "throwing";
                    obs.combatPhase = session.phase;
                    obs.combatActionId = session.id;
                    obs.combatInput = NeutralCombatInput;
                    return true;
                }
                control.ExitCombat("blocked", "target_not_visible", obs.tick);
                return false;
            }

            float targetDist = Vector2.Distance(body.mainBodyChunk.pos, target.mainBodyChunk.pos);
            bool targetActive = !target.dead && target.stun <= 0 && target.Consious;

            // Deterministic deter check: only after hit/stun recovery, holding distance >= 180f without closing.
            if (session.everHit && targetActive &&
                targetDist >= ActiveCombatController.DeterSafeDistance &&
                targetDist >= session.lastTargetDist - 0.5f)
            {
                session.deterStreak++;
                if (session.deterStreak >= ActiveCombatController.DeterHoldTicks)
                {
                    session.lastTargetDist = targetDist;
                    control.ExitCombat("succeeded", "target_deterred", obs.tick);
                    return false;
                }
            }
            else if (session.everHit)
            {
                session.deterStreak = 0;
            }
            session.lastTargetDist = targetDist;

            int targetDir = target.mainBodyChunk.pos.x >= body.mainBodyChunk.pos.x ? 1 : -1;
            var targetLizard = target as Lizard;
            bool headFacingNow = targetLizard != null && HeadFacesThrow(targetLizard, targetDir);

            CombatWeaponSpec spec;
            int? weaponHand = ItemCatalog.SelectCombatHand(body, session.mode, CanThrowItem, headFacingNow, out spec);
            bool weaponReady = weaponHand.HasValue && WeaponReady(body, room);
            ActiveCombatShot shot = weaponHand.HasValue && spec != null
                ? EvaluateActiveCombatShot(room, body, target, spec, weaponHand.Value)
                : null;
            bool aimReady = shot != null && CounterAimReady(body, shot.direction);
            bool canFireNow = !settling && session.throws < session.maxThrows &&
                weaponReady && shot != null && shot.CanFire && aimReady &&
                (!shot.needsCrouch || !body.standing);

            PredatorProfile targetProfile = PredatorProfiles.Resolve(target);
            bool hasSecondFlank = HasSecondFlankingThreat(room, body, leader, target, session.targetId, obs);
            bool targetHostile = ThreatRelationResolver.IsHostile(target, body);
            bool lizardLungeWindup = false;
            if (targetLizard != null && targetLizard.animation == Lizard.Animation.PrepareToLounge &&
                targetLizard.bodyChunks != null && targetLizard.bodyChunks.Length > 1 && targetLizard.bodyChunks[1] != null)
            {
                Vector2 delta = target.firstChunk.pos - body.mainBodyChunk.pos;
                bool openLine = room.VisualContact(body.mainBodyChunk.pos, target.firstChunk.pos);
                float facingDot = Vector2.Dot((target.firstChunk.pos - targetLizard.bodyChunks[1].pos).normalized, -delta.normalized);
                lizardLungeWindup = DangerLevels.VisibleLungeWindup(true, openLine, targetDist, delta.y, facingDot);
            }
            bool targetDangerUrgent = obs.danger != null && obs.danger.creatureId == session.targetId &&
                (obs.danger.reason == "contact_range" || obs.danger.reason == "visible_lunge_windup" ||
                 obs.danger.reason == "fast_approach" || obs.danger.reason == "teammate_grabbed");
            bool targetPointBlank = targetHostile && targetActive &&
                (targetDist <= targetProfile.PreferredSpacing || lizardLungeWindup || targetDangerUrgent);
            bool threatApproaching = (targetHostile && targetActive &&
                targetDist <= targetProfile.AlertRadius) ||
                DangerLevels.IsEmergency(obs.danger);

            string yieldReason = ActiveCombatRedlines.ShouldYieldToEscape(new ActiveCombatRedlineInput
            {
                breathControl = obs.breathSurfacing && obs.submersion > .1f,
                hasSecondFlankingThreat = hasSecondFlank,
                targetPointBlank = targetPointBlank,
                canFireThisTick = canFireNow,
                hasUsableWeapon = weaponHand.HasValue,
                flightInProgress = settling,
                threatApproaching = threatApproaching
            });
            if (yieldReason != null)
            {
                obs.combatYieldToEscape = true;
                control.ExitCombat("interrupted", "defense_takeover", obs.tick);
                return false;
            }

            if (settling)
            {
                session.phase = "throwing";
                obs.combatPhase = session.phase;
                obs.combatActionId = session.id;
                obs.combatInput = NeutralCombatInput;
                return true;
            }
            string stunFinish = ActiveCombatController.EvaluateStunOutcome(
                session.mode, session.everHit, session.targetStunned,
                target.stun, session.throws, session.maxThrows, weaponHand.HasValue, false);
            if (stunFinish != null)
            {
                session.targetStunned = true;
                control.ExitCombat("succeeded", stunFinish, obs.tick);
                return false;
            }
            if (session.throws >= session.maxThrows)
            {
                control.ExitCombat("blocked", "throws_exhausted", obs.tick);
                return false;
            }
            if (!weaponHand.HasValue || spec == null)
            {
                control.ExitCombat("blocked", "no_usable_weapon", obs.tick);
                return false;
            }

            if (shot != null && shot.CanFire)
            {
                session.noPosTicks = 0;
                session.allyBlockTicks = 0;
                session.armoredWaitTicks = 0;
                session.lastDetail = null;
                session.committedPos = null;
                obs.combatActionId = session.id;
                if (!weaponReady)
                {
                    session.phase = "aiming";
                    obs.combatPhase = session.phase;
                    obs.combatInput = NeutralCombatInput;
                    return true;
                }
                if (shot.needsCrouch && body.standing)
                {
                    session.phase = "aiming";
                    obs.combatPhase = session.phase;
                    obs.combatInput = new Command { x = shot.direction, y = -1 };
                }
                else if (!CounterAimReady(body, shot.direction))
                {
                    session.phase = "aiming";
                    obs.combatPhase = session.phase;
                    obs.combatInput = new Command { x = shot.direction };
                }
                else
                {
                    session.phase = "throwing";
                    obs.combatPhase = session.phase;
                    obs.combatInput = new Command
                    {
                        x = shot.direction,
                        toss = true,
                        nativeCombatActionId = session.id,
                        nativeCombatTick = obs.tick + 1,
                        nativeCombatHand = weaponHand.Value
                    };
                }
                return true;
            }

            if (shot != null && shot.allyBlocked && !shot.outOfRange && !shot.verticalMiss && !shot.noLineOfSight)
            {
                session.allyBlockTicks++;
                session.armoredWaitTicks = 0;
                if (session.allyBlockTicks >= ActiveCombatController.AllyBlockMaxTicks)
                {
                    control.ExitCombat("blocked", "ally_blocks_throw", obs.tick);
                    return false;
                }
                session.phase = "aiming";
                obs.combatPhase = session.phase;
                obs.combatActionId = session.id;
                obs.combatInput = NeutralCombatInput;
                return true;
            }

            if (shot != null && shot.armoredHeadBlocked && !shot.outOfRange && !shot.verticalMiss &&
                !shot.noLineOfSight && !shot.allyBlocked)
            {
                session.allyBlockTicks = 0;
                session.noPosTicks = 0;
                session.armoredWaitTicks++;
                if (session.armoredWaitTicks >= ActiveCombatController.ArmoredHeadWaitTicks)
                {
                    session.lastDetail = FormatCombatDetail(shot, headFacingNow, known, target, body);
                    control.ExitCombat("blocked", "armored_head_blocked", obs.tick);
                    return false;
                }
                session.phase = "spacing";
                obs.combatPhase = session.phase;
                obs.combatActionId = session.id;
                // Keep comfortable spacing on the same side without crossing the predator's jaws.
                if (targetDist < targetProfile.AlertRadius)
                {
                    NavigationTarget backGoal = null;
                    bool reuseBack = session.committedPos.HasValue &&
                        obs.tick - session.lastPlanTick < ActiveCombatController.RepositionCooldownTicks;
                    if (reuseBack)
                    {
                        backGoal = new NavigationTarget
                        {
                            kind = "point",
                            room = obs.room,
                            x = session.committedPos.Value.x,
                            y = session.committedPos.Value.y
                        };
                    }
                    else
                    {
                        backGoal = FindActiveCombatPosition(room, body, target, spec, known, obs,
                            spacingBack: true, desiredMinDist: targetProfile.AlertRadius);
                        session.lastPlanTick = obs.tick;
                        if (backGoal != null) session.committedPos = new IntVector2(backGoal.x, backGoal.y);
                        else session.committedPos = null;
                    }
                    if (backGoal != null)
                    {
                        obs.combatInput = null;
                        control.SetNativeNavigation(obs, backGoal, "combat");
                        return true;
                    }
                }
                session.committedPos = null;
                obs.combatInput = CounterAimReady(body, shot.direction)
                    ? NeutralCombatInput
                    : new Command { x = shot.direction };
                return true;
            }

            session.allyBlockTicks = 0;
            if (!(headFacingNow && spec.blockedByArmoredHead))
                session.armoredWaitTicks = 0;
            NavigationTarget goal = null;
            bool reuseCommitted = session.committedPos.HasValue &&
                obs.tick - session.lastPlanTick < ActiveCombatController.RepositionCooldownTicks;
            if (reuseCommitted)
            {
                goal = new NavigationTarget
                {
                    kind = "point",
                    room = obs.room,
                    x = session.committedPos.Value.x,
                    y = session.committedPos.Value.y
                };
            }
            else
            {
                goal = FindActiveCombatPosition(room, body, target, spec, known, obs);
                session.lastPlanTick = obs.tick;
                if (goal != null) session.committedPos = new IntVector2(goal.x, goal.y);
                else session.committedPos = null;
            }

            if (goal == null && headFacingNow && spec.blockedByArmoredHead)
            {
                NavigationTarget spacingGoal = FindActiveCombatPosition(room, body, target, spec, known, obs,
                    spacingBack: true, desiredMinDist: targetProfile.AlertRadius);
                bool hasCurrentArmored = shot != null && shot.armoredHeadBlocked && !shot.allyBlocked;
                if (spacingGoal != null || hasCurrentArmored)
                {
                    session.noPosTicks = 0;
                    session.armoredWaitTicks++;
                    if (session.armoredWaitTicks >= ActiveCombatController.ArmoredHeadWaitTicks)
                    {
                        session.lastDetail = FormatCombatDetail(shot, headFacingNow, known, target, body);
                        control.ExitCombat("blocked", "armored_head_blocked", obs.tick);
                        return false;
                    }
                    session.phase = "spacing";
                    obs.combatPhase = session.phase;
                    obs.combatActionId = session.id;
                    bool needMove = spacingGoal != null &&
                        (targetDist < targetProfile.AlertRadius || shot == null ||
                         shot.outOfRange || shot.verticalMiss || shot.noLineOfSight);
                    if (needMove)
                    {
                        session.committedPos = new IntVector2(spacingGoal.x, spacingGoal.y);
                        session.lastPlanTick = obs.tick;
                        obs.combatInput = null;
                        control.SetNativeNavigation(obs, spacingGoal, "combat");
                    }
                    else
                    {
                        session.committedPos = null;
                        obs.combatInput = CounterAimReady(body, targetDir)
                            ? NeutralCombatInput
                            : new Command { x = targetDir };
                    }
                    return true;
                }
            }

            if (goal == null)
            {
                session.noPosTicks++;
                if (session.noPosTicks >= ActiveCombatController.NoPositionMaxTicks)
                {
                    session.lastDetail = FormatCombatDetail(shot, headFacingNow, known, target, body);
                    control.ExitCombat("blocked", "no_attack_position", obs.tick);
                    return false;
                }
                session.phase = "positioning";
                obs.combatPhase = session.phase;
                obs.combatActionId = session.id;
                obs.combatInput = NeutralCombatInput;
                return true;
            }

            session.noPosTicks = 0;
            session.phase = "positioning";
            obs.combatPhase = session.phase;
            obs.combatActionId = session.id;
            obs.combatInput = null;
            control.SetNativeNavigation(obs, goal, "combat");
            return true;
        }

        private static string FormatCombatDetail(ActiveCombatShot shot, bool headFacing,
            HashSet<IntVector2> known, Creature target, Player body)
        {
            string shotDetail = shot == null ? "null" : (shot.rejectDetail ?? (shot.CanFire ? "can_fire" : "unknown"));
            float dx = target != null && target.mainBodyChunk != null && body != null && body.mainBodyChunk != null
                ? (float)Math.Round(target.mainBodyChunk.pos.x - body.mainBodyChunk.pos.x, 1) : 0f;
            float dy = target != null && target.mainBodyChunk != null && body != null && body.mainBodyChunk != null
                ? (float)Math.Round(target.mainBodyChunk.pos.y - body.mainBodyChunk.pos.y, 1) : 0f;
            int knownCount = known == null ? 0 : known.Count;
            bool crouchElig = body != null && body.bodyMode == Player.BodyModeIndex.Stand && GroundWeaponContact(body);
            string bm = body != null && body.bodyMode != null ? body.bodyMode.value : "null";
            bool grounded = body != null && body.bodyChunks != null && body.bodyChunks.Length > 1 &&
                body.bodyChunks[1] != null && body.bodyChunks[1].ContactPoint.y < 0;
            return "shot=" + shotDetail + ";headFacing=" + headFacing + ";known=" + knownCount +
                ";dx=" + dx + ";dy=" + dy + ";bm=" + bm + ";g=" + grounded + ";crouchElig=" + crouchElig;
        }

        private Creature FindCreatureById(Room current, string id)
        {
            if (current == null || String.IsNullOrEmpty(id)) return null;
            foreach (var layer in current.physicalObjects)
                foreach (var obj in layer)
                {
                    var creature = obj as Creature;
                    if (creature != null && ItemId(creature) == id) return creature;
                }
            return null;
        }

        private bool HasSecondFlankingThreat(Room current, Player actor, Player partner,
            Creature primaryTarget, string primaryId, Observation obs)
        {
            if (obs.danger != null && obs.danger.visible && !String.IsNullOrEmpty(obs.danger.creatureId) &&
                obs.danger.creatureId != primaryId && DangerLevels.IsEmergency(obs.danger))
                return true;
            if (current == null || actor == null || actor.mainBodyChunk == null) return false;
            var origin = actor.mainBodyChunk.pos;
            foreach (var layer in current.physicalObjects)
                foreach (var obj in layer)
                {
                    var c = obj as Creature;
                    if (c == null || c == actor || c == partner || c == primaryTarget ||
                        c.dead || !c.Consious || c.inShortcut || c.slatedForDeletetion || c.firstChunk == null)
                        continue;
                    if (ItemId(c) == primaryId) continue;
                    if (!Visible(current, c.firstChunk.pos)) continue;
                    if (!ThreatRelationResolver.IsHostile(c, actor)) continue;
                    float alertRadius = PredatorProfiles.Resolve(c).AlertRadius;
                    if ((c.firstChunk.pos - origin).sqrMagnitude <= alertRadius * alertRadius) return true;
                }
            return false;
        }
    }
}
