using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    internal sealed class NativeFoodContinuation
    {
        private ActorInputReceipt pickup;
        private object actorKey, edible;
        private long lastTick;
        private int lastTimer;

        private static bool ActorSource(ActorInputReceipt input)
        {
            return input != null && input.client != 0 && !input.toss &&
                (input.source == "command" || input.source == "action_script" || input.source == "idle" ||
                 input.source == "maneuver" || input.source == "corridor");
        }

        internal static bool Pickup(ActorInputReceipt input)
        { return ActorSource(input) && input.pickupBySource && input.action.GetValueOrDefault() != 0; }

        internal ActorInputReceipt Continue(object actor, object item, ActorInputReceipt input, int timer)
        {
            // GrabUpdate may continue the same bite cycle on released pickup
            // only after its eat counter reaches the native 15-tick window.
            return pickup != null && ActorSource(input) && !input.pickup && timer <= 15 && timer == lastTimer &&
                ReferenceEquals(actorKey, actor) && ReferenceEquals(edible, item) && lastTick + 1 == input.tick &&
                pickup.client == input.client && pickup.revision == input.revision && pickup.epoch == input.epoch &&
                pickup.storySession == input.storySession && pickup.dangerGeneration == input.dangerGeneration &&
                pickup.slot == input.slot && pickup.room == input.room ? pickup : null;
        }

        internal void Advance(object actor, object item, ActorInputReceipt input, int before, int after, bool progressed)
        {
            pickup = item == null || !progressed ? null : Pickup(input) ? input : Continue(actor, item, input, before);
            actorKey = pickup == null ? null : actor;
            edible = pickup == null ? null : item;
            lastTick = pickup == null ? 0 : input.tick;
            lastTimer = after;
        }
    }

    public sealed partial class Plugin
    {
        private Passage entryCue { get { return CurrentRole.seenEntry; } set { CurrentRole.seenEntry = value; } }
        private readonly Dictionary<Player, Passage> pendingPassages = new Dictionary<Player, Passage>();
        private long passageSerial;
        private readonly ShelterClosure[] lastClosures = new ShelterClosure[5];
        private ShelterClosure lastClosure { get { return lastClosures[1]; } }
        private long lastClosureStorySession = -1;
        private readonly FoodConsumption[] observedMeals = new FoodConsumption[5];
        private readonly NativeFoodContinuation[] mealContinuations = new NativeFoodContinuation[5];
        private NativeMeal nativeMeal;
        private static readonly System.Reflection.FieldInfo PickupCandidate = typeof(Player).GetField("pickUpCandidate",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        private Room travelRoom { get { return CurrentRole.travelRoom; } set { CurrentRole.travelRoom = value; } }
        private Habitat habitat { get { return CurrentRole.habitat; } set { CurrentRole.habitat = value; } }
        private HashSet<IntVector2> known { get { return CurrentRole.known; } }
        private bool SurveyTick { get { return tick % 10 == (CurrentRole.number == 1 ? 0 : CurrentRole.number); } }
        private readonly Dictionary<GateKarmaGlyph, int> glyphFrames = new Dictionary<GateKarmaGlyph, int>();
        private Room glyphRoom;

        private void DrawGateGlyph(On.GateKarmaGlyph.orig_DrawSprites orig, GateKarmaGlyph glyph,
            RoomCamera.SpriteLeaser sprite, RoomCamera camera, float timeStacker, Vector2 camPos)
        {
            orig(glyph, sprite, camera, timeStacker, camPos);
            if (glyphRoom != camera.room) { glyphFrames.Clear(); glyphRoom = camera.room; }
            if (sprite.sprites != null && sprite.sprites.Length > 0 && sprite.sprites[0] != null &&
                sprite.sprites[0].isVisible && sprite.sprites[0].alpha > 0.05f)
                glyphFrames[glyph] = Time.frameCount;
        }

        private void ClearRoute()
        {
            travelRoom = null;
            entryCue = null;
            habitat = null;
            known.Clear();
            secondFollow.Reset();
            CurrentRole.recoveringBreath = false;
            recentDanger = null;
            observedPredator = null;
            ClearThreatMemory();
            returningAgreement = 0;
        }

        private ActorView renderView, actorView;
        private Room viewRoom { get { return actorView.Room; } }
        private Rect playerView { get { return actorView.Bounds; } }

        private struct ViewScope : IDisposable
        {
            private readonly Plugin plugin;
            private readonly ActorView previous;

            internal ViewScope(Plugin plugin, ActorView next)
            {
                this.plugin = plugin;
                previous = plugin.actorView;
                plugin.actorView = next;
            }

            public void Dispose() { plugin.actorView = previous; }
        }

        private void RefreshPlayerView(RainWorldGame game)
        {
            var camera = game.cameras != null && game.cameras.Length > 0 ? game.cameras[0] : null;
            renderView = default(ActorView);
            if (camera == null || camera.room == null || Futile.screen == null) return;
            // Use the same on-screen layer transform as the speech bubbles. The
            // game's sprite-culling rectangle extends beyond the actual display.
            var layer = camera.ReturnFContainer("Midground");
            Vector2 min = camera.pos + layer.ScreenToLocal(Vector2.zero);
            Vector2 max = camera.pos + layer.ScreenToLocal(new Vector2(Futile.screen.pixelWidth, Futile.screen.pixelHeight));
            renderView = new ActorView(camera.room, Rect.MinMaxRect(min.x, min.y, max.x, max.y), false);
        }

        private ActorView RoleView(Player actor)
        {
            if (statusGame == null || statusGame.Players == null || statusGame.Players.Count < 2)
                return renderView;
            return ActorView.ForActor(actor);
        }

        private void RecordPlayerView(Player observer, Player partner, Observation state)
        {
            if (viewRoom == null) return;
            state.viewRoom = viewRoom.abstractRoom.name;
            state.viewSource = actorView.IsWholeRoom ? "actor_room" : "camera";
            state.viewLeft = playerView.xMin; state.viewRight = playerView.xMax;
            state.viewBottom = playerView.yMin; state.viewTop = playerView.yMax;
            state.partnerOnScreen = partner != null && !partner.inShortcut &&
                (Visible(partner.room, partner.mainBodyChunk.pos) || Visible(partner.room, partner.bodyChunks[1].pos));
            if (state.partnerOnScreen && observer != null && observer.room == partner.room)
            {
                Vector2 delta = partner.mainBodyChunk.pos - observer.mainBodyChunk.pos;
                state.partnerDx = delta.x;
                state.partnerDy = delta.y;
                if (partner.Consious && !partner.dead && partner.onBack == null &&
                    (partner.grabbedBy == null || partner.grabbedBy.Count == 0))
                    state.nativeRetreatAlly = Visible(partner.room, partner.mainBodyChunk.pos) ?
                        partner.mainBodyChunk.pos : partner.bodyChunks[1].pos;
            }
            if (observer != null && observer.room == viewRoom && observer.Consious && !observer.inShortcut)
                ReadCreatureEmergences(observer, state);
        }

        private bool Visible(Room observedRoom, Vector2 point)
        {
            return actorView.Contains(observedRoom, point);
        }

        private GateState ReadGateState(Player actor)
        {
            Room gateRoom = actor.room;
            RegionGate gate = gateRoom.regionGate;
            if (gate == null || gate.room != gateRoom) return null;
            var players = gateRoom.game.Players;
            var actorEntity = actor.abstractCreature;
            // PlayersInZone is an aggregate, so it represents this actor only in solo.
            if (players == null || players.Count != 1 || players[0] != actorEntity ||
                actorEntity == null || actorEntity.pos.room != gateRoom.abstractRoom.index)
                return null;
            int zone = gate.PlayersInZone();
            if (zone < 0 || zone > 3) return null;
            int center = gateRoom.TileWidth / 2;
            bool onLeft = zone < 2;
            var state = new GateState { phase = gate.mode.value, zone = zone, centerTileX = center,
                loadingWorld = gate.waitingForWorldLoader };
            foreach (var glyph in ObservedGateGlyphs(gateRoom))
            {
                int requirement;
                if ((gateRoom.GetTilePosition(glyph.pos).x < center) != onLeft ||
                    !Int32.TryParse(glyph.requirement.value, out requirement) || requirement < 1)
                    continue;
                state.requirement = requirement;
                if ((zone == 1 || zone == 2) && gate.letThroughDir == onLeft)
                    state.nativeMeetsRequirement = gate.MeetRequirement;
                break;
            }
            ReadGateNavigation(actor, state);
            return state;
        }

        private IEnumerable<GateKarmaGlyph> ObservedGateGlyphs(Room current)
        {
            if (current == null || current.regionGate == null || current != viewRoom) yield break;
            if (actorView.IsWholeRoom)
            {
                var glyphs = current.regionGate.karmaGlyphs;
                if (glyphs != null)
                    foreach (var glyph in glyphs)
                        if (glyph != null && glyph.gate == current.regionGate && glyph.room == current && glyph.requirement != null)
                            yield return glyph;
                yield break;
            }
            foreach (var frame in glyphFrames)
            {
                var glyph = frame.Key;
                if (glyph != null && glyph.gate == current.regionGate && glyph.room == current && glyph.requirement != null &&
                    Time.frameCount - frame.Value <= 2 && Visible(current, glyph.pos))
                    yield return glyph;
            }
        }

        private void EnterPassage(On.Creature.orig_SuckedIntoShortCut orig, Creature creature, IntVector2 tile, bool carried)
        {
            Room origin = creature.room;
            Player actor = creature as Player;
            Passage entry = null;
#if SLUGCHAT_QA
            bool testActor = testBridge != null && actor != null && actor == testPlayer;
            bool cameraAvailable = renderView.Room != null;
            bool mouthOnScreen = false;
#endif
            int witnesses = 0;
            var role = RoleFor(actor);
            var owner = role == null ? null : role.control;
            if (actor != null && origin != null && origin.shortCutsReady &&
                origin.GetTile(tile).Terrain == Room.Tile.TerrainType.ShortcutEntrance)
            {
                var type = origin.shortcutData(tile).shortCutType;
                var mouth = origin.MiddleOfTile(tile);
#if SLUGCHAT_QA
                mouthOnScreen = renderView.Contains(origin, mouth);
#endif
                if (type == ShortcutData.Type.RoomExit || type == ShortcutData.Type.Normal)
                    for (int slot = 1; slot <= 4; slot++)
                    {
                        var candidate = roleSlots[slot];
                        if (candidate == null || candidate.actor == null || candidate.snapshot == null) continue;
                        if (type == ShortcutData.Type.Normal && (candidate.actor.inShortcut ||
                            candidate.snapshot.defenseActive || candidate.snapshot.carried)) continue;
                        if (WitnessedRolePassage(candidate.actor, candidate.snapshot, candidate.control,
                            candidate.partner, actor, origin, mouth)) witnesses |= 1 << slot;
                    }
#if SLUGCHAT_QA
                if (type == ShortcutData.Type.RoomExit && (owner != null || testActor || witnesses != 0) ||
#else
                if (type == ShortcutData.Type.RoomExit && (owner != null || witnesses != 0) ||
#endif
                    type == ShortcutData.Type.Normal && (owner != null || witnesses != 0))
                {
                    var outward = origin.ShorcutEntranceHoleDirection(tile);
                    entry = new Passage { id = ++passageSerial, kind = type == ShortcutData.Type.Normal ? "tunnel" : "exit",
                        room = origin.abstractRoom.name, tick = tick, tileX = tile.x, tileY = tile.y,
                        inwardX = -outward.x, inwardY = -outward.y, carried = carried || actor.onBack != null || actor.grabbedBy.Count != 0,
                        inputX = actor.input[0].x, inputY = actor.input[0].y };
                    if (owner != null) entry.action = owner.AppliedPassageAction;
                }
            }
            orig(creature, tile, carried);
            if (actor == null || !creature.inShortcut) return;
            pendingPassages.Remove(actor);
            if (entry == null) return;
            if (owner != null) pendingPassages[actor] = entry;
            if (!entry.carried)
            {
                for (int slot = 1; slot <= 4; slot++)
                    if ((witnesses & (1 << slot)) != 0)
                    {
                        var witness = roleSlots[slot];
                        witness.seenEntry = entry.kind == "tunnel" ?
                            witness.follow.WitnessTunnel(entry, actor, witness.snapshot) : entry;
                    }
            }
            if (entry.kind == "tunnel")
            {
                if (role != null) { role.tunnelEntry = entry; role.tunnelArrival = null; }
                return;
            }
#if SLUGCHAT_QA
            if (testActor)
            {
                testEntry = entry;
                testEntryOnScreen = cameraAvailable ? (bool?)mouthOnScreen : null;
            }
#endif
            if (role != null) { role.entry = entry; role.arrival = null; }
        }

        private bool WitnessedRolePassage(Player observer, Observation frame, Control route, Player fallback,
            Player traveler, Room origin, Vector2 mouth)
        {
            return observer != null && observer != traveler && observer.room == origin && frame != null &&
                frame.status == "ready" && frame.intent == "follow" &&
                RoleFollowTarget(origin.game, route, fallback) == traveler && RoleView(observer).Contains(origin, mouth);
        }

        private void LeavePassage(On.Creature.orig_SpitOutOfShortCut orig, Creature creature, IntVector2 tile, Room destination, bool eu)
        {
            orig(creature, tile, destination, eu);
            var actor = creature as Player;
            Passage entry;
            if (actor == null || !pendingPassages.TryGetValue(actor, out entry)) return;
            pendingPassages.Remove(actor);
            if (destination == null || (destination.abstractRoom.name == entry.room) != (entry.kind == "tunnel")) return;
            var arrival = new Passage { id = entry.id, kind = entry.kind, action = entry.action, room = destination.abstractRoom.name,
                tileX = tile.x, tileY = tile.y, tick = tick, carried = entry.carried };
            var role = Role(ActorSlot(actor));
            if (role != null && role.lastActor == actor)
            {
                if (entry == role.entry) role.arrival = arrival;
                if (entry == role.tunnelEntry) role.tunnelArrival = arrival;
            }
        }

        private void DoorClosed(On.ShelterDoor.orig_DoorClosed orig, ShelterDoor door)
        {
            var game = door.room.game;
            var candidates = new List<ShelterClosure>();
            if (game.IsStorySession &&
                game.manager.upcomingProcess == null)
            {
                var save = game.GetStorySession.saveState;
                for (int slot = 1; slot <= 4; slot++)
                {
                    var actor = roleSlots[slot].actor;
                    if (actor == null || actor.dead || actor.room != door.room) continue;
                    candidates.Add(new ShelterClosure { room = door.room.abstractRoom.name, campaign = save.saveStateNumber.value,
                        saveSlot = game.rainWorld.options.saveSlot, seed = save.seed, cycle = save.cycleNumber, tick = tick,
                        storySession = storySession, food = actor.FoodInStomach, foodNeeded = actor.slugcatStats.foodToHibernate,
                        slot = slot });
                }
            }
            orig(door);
            if (game.manager.upcomingProcess == ProcessManager.ProcessID.SleepScreen ||
                game.manager.upcomingProcess == ProcessManager.ProcessID.Dream)
            {
                foreach (var candidate in candidates)
                {
                    candidate.winConfirmed = true;
                    lastClosures[candidate.slot] = candidate;
                    lastClosureStorySession = storySession;
                }
            }
        }

        private static bool IsForageFood(Player actor, PhysicalObject item)
        {
            var centipede = item as Centipede;
            if (centipede != null && centipede.dead && centipede.State.meatLeft > 0 && actor.CanEatMeat(centipede))
                return true;
            var edible = item as IPlayerEdible;
            if (edible == null || !edible.Edible || item is SLOracleSwarmer) return false;
            var game = actor.room == null ? null : actor.room.game;
            return game != null && game.IsStorySession
                ? SlugcatStats.NourishmentOfObjectEaten(actor.SlugCatClass, edible) > 0
                : edible.FoodPoints > 0;
        }

        private static string ItemId(PhysicalObject item)
        {
            return item == null || item.abstractPhysicalObject == null ? null : item.abstractPhysicalObject.ID.ToString();
        }

        private void ReadFood(Player actor, Observation obs)
        {
            obs.mobileTargetSupported = false;
            obs.equipmentPlacementSupported = NativeReleaseObject != null;
            var held = new List<string>();
            var items = new List<HeldItem>(actor.grasps.Length);
            for (int hand = 0; hand < actor.grasps.Length; hand++)
            {
                var item = ItemInHand(actor, hand);
                string id = ItemId(item);
                if (id == null) continue;
                bool throwable = CanThrowItem(actor, item);
                var creature = item as Creature;
                bool edible = IsForageFood(actor, item);
                string carryValue = EquipmentCarryValue(item, edible);
                items.Add(new HeldItem { itemId = id, itemType = item.abstractPhysicalObject.type.value,
                    creatureType = creature == null ? null : creature.Template.type.value,
                    hand = hand, throwable = throwable, carryValue = carryValue,
                    combatRole = ItemCatalog.CombatRole(item),
                    placementAllowed = CanPlaceEquipment(actor, item, carryValue) });
                if (throwable && !obs.nextThrowHand.HasValue) obs.nextThrowHand = hand;
                if (edible) held.Add(id);
            }
            obs.heldEdibleIds = held.ToArray();
            obs.heldItems = items.ToArray();
            obs.itemPickupCandidateKnown = PickupCandidate != null;
            var candidate = PickupCandidate == null ? null : PickupCandidate.GetValue(actor) as PhysicalObject;
            if (candidate != null && candidate.firstChunk != null && !candidate.slatedForDeletetion &&
                Visible(candidate.room, candidate.firstChunk.pos))
            {
                obs.itemPickupCandidate = ItemId(candidate);
                if (IsForageFood(actor, candidate)) obs.foodPickupCandidate = obs.itemPickupCandidate;
            }
        }

        private sealed class NativeMeal
        {
            internal readonly Player actor;
            internal readonly PhysicalObject held;
            internal readonly ActorInputReceipt input;
            internal readonly int timer;
            internal PhysicalObject bite;
            internal bool progressed, eaten;

            internal NativeMeal(Player actor, PhysicalObject held, ActorInputReceipt input)
            { this.actor = actor; this.held = held; this.input = input; timer = actor.eatCounter; }
        }

        private static PhysicalObject EdibleInHand(Player actor)
        {
            if (ModManager.MSC && actor.SlugCatClass == MoreSlugcats.MoreSlugcatsEnums.SlugcatStatsName.Spear) return null;
            for (int hand = 0; hand < actor.grasps.Length; hand++)
            {
                var item = ItemInHand(actor, hand);
                var edible = item as IPlayerEdible;
                if (edible != null && edible.Edible) return item;
            }
            return null;
        }

        private void ObserveFoodCountdown(On.Player.orig_GrabUpdate orig, Player actor, bool eu)
        {
            Control route;
            var frame = ItemActor(actor, out route);
            var input = route == null ? null : route.FinalItemInput(frame, tick + 1);
            if (input != null && input.source == "primitive_navigation")
            {
                var keys = route.ConsumedInput;
                if (keys != null && keys.nativeNavigationItem != null)
                {
                    var target = FindNavigationItem(actor, keys.nativeNavigationItem, RoleView(actor));
                    bool window = CanTrackPickup(actor, target);
                    bool rearmed = actor.input.Length > 1 && !actor.input[1].pckp && actor.switchHandsCounter == 0;
                    input = route.ApplyNavigationPickup(input, keys, window, rearmed);
                    actor.input[0].pckp = input.pickup;
                }
            }
            PlaceEquipmentItem(actor, eu, frame, route, input);
            var held = input == null ? null : EdibleInHand(actor);
            if (frame == null || held == null)
            {
                if (frame != null) mealContinuations[frame.slot] = null;
                orig(actor, eu);
                return;
            }
            var previous = nativeMeal;
            var meal = new NativeMeal(actor, held, input);
            nativeMeal = meal;
            try { orig(actor, eu); }
            finally { nativeMeal = previous; }

            var trace = mealContinuations[frame.slot] ?? (mealContinuations[frame.slot] = new NativeFoodContinuation());
            bool retained = !meal.eaten && actor.room != null && actor.room.abstractRoom.name == frame.room &&
                ReferenceEquals(held, EdibleInHand(actor));
            trace.Advance(actor, retained ? held : null, input, meal.timer, actor.eatCounter,
                meal.progressed || actor.eatCounter < meal.timer);
        }

        private void ObserveFoodBite(On.Player.orig_BiteEdibleObject orig, Player actor, bool eu)
        {
            var meal = nativeMeal;
            if (meal == null || meal.actor != actor || !ReferenceEquals(meal.held, EdibleInHand(actor)))
            { orig(actor, eu); return; }
            var edible = (IPlayerEdible)meal.held;
            int before = edible.BitesLeft;
            meal.bite = meal.held;
            try { orig(actor, eu); }
            finally { meal.bite = null; }
            meal.progressed = edible.BitesLeft < before;
        }

        private FoodConsumption ReadRoleFoodEvidence(Player actor, Observation previous, Observation next)
        {
            int slot = ActorSlot(actor);
            if (slot < 1 || slot > 4) return null;
            var receipt = observedMeals[slot];
            if (previous != null && previous.status == next.status && receipt != null &&
                receipt.room == next.room && receipt.epoch == previous.epoch && receipt.storySession == next.storySession)
                return receipt;
            observedMeals[slot] = null;
            if (previous == null || previous.status != next.status) mealContinuations[slot] = null;
            return null;
        }

        private void ClearFoodEvidence()
        {
            Array.Clear(observedMeals, 0, observedMeals.Length);
            Array.Clear(mealContinuations, 0, mealContinuations.Length);
        }

        private void FoodEaten(On.Player.orig_ObjectEaten orig, Player actor, IPlayerEdible edible)
        {
            Control route;
            var observed = ItemActor(actor, out route);
            var item = edible as PhysicalObject;
            string id = observed == null ? null : ItemId(item);
            var creature = edible as Creature;
            var meal = nativeMeal;
            ActorInputReceipt cause = null;
            if (id != null && meal != null && meal.actor == actor && ReferenceEquals(meal.bite, item))
            {
                meal.eaten = true;
                var continuation = mealContinuations[observed.slot];
                cause = NativeFoodContinuation.Pickup(meal.input) ? meal.input :
                    continuation == null ? null : continuation.Continue(actor, item, meal.input, meal.timer);
            }
            int before = id == null ? 0 : actor.FoodInStomach;
            orig(actor, edible);
            if (id != null)
                RecordForageMeal(observed, id, creature == null ? null : creature.Template.type.value, before, actor.FoodInStomach,
                    cause == null ? null : ReferenceEquals(cause, meal.input) ? "applied_pickup" : "native_eat_continuation", cause);
        }

        private void UpdatePerception(RainWorldGame game, Observation obs, bool changed)
        {
            if (changed || travelRoom != room) { ClearRoute(); travelRoom = room; CurrentRole.survey.search = null; }
            control.PrepareObservationEpoch(obs, changed);
            bool surveyed = habitat == null || obs.status == "ready" && snapshot != null && snapshot.status == "transition";
            if (surveyed || SurveyTick && obs.status != "ready") habitat = Survey(game, body, leader, known, obs, false);
            obs.habitat = habitat;
            CurrentRole.roomHazards.SyncScope(obs);
            if (obs.status != "ready")
            {
                escapeRun.Update(obs, null, control.DefendsAgainstDanger, false, false);
                return;
            }
            UpdateBreathPlan(obs, room, snapshot, ref CurrentRole.recoveringBreath);
            if (snapshot == null || snapshot.intent != "follow") entryCue = null;
            bool threatChanged;
            using (FrameProfile.Measure(FrameProfile.Part.Threat)) threatChanged = UpdateThreatScan(obs);
            if (surveyed)
            {
                // The initial habitat is needed during threat observation. Only
                // search after the current threat snapshot has been populated.
                PlanLandmarks(habitat, new List<Landmark>(habitat.visible), body, known, obs);
            }
            else if (SurveyTick || threatChanged || DangerLevels.Rank(obs.danger) >
                DangerLevels.Rank(snapshot == null ? null : snapshot.danger))
                obs.habitat = habitat = Survey(game, body, leader, known, obs);
            else if (habitat.plannerPending)
            {
                // Published observations are immutable. Continue the batch on
                // private copies without replaying the full entity/portal scan.
                FrameProfile.Count(obs.slot, FrameProfile.NavCount.ContinueSurvey);
                var next = habitat.ResumeSurvey();
                PlanLandmarks(next, new List<Landmark>(next.visible), body, known, obs);
                obs.habitat = habitat = next;
            }
            if (UpdateActiveCombat(obs)) return;
#if SLUGCHAT_QA
            var huntOrder = control.CurrentHunt;
            bool nativeDefenseFirst = huntOrder != null && !UsesFixedHuntMotion(huntOrder, obs, body, room, control) &&
                (escapeRun.Active || DangerLevels.IsEmergency(obs.danger));
            if (nativeDefenseFirst)
            {
                ReadHuntCandidates(obs);
                using (FrameProfile.Measure(FrameProfile.Part.Threat))
                    if (HandleDanger(obs)) return;
            }
            if (HandleHunt(obs, body, room, control, snapshot)) return;
            if (!nativeDefenseFirst)
                using (FrameProfile.Measure(FrameProfile.Part.Threat))
                    if (HandleDanger(obs)) return;
#else
            using (FrameProfile.Measure(FrameProfile.Part.Threat))
                if (HandleDanger(obs)) return;
#endif
            var partner = RoleFollowTarget(game, control, leader);
            if (PlanRendezvous(obs, body, partner, room, known, control)) return;
            if (snapshot == null || snapshot.intent != "follow") { secondFollow.Reset(); return; }
            PlanFollow(obs, snapshot, body, partner, room, known, secondFollow, ref CurrentRole.seenEntry);
        }

        private void Route(Observation obs, IntVector2 goal, string reason)
        {
            obs.navigation = reason;
            control.SetNativeNavigation(obs, new NavigationTarget { kind = "point", x = goal.x, y = goal.y }, reason);
        }

        private static bool ThreatAlongLevel(ThreatMemoryObservation threat, IntVector2 from, int direction, int range)
        {
            if (threat == null || direction == 0) return false;
            for (int step = 1; step <= range; step++)
                if (threat.Cost(new IntVector2(from.x + direction * step, from.y)) > 0) return true;
            return false;
        }

        private Habitat Survey(RainWorldGame game, Player body, Player leader, HashSet<IntVector2> known,
            Observation observation, bool plan = true)
        {
            NavigationGeometry.surveys++;
            if (control.NavigationRunning) NavigationGeometry.activeSurveys++;
            using (FrameProfile.Measure(FrameProfile.Part.Survey))
                return SurveyHabitat(game, body, leader, known, observation, plan);
        }

        private Habitat SurveyHabitat(RainWorldGame game, Player body, Player leader, HashSet<IntVector2> known,
            Observation observation, bool plan)
        {
            Room room = body.room;
            var door = room.shelterDoor;
            var h = new Habitat { shelter = room.abstractRoom.shelter, gate = room.abstractRoom.gate,
                gateMode = room.regionGate == null ? null : room.regionGate.mode.value,
                foodMax = body.MaxFoodInStomach, foodNeeded = body.slugcatStats.foodToHibernate,
                doorClosing = door != null && door.IsClosing,
                doorOpening = room == viewRoom && door != null && !door.IsClosing && !door.Broken && door.IsOpening };
            if (game.IsStorySession)
            {
                var save = game.GetStorySession.saveState;
                h.campaign = save.saveStateNumber.value;
                h.saveSlot = game.rainWorld.options.saveSlot;
                h.seed = save.seed;
                h.cycle = save.cycleNumber;
                h.karma = body.Karma;
                h.rainTicks = room.world.rainCycle.TimeUntilRain;
                h.region = room.world.region == null ? null : room.world.region.name;
            }
            var landmarks = new List<Landmark>();
            var entities = new List<RoomEntity>();
            var playerMouths = new HashSet<IntVector2>(TileComparer.Instance);
            var otherMouths = new HashSet<IntVector2>(TileComparer.Instance);
            if (room.regionGate != null)
            {
                foreach (var glyph in ObservedGateGlyphs(room))
                {
                    var tile = room.GetTilePosition(glyph.pos);
                    landmarks.Add(new Landmark { kind = "gate_glyph:" + glyph.requirement.value,
                        tileX = tile.x, tileY = tile.y });
                }
            }
            if (room.shortCutsReady)
                foreach (var sc in room.shortcuts)
                {
                    var tile = sc.StartTile;
                    if (sc.shortCutType != ShortcutData.Type.RoomExit && sc.shortCutType != ShortcutData.Type.Normal)
                    {
                        otherMouths.Add(tile);
                        continue;
                    }
                    var outward = room.ShorcutEntranceHoleDirection(tile);
                    if (!actorView.IsWholeRoom && !Visible(room, room.MiddleOfTile(tile + outward))) continue;
                    playerMouths.Add(tile);
                    var mark = new Landmark { kind = sc.shortCutType == ShortcutData.Type.RoomExit ? "exit" : "tunnel",
                        tileX = tile.x, tileY = tile.y, inwardX = -outward.x, inwardY = -outward.y };
                    var approach = tile + outward;
                    if (mark.kind == "exit" && RoomTravel.EnclosedExitApproach(room, approach, outward, p =>
                        p.x >= 0 && p.x < room.TileWidth && p.y >= 0 && p.y < room.TileHeight &&
                        (known.Contains(p) || Visible(room, room.MiddleOfTile(p)))))
                        mark.guardedApproach = new[] { approach.x, approach.y };
                    landmarks.Add(mark);
                }
            foreach (var layer in room.physicalObjects)
                foreach (var item in layer)
                {
                    var spear = item as Spear;
                    if (item.firstChunk == null || item.room != room || item.slatedForDeletetion) continue;
                    var creature = item as Creature;
                    var oracle = item as Oracle;
                    bool loose = item.grabbedBy.Count == 0;
                    var weapon = item as Weapon;
                    if ((creature == null || !creature.inShortcut) && Visible(room, item.firstChunk.pos))
                    {
                        var chunk = item.firstChunk;
                        bool? hostile = creature == null ? (bool?)null : ThreatRelationResolver.IsHostile(creature, body);
                        entities.Add(new RoomEntity { id = ItemId(item),
                            type = item.abstractPhysicalObject == null ? item.GetType().Name : item.abstractPhysicalObject.type.value,
                            creature = creature == null ? null : creature.Template.type.value,
                            weaponMode = weapon == null ? null : weapon.mode.value,
                            x = chunk.pos.x, y = chunk.pos.y, vx = chunk.vel.x, vy = chunk.vel.y, held = !loose,
                            alive = creature == null ? (bool?)null : !creature.dead,
                            predator = hostile, hostile = hostile });
                    }
                    if (item == body || item == leader) continue;
                    bool food = loose && IsForageFood(body, item);
                    bool foragePrey = loose && CanObserveForagePrey(body, item);
                    var edible = item as IPlayerEdible;
                    bool equipment = loose && OpportunityEquipment(item);
                    bool utility = loose && (equipment || item is Rock || item is Spear ||
                        !food && creature == null && edible != null && edible.Edible);
                    string kind = food ? "food" :
                        item is SLOracleSwarmer ? "story:moon_neuron" :
                        creature != null && !creature.dead ? "creature:" + creature.Template.type.value :
                        oracle != null && oracle.ID == Oracle.OracleID.SL && oracle.health > 0 && room == viewRoom &&
                            room.VisualContact(body.mainBodyChunk.pos, item.firstChunk.pos) ? "story:looks_to_the_moon" :
                        foragePrey ? "forage_prey" : utility ? "item" : null;
                    if (kind == null || !Visible(room, item.firstChunk.pos)) continue;
                    var tile = room.GetTilePosition(item.firstChunk.pos);
                    var mark = new Landmark { kind = kind, tileX = tile.x, tileY = tile.y };
                    mark.mobile = loose && (creature != null && !creature.dead || item.firstChunk.vel.sqrMagnitude >= 4f);
                    if (creature != null && kind != "food")
                    {
                        mark.predator = ThreatRelationResolver.IsHostile(creature, body);
                        mark.creatureId = ItemId(creature);
                        mark.x = item.firstChunk.pos.x;
                        mark.y = item.firstChunk.pos.y;
#if SLUGCHAT_QA
                        var huntTarget = creature as Lizard;
                        if (mark.predator == true && huntTarget != null && huntTarget.Template.type == CreatureTemplate.Type.GreenLizard)
                        {
                            mark.huntStun = huntTarget.stun;
                            mark.huntAnimation = huntTarget.animation.value;
                        }
#endif
                    }
                    if (kind == "food" || kind == "story:moon_neuron" || utility || foragePrey)
                    {
                        mark.itemId = ItemId(item);
                        if ((kind == "food" || kind == "item") && item.firstChunk != null) mark.pickupRadius = item.firstChunk.rad;
                        mark.itemType = item.abstractPhysicalObject == null ? null : item.abstractPhysicalObject.type.value;
                        if (kind == "item")
                        {
                            mark.equipmentPickable = equipment;
                            mark.combatRole = ItemCatalog.CombatRole(item);
                        }
                        if (kind == "food" && creature != null) mark.foodCreatureType = creature.Template.type.value;
                        if (weapon != null) mark.weaponMode = weapon.mode.value;
                        var fruit = item as DangleFruit;
                        if (fruit != null) mark.attached = FruitAttached(fruit);
                        if (spear != null && spear.mode == Weapon.Mode.StuckInWall)
                            mark.horizontalBeamTiles = VisibleSpearBeams(spear);
                        if (spear != null && spear.mode == Weapon.Mode.StuckInCreature)
                        {
                            var corpse = spear.stuckInObject as Creature;
                            if (corpse != null && corpse.dead && SeeItem(room, corpse)) mark.forageEmbeddedIn = ItemId(corpse);
                        }
                        mark.x = item.firstChunk.pos.x;
                        mark.y = item.firstChunk.pos.y;
                        ReadForageTraits(body, item, mark, foragePrey);
                    }
                    landmarks.Add(mark);
                }
            var at = room.GetTilePosition(body.mainBodyChunk.pos);
            var rows = new string[15];
            List<int[]> beamFloors = null;
            for (int y = 0; y < rows.Length; y++)
            {
                var row = new char[25];
                for (int x = 0; x < row.Length; x++)
                {
                    var p = new IntVector2(at.x + x - 12, at.y + 7 - y);
                    var tile = room.GetTile(p);
                    bool near = Math.Abs(p.x - at.x) <= 1 && Math.Abs(p.y - at.y) <= 1;
                    if (!near && !Visible(room, room.MiddleOfTile(p))) { row[x] = '?'; continue; }
                    if (tile.Terrain == Room.Tile.TerrainType.Floor && tile.AnyBeam)
                    {
                        if (beamFloors == null) beamFloors = new List<int[]>();
                        beamFloors.Add(new[] { p.x, p.y });
                    }
                    row[x] = SupportTerrain.TileGlyph(tile, p, playerMouths, otherMouths, false);
                }
                rows[y] = new string(row);
            }
            h.tiles = rows; h.tileX = at.x; h.tileY = at.y;
            if (beamFloors != null) h.beamFloors = beamFloors.ToArray();
            if (room == viewRoom) h.supportTerrain = actorView.IsWholeRoom ?
                SupportTerrain.ReadRoom(room, playerMouths, otherMouths) : SupportTerrain.Read(room, playerView);
            h.visible = landmarks.ToArray();
            if (entities != null) h.entities = entities.ToArray();
            if (plan) PlanLandmarks(h, landmarks, body, known, observation);
            return h;
        }

        private void PlanLandmarks(Habitat h, List<Landmark> landmarks, Player body,
            HashSet<IntVector2> known, Observation observation, SurveyWork work = null)
        {
            var room = body.room;
            var navState = new Observation { status = "ready", room = room.abstractRoom.name, slot = ActorSlot(body), epoch = observation.epoch,
                tick = tick, storySession = storySession, x = body.mainBodyChunk.pos.x, y = body.mainBodyChunk.pos.y,
                footX = body.bodyChunks[1].pos.x, footY = body.bodyChunks[1].pos.y,
                vx = body.mainBodyChunk.vel.x, vy = body.mainBodyChunk.vel.y,
                footVx = body.bodyChunks[1].vel.x, footVy = body.bodyChunks[1].vel.y,
                standing = body.standing, facing = body.flipDirection,
                jumpStun = body.jumpStun, canJump = body.canJump,
                submersion = body.Submersion, heldItems = observation.heldItems,
                corridorStableSupport = observation.corridorStableSupport,
                bodyMode = body.bodyMode.ToString(), animation = body.animation.ToString(),
                physics = PhysicsProfile.Capture(body), habitat = h,
                dangerGeneration = observation.dangerGeneration, danger = observation.danger,
                routeThreats = observation.routeThreats, threatMemory = observation.threatMemory };
            NativeMovement.ReadContacts(body, navState);
            var view = room == viewRoom ? playerView : new Rect();
            FrameProfile.Count(navState.slot, work == null ? FrameProfile.NavCount.Observe : FrameProfile.NavCount.QaObserve);
            NavigationGeometry.Observe(navState, room, known, view, work == null ? observation : null);
            if (work == null) work = CurrentRole.survey;
            if (work.search == null || work.search.state.epoch != observation.epoch)
                work.since = tick;
            var navigation = PrimitivePlanner.BeginBatch(navState, room, known, view)
                .Resume(work.search, NavigationBudget.Current, false);
            if (navigation.grid != null) h.entityVersion = navigation.grid.entities.version;
            var foodPaths = new RoomTravel(room, room.GetTilePosition(body.bodyChunks[1].pos), known, view,
                stayInRoom: true, state: navState, navigation: navigation);
            using (FrameProfile.Measure(FrameProfile.Part.NativeRoutes))
            {
                h.exitsPending = false;
                foreach (var mark in landmarks)
                {
                    if (mark.kind != "exit" && mark.kind != "tunnel") continue;
                    PlanMark(navigation, mark);
                    if (mark.primitivePlan.reason == "waiting_for_planner") h.exitsPending = true;
                }
                SurveyFoodApproaches(room, body, landmarks, foodPaths, new NativeSegmentBudget(),
                    new Dictionary<IntVector2, NativeSegmentHint>());
                foreach (var mark in landmarks)
                {
                    if (mark.kind != "food" && mark.kind != "item" && mark.equipmentPickable != true) continue;
                    PlanMark(navigation, mark);
                }
                h.frontiers = navigation.incomplete ? new RoomFrontier[0] : navigation.Frontiers();
                h.plannerPending = navigation.incomplete;
                h.plannerSince = work.since;
                work.search = navigation.incomplete ? navigation : null;
            }
        }

        private static void PlanMark(PrimitivePlanner.Session navigation, Landmark mark)
        {
            NavigationGeometry.landmarkPlans++;
            mark.primitivePlan = navigation.Plan(new NavigationTarget { kind = mark.kind, id = mark.itemId,
                x = mark.tileX, y = mark.tileY });
            mark.reachable = mark.primitivePlan.status == "complete";
        }

    }
}
