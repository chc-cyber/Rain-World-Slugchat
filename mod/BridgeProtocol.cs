using System;
using System.Collections.Generic;

namespace Slugchat
{
    // Public DTOs are serialized on the socket thread, never inside an input hook.
    public sealed partial class Observation
    {
        public string status = "menu";
        public int slot = 2;
        public long tick, epoch, lastApplied;
        public string room;
        public float x, y, vx, vy;
        // Native samples for choosing the actual supporting chunk; never a wire authority.
        internal int? headContactY, footContactY;
        internal float? headTerrainRadius, footTerrainRadius;
        internal int? headOnSlope, footOnSlope;
        public float submersion, air, footX, footY;
        public float footVx, footVy;
        public float? breathReserve, airRouteX;
        public bool breathSurfacing, breathControl, appliedBreath;
        public float? waterSurface;
        public EnvironmentObservation environment;
        public bool localEncounterPolicySupported = true;
        public bool grounded, carried;
        public string animation;
        public string bodyMode;
        public int? noGrabCounter, timeSinceInCorridorMode;
        public int facing, jumpCharge, runTicks, turnTicks, jumpStun, canJump, mushroomTicks;
        public float adrenaline;
        public bool standing, groundedBoth;
        public bool corridorStableSupport;
        internal bool corridorAtRest;
        internal bool nativeWallContact;
        internal int followWallSide;
        public bool? restReady;
        public int? restCharge;
        public ManeuverReceipt maneuver;
        public NativeMotionReceipt nativeMotion;
        public bool actionScriptsSupported;
        public ActionScriptReceipt actionScript;
        public int food;
        public bool solidLeft, solidRight;
        public float? partnerDx, partnerDy;
        public float? viewLeft, viewBottom, viewRight, viewTop;
        public string viewRoom, viewSource;
        public bool debugRouteEnabled;
        public bool partnerOnScreen;
        public int[] audibleSlots;
        public int? followTargetSlot;
        public RolePeer[] peers;
        public bool canHearPartner;
        public string intent, behavior;
        public long lastMessage, intentMessage, lastHeardMessage;
        public ActorInputReceipt appliedInput;
        public bool appliedInputFinal;
        public bool inputLeaseSupported, motionProfilesSupported, mobileTargetSupported;
        public int groundSettleFrames, beamSettleFrames;
        public InputLeaseReceipt inputLease;
        public MobileTargetReceipt mobileTarget;
        public Passage seenEntry, ownEntry, ownArrival, ownTunnelEntry, ownTunnelArrival;
        public CreatureEmergence[] creatureEmergences;
        public ShelterClosure lastClosure;
        public FoodConsumption lastFoodEaten;
        public string[] heldEdibleIds;
        public HeldItem[] heldItems;
        public bool equipmentPlacementSupported;
        public ItemInteraction[] itemInteractions;
        public string itemPickupCandidate;
        public bool itemPickupCandidateKnown;
        public int? nextThrowHand;
        public string foodPickupCandidate;
        public bool soloAvailable;
        public string soloCampaign;
        public int? soloSaveSlot, soloSeed;
        public bool soloTestAllowed;
        public bool soloMenuContinuation;
        public bool soloCanContinue;
        public bool soloCanAbandon;
        public int soloRestrainedTicks;
        public long soloRestrainedSince;
        internal int? restraintCycle;
        internal int restraintClock;
        public int? soloSettledCycle;
        public long? soloPreviousStorySession;
        public bool soloSettlementWon;
        public bool soloResumeSupported;
        public bool shelterReturnSupported;
        public long? soloContinueId;
        public SoloResumeReceipt cycleLifecycle, soloRebind;
        public CoopSettlementReceipt coopSettlement;
        public long storySession;
        public bool soloSpectatorChatSupported, unifiedChat;
        public GateState gateState;
        public string navigation;
        public SupportNavigation supportNavigation;
        public BeamAscentObservation beamAscent;
        public BeamExitBlock beamExitBlock;
        public bool dryCorridorSupported;
        public bool flatFloorSupported;
        public FlatFloorReceipt flatFloor;
        public DryCorridorObservation dryCorridor;
        public long? dryCorridorAppliedTick;
        public int navX, navY;
        public bool navJump, navToss;
        internal CounterPlan counterPlan;
        internal Creature encounterThreat;
        internal Command encounterAimInput;
        internal Action applyEncounterAim;
        internal Func<CounterReason> verifyEncounterAim;
        internal string tacticalWeaponType;
        internal float? pounceLandingX, pounceLandingY;
        public Habitat habitat;
        public RouteFact[] roomMemory;
        public bool agentDialogue, parallelDialogue;
        public bool rendezvousSupported;
        public RendezvousReceipt rendezvous;
        internal Command rendezvousInput;
        internal long rendezvousPlan;
        internal string rendezvousPhase, rendezvousReason;
        public long pendingMessage;
        public string experience, storyHints, companionGoal;
        public long agreementMessage;
        public long actionRevision, appliedActionRevision, agreementAppliedTick;
        public AgreementReceipt lastAgreement;
        public string agreementText, agreementRoom;
        public float? agreementX, agreementY;
        public Danger danger;
        internal Danger incidentObservedDanger;
        internal bool incidentDangerSampled;
        public RouteHazardObservation routeHazard;
        public bool routeAirRecovery;
        internal List<RouteThreat> routeThreats;
        internal RouteIntent nativeRouteIntent;
        public EscapeObservation escape;
        public CounterDecision counterDecision;
        public CounterObservation counter;
        public ThreatMemoryObservation threatMemory;
        public long dangerGeneration;
        public DefenseInputReceipt defenseFirstInput, defenseFirstMove;
        public int? courage;
        public string tacticalPreference, retreatBias, loadout;
        public bool? rescueEnabled;
        public bool tacticalConfigSupported;
        public bool retreatPickupEnabled;
        public bool equipmentControlSupported;
        public bool toolForageSupported;
        public TacticalObservation tactics;
        public CombatObservation combat;
        public bool combatActionSupported;
        public CombatActionReceipt combatAction;
        internal Command combatInput;
        internal string combatPhase;
        internal long combatActionId;
        internal bool combatYieldToEscape;
        public CaptureObservation capture;
        internal bool captureSelfObserved, incidentBodyChanged;
        internal bool captureAutoVoice;
        public SelfRescueObservation selfRescue;
        public bool dangerWarned, defenseActive;
        public bool? dangerNativeStep;

        internal Observation WithActionRevision(long revision)
        {
            var copy = (Observation)MemberwiseClone();
            copy.actionRevision = revision;
            return copy;
        }
    }

    public sealed class Danger
    {
        internal Danger SearchSnapshot() { return (Danger)MemberwiseClone(); }
        public long episode, lastSeenTick;
        public string creature, creatureId, level, reason;
        public float x, y;
        public bool visible, blocksRoute, beamExitBlocked;
        public string profile;
        public float? dangerWeight, preferredSpacing;
        internal PredatorProfile encounterProfile;
        internal long? urgentAt;
        internal bool openLine;
        internal float approach, witnessedApproach;
    }

    public sealed class DefenseInputReceipt
    {
        public long tick, epoch, generation, episode;
        public int slot, x, y;
        public string room;
        public bool jump, toss;
    }

    public sealed partial class CombatObservation
    {
        public CombatTrajectory trajectory;
        public string partnerId, captorId, choice, itemId, targetId, rescueBlock;
        public bool? partnerHeld, partnerAlive;
        public float? captorX, captorY;
        public int? hand;
    }

    public sealed class Passage
    {
        public string room, kind;
        public int tileX, tileY, inwardX, inwardY;
        public long tick, id, action;
        public bool carried;
        public int inputX, inputY;
    }

    public sealed partial class Landmark
    {
        public PrimitivePlan primitivePlan;
        public string kind, creatureId;
        public bool predator;
        public bool mobile;
        public string itemId;
        public string itemType, weaponMode, combatRole;
        public bool? equipmentPickable;
        public string forageEmbeddedIn;
        public string foodCreatureType;
        public bool? attached;
        public bool? forageAlive, forageGuarded, forageOpen, forageEligible;
        public float? forageFeedX, forageFeedY;
        public int? forageStun;
        public int[][] horizontalBeamTiles;
        public float? x, y;
        public int tileX, tileY, inwardX, inwardY;
        public int moveX, moveY;
        public bool jump, reachable;
        public PortalRouteHint portalRoute;
        public NativeSegmentHint nativeSegment;
        public NavigationDebugPath debugGroundRoute, debugPortalRoute;
        public FoodApproachHint foodApproach, foodAirApproach;
        public NativeSegmentHint foodAirSegment, foodRecovery;
        public int[] guardedApproach;
    }

    public sealed class FoodApproachHint
    {
        public int[] at, beam, landing;
        public int direction;
        public string finish;
        public FoodApproachHint[] alternatives;
    }

    public sealed class NativeSegmentHint
    {
        public string status, reason, firstAction, completion;
        public int[] from, to, fromSupport, toSupport;
        public int[] via, arrival;
        public int[] launchVia, relayTarget;
        public int[] flatWalkTo;
        public bool flatWalkContinues;
        public bool fromFoot;
        public int updates, edgeChecks;
        public float? cost;
        public NavigationDebugPath debugRoute;
    }

    public sealed class PortalRouteHint
    {
        public int x, y, waypointX, waypointY;
        public bool jump, grabBeam, centerShaft;
        public int[] via, arrival;
        public bool entering, complete;
    }

    public sealed class FoodConsumption
    {
        public string itemId, creatureType, room, attribution;
        public long tick, action, epoch, storySession;
        public long? actionTick;
        public int foodBefore, foodAfter, slot;
    }

    public sealed class HeldItem
    {
        public string itemId, itemType, creatureType, carryValue, combatRole;
        public int hand;
        public bool throwable, placementAllowed;
    }

    public sealed class CombatActionReceipt
    {
        public long id, epoch, storySession, tick, dangerGeneration, actionRevision;
        public int slot;
        public string room;
        public string status, phase, reason, detail;
        public string targetId, targetCreature, mode;
        public int throws, hits;
        public bool targetDead, targetStunned;
    }

    public sealed partial class ItemInteraction
    {
        public long id, tick, action, throwId, epoch, storySession;
        public long? counterAttemptId;
        public string kind, itemId, itemType, room, targetId, targetType;
        public int hand, slot;
        public float x, y;
        public int? stunBefore, stunAfter;
        public bool? targetDead, targetAttached, targetOpened;
        public string victimId;
        public bool? victimHeldBefore, victimHeldAfter, victimAliveAfter;
        public string combatChoice, combatTargetId;
    }

    public sealed class ShelterClosure
    {
        public string campaign, room;
        public int saveSlot, seed, cycle, food, foodNeeded, slot;
        public long tick, storySession;
        public bool winConfirmed;
    }

    public sealed partial class Habitat
    {
        public string campaign, region, gateMode;
        public int cycle, karma, foodNeeded, foodMax, rainTicks, saveSlot;
        public int seed, tileX, tileY;
        public string[] tiles;
        public int[][] beamFloors;
        public SupportTerrain supportTerrain;
        public RoomEntity[] entities;
        public bool shelter, gate;
        public bool doorClosing, doorOpening;
        public Landmark[] visible;
    }

    public sealed class RoomEntity
    {
        public string id, type, creature, weaponMode;
        public float x, y, vx, vy;
        public bool held;
        public bool? alive, predator, hostile;
    }

    public sealed class GateState
    {
        public PrimitivePlan primitivePlan;
        public int[] targetTile;
        public string phase;
        public int zone, centerTileX;
        public int? requirement;
        public bool? nativeMeetsRequirement;
        public bool loadingWorld;
    }

    public sealed partial class Command
    {
        internal long nativeCounterId, nativeCounterTick;
        internal long nativeCombatActionId, nativeCombatTick;
        internal int? nativeCombatHand;
        internal string nativeNavigationItem;
        public string op;
        public string mode;
        public int slot;
        public string agentId, agentKey, displayName, agentSource;
        public long agentGeneration;
        public bool gameProcess;
        public string debugSession;
        public DebugRoute debugRoute;
        public BeamAscentHint beamAscent;
        public DryCorridorHint corridor;
        public FlatFloorHint flatFloor;
        public RouteIntent routeIntent;
        public ActorThought[] actorPending;
        public bool actorAssigned;
        public string actorExecutorState;
        public ExecutorIntentDisplay actorExecutorIntent;
        public long? actorExecutorStorySession, actorExecutorEpoch, actorExecutorTick;
        public long epoch, tick;
        public long? chatStorySession;
        public long? dangerGeneration, actionRevision;
        public int? courage;
        public string tacticalPreference;
        public string retreatBias;
        public string loadout;
        public bool? rescueEnabled;
        public long? tacticalStorySession;
        public long? expectedSandboxSessionId;
        public int x, y, frames;
        public bool jump, pickup, toss, avoidDanger;
        public bool continuousInput;
        public ProfiledMotionHint motionProfile;
        public MobileTargetHint mobileTarget;
        public string equipmentPickup, equipmentRecoverFrom, equipmentDropItem, equipmentDropKind;
        public int? equipmentDropHand;
        public string forageThrowItem, forageThrowTarget;
        public string combatTargetId, combatMode;
        public int? combatMaxThrows;
        public string technique;
        public bool boost;
        public int? bank, height;
        public int speaker, target;
        public string text;
        public long after;
        public bool enabled;
        public string expectedCampaign;
        public int? expectedSaveSlot, expectedSeed;
        public long? incidentStorySession, incidentStartTick, incidentEndTick;
        public int? incidentLimit;
        public string incidentStream;
        public long? incidentAfter;
        public long resumeId;
        public bool abandonCycle;
        public long expectedRestrainedSince;
        public long replyTo;
        public long episode;
        public string decision, requestedIntent;
        public string experience, storyHints, goal;
        public ShelterReturnHint shelterReturn;
        public int? rendezvousX, rendezvousY;
        public long supportId;
        public string supportKind;
        public int? supportTileX, supportTileY;
        public ActionScriptStep[] scriptSteps;
        public ActionScriptCondition scriptSuccess;
    }

    public sealed partial class Reply
    {
        public bool ok;
        public int? gamePid;
        public string error;
        public string itemId, creatureId;
        public long id;
        public long? actorEpoch, actorDanger;
        public int? actorSlot;
        public Speech speech;
        public AgreementReceipt agreement;
        public RendezvousReceipt rendezvous;
        public Observation state;
        public Speech[] messages;
        public MenuAgentPresence menuAgent;
        public bool menuSoloRoute;
        public ActionScriptReceipt actionScript;
        public NativeIncidentWindow nativeIncidents;
        public RouteHazardObservation routeHazard;
        public NativeIncidentEventWindow nativeIncidentEvents;
    }

}
