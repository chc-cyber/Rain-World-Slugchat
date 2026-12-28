using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    internal sealed partial class PrimitiveExecutor
    {
        internal const int MaxLocalReplans = 8, MaxStageReplans = 24;
        private const string BeamTakeoffAlignmentObstructed = "beam_takeoff_alignment_obstructed";
        private const string BeamTakeoffTrajectoryUnreachable = "beam_takeoff_trajectory_unreachable";
        private const float ReplanProgressDistance = 80f;
        private Vector2? lastReplanPosition;
        private readonly List<NavigationEdge> localAvoidEdges = new List<NavigationEdge>();
        internal const int SupportWaitTicks = 40;
        private readonly Dictionary<IntVector2, bool> observedSolids = new Dictionary<IntVector2, bool>();
        private readonly List<IntVector2> beamPathTiles = new List<IntVector2>();
        private string lastSupport;
        private PrimitivePlan plan;
        private PrimitiveNavigationReceipt receipt;
        private bool retreat, launched, detached;
        private bool corridorLipRetried;
        private bool airbornePipeApproach;
        private const int AirbornePipeTicks = 12;
        private int held, settled, activeBeamHold;
        private long stepTick, launchTick, lastTick = -1, graspSinceTick = -1;
        private long progressTick;
        private long platformReleaseTick = -1;
        private long corridorGrabTick = -1;
        private long climbMotionTick = -1;
        private long beamLostTick = -1;
        private long pipeContactGapTick = -1;
        private long walkLandingDeadline = -1;
        private Vector2 climbHead, climbRear;
        private long standingTick = -1;
        private long returnedTick = -1;
        private long floorContactTick = -1;
        private long bodySpanSince = -1;
        private long doorWaitSince = -1, doorPlanTick = -1;
        private long supportWaitSince = -1;
        private float floorContactRearY;
        private float bestDistance = Single.PositiveInfinity;
        private float bestSwingSpeed = Single.PositiveInfinity;
        private Vector2 lastHead, lastRear, lastHeadVelocity, lastRearVelocity;
        private Command lastInput;
        private Player controlledActor;
        private bool pipeContinuation, egressPending, arrivalScopeAdopted, pipeSuctionObserved, nativeExitCleared;
        private IntVector2? targetTile;
        private long targetReplanTick;
        private IntVector2? reachedFrontier;
        private readonly List<IntVector2> exploredFrontiers = new List<IntVector2>();
        private RouteHazardObservation pendingHazard;
        private PrimitiveStep hazardStep;
        private long hazardTick;
        private readonly HashSet<string> attemptedRetreatPickups = new HashSet<string>();
        private long? encounterStart;
        private bool retreatWeaponSearchSuppressed;
        private const int RetreatPickupWindowTicks = 3;
        private bool retreatWeaponWaypointResolved, retreatWeaponWaypointSupported;
        private long retreatPickupWindowSince = -1;
        private Vector2? retreatPickupPoint;
        internal Func<Observation, Room, HashSet<IntVector2>, Rect, NavigationTarget, bool, PrimitivePlan> Planner = PrimitivePlanner.Plan;
        internal Func<Observation, Room, HashSet<IntVector2>, Rect, NavigationTarget, DefensePlanContext, PrimitivePlan>
            DefensePlanner = PrimitivePlanner.PlanDefense;
        internal Func<NavigationTarget, Landmark> SampleTarget;
        internal Func<Player, string, Weapon> RetreatPickupCandidate = Plugin.FindRetreatPickupCandidate;
        internal Func<Landmark[]> SampleRetreatWeapons;
        internal Func<Observation, Room, HashSet<IntVector2>, Rect, NavigationEdge[], PrimitivePlan> EgressPlanner = PrimitivePlanner.PlanEgress;
        internal Func<Observation, Room, HashSet<IntVector2>, Rect, DefensePlanContext, NavigationEdge[], PrimitivePlan>
            DefenseEgressPlanner = PrimitivePlanner.PlanDefenseEgress;

        private PrimitivePlanner.Session activeSearch;
        private long plannerWaitSince = -1;
        private PrimitiveStep pendingFailureStep;
        private string pendingFailureReason;

        private void ResetStep(long tick)
        {
            stepTick = progressTick = tick;
            bestDistance = Single.PositiveInfinity;
            bestSwingSpeed = Single.PositiveInfinity;
            launchTick = 0;
            walkLandingDeadline = platformReleaseTick = beamLostTick = pipeContactGapTick =
                corridorGrabTick = climbMotionTick = graspSinceTick = standingTick = returnedTick = retreatPickupWindowSince = -1;
            retreatPickupPoint = null;
            held = settled = activeBeamHold = 0;
            corridorLipRetried = false;
            launched = detached = pipeSuctionObserved = airbornePipeApproach = false;
            ResetPounceStep();
            if (receipt != null) receipt.phase = "planning";
        }
    }
}
