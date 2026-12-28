using System;
using BepInEx;
using UnityEngine;

namespace Slugchat
{
    [BepInPlugin("slugchat", "Slugchat", "0.4.10")]
    public sealed partial class Plugin : BaseUnityPlugin
    {
        private Bridge bridge;
        private long tick;
        private long storySession;
        private RainWorldGame sandboxGame;
        private World sandboxWorld;
        private long sandboxSessionSerial;
        private string sandboxArenaName;
        private int? suspendedSoloSeed;
        private int? suspendedSoloCycle;
        private int? suspendedSoloSaveSlot;
        private string suspendedSoloCampaign;
        private bool suspendedSoloManaged;
        private long suspendedSoloSession;
        private Menu.Menu soloContinueMenu;
        private float soloContinueMenuSince;
        private bool soloContinueFollowup;
        private bool suspendedSoloWin;
        private float soloDeathSince;
        private static readonly System.Reflection.FieldInfo deathRestartDelay = typeof(HUD.TextPrompt)
            .GetField("restartNotAllowed", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        private Player wakingActor;
        private readonly InputSource quiet = new InputSource(null);

        private sealed class InputSource : Player.PlayerController
        {
            private readonly Control state;
            internal Func<RouteIntent, bool, RouteHazardObservation> verifyRoute;
            internal Func<RouteHazardObservation, Command> recoverRoute;
            internal Func<PrimitiveExecutor, Observation, Command> navigate;
            internal InputSource(Control state) { this.state = state; }
            internal Control State { get { return state; } }
            public override Player.InputPackage GetInput()
            {
                return Package(state == null ? null : state.ReadRouteCheckedInput(verifyRoute, recoverRoute, navigate));
            }

            internal static Player.InputPackage Package(Command cmd)
            {
                return new Player.InputPackage(false, Options.ControlSetup.Preset.KeyboardSinglePlayer,
                    cmd == null ? 0 : cmd.x, cmd == null ? 0 : cmd.y, cmd != null && cmd.jump,
                    cmd != null && cmd.toss, cmd != null && cmd.pickup, false, false);
            }
        }

        private void OnEnable()
        {
            int port = Config.Bind<int>("Bridge", "Port", 38472, "Loopback TCP port.").Value;
            StartRoleMenu();
            var args = Environment.GetCommandLineArgs();
            decisionDebugAvailable = decisionDebugEnabled = Array.IndexOf(args, "-slugchat-debug-decisions") >= 0;
            routeDebugEnabled = Array.IndexOf(args, "-slugchat-debug-route") >= 0;
            CreateRoleSlots(System.IO.Path.Combine(Paths.ConfigPath, "slugchat-memory"));
            try { bridge = new Bridge(RoleControl, port, routeDebugEnabled); }
            catch (Exception e) { Logger.LogError("Bridge unavailable: " + e.Message); return; }
            if (Array.IndexOf(args, "-slugchat-profile") >= 0)
                FrameProfile.Enable(System.IO.Path.Combine(Paths.ConfigPath, "slugchat-frame-profile.csv"));
            EnablePeacefulMode(args);
            EnableActorStatus(args);
            InitializeQa(port, args);
            for (int slot = 1; slot <= 4; slot++) RoleControl(slot).TraceDecisions = decisionDebugAvailable;
            SandboxMenuUi.Install();
            On.Menu.PauseMenu.Update += UpdateStoryHints;
            On.Menu.PauseMenu.Singal += SignalStoryHints;
            On.Menu.SleepAndDeathScreen.Update += SoloContinueScreen;
            On.Menu.DreamScreen.Update += SoloContinueDream;
            On.MoreSlugcats.TipScreen.Update += SoloContinueTip;
            On.Menu.MainMenu.Update += ClearSoloSettlementAtMainMenu;
            On.Menu.SlugcatSelectMenu.Update += StoryMenuUpdate;
            On.Player.checkInput += CheckInput;
            On.Player.SleepUpdate += SoloSleepInput;
            On.RWInput.PlayerInput_int += ReadSoloWakeInput;
            IL.RainWorldGame.Update += FilterGameEscape;
            IL.HUD.TextPrompt.Update += FilterPromptEscape;
            On.Player.GrabUpdate += ObserveFoodCountdown;
            On.Player.BiteEdibleObject += ObserveFoodBite;
            On.Player.ObjectEaten += FoodEaten;
            On.Player.SlugcatGrab += PickUpItem;
            On.Player.ReleaseObject += ReleaseItem;
            On.Player.ThrowObject += ThrowItem;
            On.Player.ThrowToGetFree += ObserveNativeSelfRescueThrow;
            IL.Player.Update += InstallNativeSelfRescueInput;
            On.Rock.HitSomething += RockHit;
            On.Spear.HitSomething += SpearHit;
            On.FlareBomb.HitSomething += FlareHit;
            On.DangleFruit.HitByWeapon += FruitHit;
            On.SeedCob.HitByWeapon += ForageCobHit;
            On.SeedCob.Update += ObserveCobFeeding;
            On.Player.Update += ObserveExternalForageMeal;
            On.Player.EatMeatUpdate += ObserveForageMeat;
            On.Creature.SuckedIntoShortCut += EnterPassage;
            On.Creature.SpitOutOfShortCut += LeavePassage;
            On.ShortcutHandler.Update += RealizeCoopShortcutRooms;
            On.ShortcutHandler.SpitOutCreature += CreatureSpitOut;
            On.ShelterDoor.DoorClosed += DoorClosed;
            On.GateKarmaGlyph.DrawSprites += DrawGateGlyph;
            On.RainWorldGame.Update += GameUpdate;
            On.RainWorldGame.ShutDownProcess += ShutDown;
            Logger.LogInfo("Listening on 127.0.0.1:" + bridge.Port + " for P1–P4");
        }

        private void OnDisable()
        {
            ObservationFeed.Close();
            CloseChat();
            chatHud = null;
            if (bridge == null) return;
            FrameProfile.Flush();
            DisablePeacefulMode();
            SandboxMenuUi.Uninstall();
            On.Menu.PauseMenu.Update -= UpdateStoryHints;
            On.Menu.PauseMenu.Singal -= SignalStoryHints;
            actorStatusHud.Dispose();
            chatBubbleHud.Dispose();
            On.Player.checkInput -= CheckInput;
            On.Player.SleepUpdate -= SoloSleepInput;
            On.RWInput.PlayerInput_int -= ReadSoloWakeInput;
            IL.RainWorldGame.Update -= FilterGameEscape;
            IL.HUD.TextPrompt.Update -= FilterPromptEscape;
            chatEscape.Reset();
            On.Player.GrabUpdate -= ObserveFoodCountdown;
            On.Player.BiteEdibleObject -= ObserveFoodBite;
            On.Player.ObjectEaten -= FoodEaten;
            On.Player.SlugcatGrab -= PickUpItem;
            On.Player.ReleaseObject -= ReleaseItem;
            On.Player.ThrowObject -= ThrowItem;
            IL.Player.Update -= InstallNativeSelfRescueInput;
            On.Player.ThrowToGetFree -= ObserveNativeSelfRescueThrow;
            On.Rock.HitSomething -= RockHit;
            On.Spear.HitSomething -= SpearHit;
            On.FlareBomb.HitSomething -= FlareHit;
            On.DangleFruit.HitByWeapon -= FruitHit;
            On.SeedCob.HitByWeapon -= ForageCobHit;
            On.SeedCob.Update -= ObserveCobFeeding;
            On.Player.Update -= ObserveExternalForageMeal;
            On.Player.EatMeatUpdate -= ObserveForageMeat;
            On.Menu.SleepAndDeathScreen.Update -= SoloContinueScreen;
            On.Menu.DreamScreen.Update -= SoloContinueDream;
            On.MoreSlugcats.TipScreen.Update -= SoloContinueTip;
            On.Menu.MainMenu.Update -= ClearSoloSettlementAtMainMenu;
            On.Menu.SlugcatSelectMenu.Update -= StoryMenuUpdate;
            On.Creature.SuckedIntoShortCut -= EnterPassage;
            On.Creature.SpitOutOfShortCut -= LeavePassage;
            On.ShortcutHandler.Update -= RealizeCoopShortcutRooms;
            On.ShortcutHandler.SpitOutCreature -= CreatureSpitOut;
            On.ShelterDoor.DoorClosed -= DoorClosed;
            On.GateKarmaGlyph.DrawSprites -= DrawGateGlyph;
            On.RainWorldGame.Update -= GameUpdate;
            On.RainWorldGame.ShutDownProcess -= ShutDown;
            DisableQa();
            Reset();
            bridge.Dispose();
            bridge = null;
        }

        // Implemented only by the developer build. Unimplemented partial calls have no runtime code.
        partial void InitializeQa(int port, string[] args);
        partial void DisableQa();
        partial void ResetQa();
        partial void PlaceQaActors(RainWorldGame game, Player first, Player second);
        partial void ReadQaObservation(RainWorldGame game, Observation observation);
        partial void ReadQaSoloAuthorization(RainWorldGame game, ref bool authorized);
        partial void PlaceQaFood(RainWorldGame game, Room current);
        partial void ReadQaPrimingEvidence(Observation observation);
        partial void PublishQaFrame(Observation observation);
        partial void UpdateQaPlaytest(RainWorldGame game, Observation observation, Player first);
        partial void DrawQaOverlay();

        private void Reset(bool preserveSoloContinue = false)
        {
            var feed = ObservationFeed.Active;
            if (feed != null) feed.PublishReset(tick, storySession, lastClosures);
            ResetQa();
            storySession++;
            statusGame = null;
            if (sandboxGame != null) { ReleaseSandboxSeats(); control.SharedMessages.ClearTranscript(); }
            sandboxGame = null;
            sandboxWorld = null;
            sandboxArenaName = null;
            Array.Clear(creatureEmergences, 0, creatureEmergences.Length);
            emergenceGame = null;
            CloseChat();
            actorView = renderView = default(ActorView);
            chatBubbles = new Speech[0];
            glyphRoom = null; glyphFrames.Clear();
            pendingPassages.Clear();
            ResetItems();
            actionScriptFlights.Clear();
            string mode = preserveSoloContinue || suspendedCoopCycle != null ? "story" : "menu";
            MenuAgentRegistry.SetActiveMode(mode);
            control.SharedMessages.Reset(keepTranscript: true);
            for (int slot = 1; slot <= 4; slot++)
            {
                var role = roleSlots[slot];
                ResetRoleBody(role);
                role.control.EndConversation(slot == 1 && preserveSoloContinue);
                role.control.Publish(new Observation { slot = slot, tick = tick, storySession = storySession,
                    sessionMode = mode }, true);
            }
        }

        private void ShutDown(On.RainWorldGame.orig_ShutDownProcess orig, RainWorldGame game)
        {
            SuspendCoopSettlement(game);
            var save = game.IsStorySession ? game.GetStorySession.saveState : null;
            bool nativeClosure = snapshot != null && lastClosure != null && lastClosure.winConfirmed &&
                lastClosure.storySession == storySession && lastClosure.slot == 1 &&
                lastClosure.seed == snapshot.soloSeed && lastClosure.saveSlot == snapshot.soloSaveSlot &&
                lastClosure.campaign == snapshot.soloCampaign;
            // Dream can precede SleepScreen. Only use the previous body's
            // observed cycle when there was no door callback for this transition.
            bool dream = game.manager.upcomingProcess == ProcessManager.ProcessID.Dream &&
                snapshot != null && snapshot.habitat != null && snapshot.habitat.seed == snapshot.soloSeed &&
                snapshot.habitat.campaign == snapshot.soloCampaign && snapshot.habitat.saveSlot == snapshot.soloSaveSlot;
            bool abandoned = control.AbandonStarted(storySession);
            bool managed = snapshot != null && snapshot.slot == 1 && control.MenuSoloController &&
                (snapshot.status == "dead" || abandoned || nativeClosure || dream);
            bool scoped = save != null && snapshot != null && snapshot.slot == 1 && ActiveCoopSeats(game) == 1 &&
                snapshot.storySession == storySession && snapshot.soloAvailable &&
                (snapshot.soloTestAllowed || managed) && snapshot.soloSeed == save.seed &&
                snapshot.soloCampaign == save.saveStateNumber.value && snapshot.soloSaveSlot == game.rainWorld.options.saveSlot;
            suspendedSoloManaged = scoped && managed;
            suspendedSoloSeed = scoped ? (int?)save.seed : null;
            suspendedSoloSaveSlot = scoped ? snapshot.soloSaveSlot : null;
            suspendedSoloCampaign = scoped ? snapshot.soloCampaign : null;
            suspendedSoloWin = scoped && (nativeClosure || dream);
            suspendedSoloCycle = null;
            if (suspendedSoloSeed.HasValue)
            {
                suspendedSoloCycle = nativeClosure ? lastClosure.cycle :
                    snapshot.soloSettledCycle ?? (snapshot.habitat != null ? snapshot.habitat.cycle : save.cycleNumber);
            }
            suspendedSoloSession = storySession;
            soloContinueMenu = null;
            soloContinueFollowup = false;
            soloDeathSince = 0;
            control.SetSoloMenuSettlement(suspendedSoloManaged);
            control.RememberSoloRebind(suspendedSoloSession, suspendedSoloCampaign, suspendedSoloSaveSlot, suspendedSoloSeed,
                suspendedSoloCycle, suspendedSoloManaged, suspendedSoloWin,
                abandoned || snapshot != null && snapshot.status == "dead");
            Reset(suspendedSoloSeed.HasValue);
            orig(game);
        }

        private void SoloContinueScreen(On.Menu.SleepAndDeathScreen.orig_Update orig, Menu.SleepAndDeathScreen screen)
        {
            orig(screen);
            bool animationFinished = (screen.karmaLadder == null || screen.karmaLadder.AllAnimationDone) &&
                (screen.rippleLadder == null || screen.rippleLadder.AllAnimationDone) &&
                (screen.endgameTokens == null || screen.endgameTokens.AllAnimationsDone);
            CoopSettlementScreen(screen, animationFinished);
            if (!suspendedSoloSeed.HasValue || screen.saveState == null ||
                !screen.IsSleepScreen && !screen.IsDeathScreen && !screen.IsStarveScreen) return;
            if (screen.saveState.saveStateNumber.value != suspendedSoloCampaign || screen.saveState.seed != suspendedSoloSeed ||
                suspendedSoloManaged && screen.IsSleepScreen != suspendedSoloWin)
            {
                ClearPendingSoloSettlement();
                return;
            }
            PublishSoloContinue(screen, screen.continueButton,
                screen.IsSleepScreen ? "sleep_screen" : screen.IsStarveScreen ? "starve_screen" : "death_screen", animationFinished);
        }

        private void SoloContinueTip(On.MoreSlugcats.TipScreen.orig_Update orig, MoreSlugcats.TipScreen screen)
        {
            orig(screen);
            if (suspendedCoopCycle != null && suspendedCoopCycle.continued && screen.slugcat != null &&
                screen.slugcat.value == suspendedCoopCycle.campaign)
                PublishCoopMenu(screen, screen.continueButton, "tip_screen", true);
            if (!soloContinueFollowup || !suspendedSoloSeed.HasValue || screen.slugcat == null) return;
            if (screen.slugcat.value != suspendedSoloCampaign) { ClearPendingSoloSettlement(); return; }
            PublishSoloContinue(screen, screen.continueButton, "tip_screen", true);
        }

        private void SoloContinueDream(On.Menu.DreamScreen.orig_Update orig, Menu.DreamScreen screen)
        {
            orig(screen);
            if (suspendedCoopCycle != null && suspendedCoopCycle.outcome == "sleep")
                PublishCoopMenu(screen, screen.exitButton, "dream_screen", true);
            if (!suspendedSoloWin || !suspendedSoloSeed.HasValue) return;
            PublishSoloContinue(screen, screen.exitButton, "dream_screen", true);
        }

        private void PublishSoloContinue(Menu.Menu screen, Menu.SimpleButton button, string status, bool animationFinished)
        {
            var world = screen.manager.rainWorld;
            var save = world.progression == null ? null : world.progression.currentSaveState;
            if (storySession != suspendedSoloSession + 1 || world.options.saveSlot != suspendedSoloSaveSlot ||
                save != null && (save.seed != suspendedSoloSeed || save.saveStateNumber.value != suspendedSoloCampaign))
            {
                ClearPendingSoloSettlement();
                return;
            }
            if (soloContinueMenu != screen)
            {
                soloContinueMenu = screen;
                soloContinueMenuSince = Time.realtimeSinceStartup;
            }
            bool eligible = animationFinished && Time.realtimeSinceStartup - soloContinueMenuSince >= 3f &&
                screen.manager.upcomingProcess == null && button != null && !button.buttonBehav.greyedOut;
            control.Publish(new Observation { slot = 1, tick = tick, storySession = storySession,
                sessionMode = "story",
                status = status, soloPreviousStorySession = suspendedSoloSession, soloSettledCycle = suspendedSoloCycle,
                soloSettlementWon = suspendedSoloWin, lastClosure = suspendedSoloWin && lastClosure != null &&
                    lastClosure.storySession == suspendedSoloSession ? lastClosure : null,
                soloCampaign = suspendedSoloCampaign, soloSaveSlot = suspendedSoloSaveSlot, soloSeed = suspendedSoloSeed,
                soloTestAllowed = !suspendedSoloManaged, soloMenuContinuation = suspendedSoloManaged,
                soloCanContinue = eligible }, false);
            if (control.TakeSoloContinue() && eligible)
            {
                soloContinueFollowup = true;
                screen.Singal(button, button.signalText);
            }
        }

        private void ClearSoloSettlementAtMainMenu(On.Menu.MainMenu.orig_Update orig, Menu.MainMenu menu)
        {
            orig(menu);
            if (menu.manager.upcomingProcess == null) { MenuAgentRegistry.SetActiveMode("menu"); control.SharedMessages.ClearTranscript(); }
            if (menu.manager.upcomingProcess == null && !NavigationWarmup.Finished)
            {
                try { NavigationWarmup.Step(); }
                catch (Exception error) { Logger.LogWarning("Navigation warmup skipped: " + error.Message); }
            }
            suspendedCoopCycle = null;
            ClearPendingSoloSettlement();
        }

        private void ClearPendingSoloSettlement()
        {
            if (!suspendedSoloSeed.HasValue) return;
            suspendedSoloSeed = suspendedSoloSaveSlot = suspendedSoloCycle = null;
            suspendedSoloCampaign = null;
            suspendedSoloWin = suspendedSoloManaged = soloContinueFollowup = false;
            soloContinueMenu = null;
            control.CancelSoloSettlement();
            control.Publish(new Observation { slot = 1, tick = tick, storySession = storySession }, true);
        }

        private void StoryMenuUpdate(On.Menu.SlugcatSelectMenu.orig_Update orig, Menu.SlugcatSelectMenu menu)
        {
            suspendedCoopCycle = null;
            ClearPendingSoloSettlement();
            control.SharedMessages.ClearTranscript();
            MenuAgentRegistry.SetActiveMode("story");
            orig(menu);
        }

        private void CheckInput(On.Player.orig_checkInput orig, Player player)
        {
            var role = RoleFor(player);
            int slot = ActorSlot(player);
            bool assigned = AssignedGamePlayer(player, slot);
            var input = assigned ? OwnsRoleInput(player, role) ? role.input : quiet :
                composing && chatHud.Speaker == slot && slot > 0 ? quiet : null;
            bool boundIdle = assigned && input == quiet && ReadyForRoleInput(player, role) && role.control.BoundSandboxIdle();
            ApplyControllerInput(orig, player, input, boundIdle ? "sandbox_bound_idle" :
                assigned ? "menu_authorization" : "chat_typing");
        }

        private void ApplyControllerInput(On.Player.orig_checkInput orig, Player player, InputSource input,
            string lockReason = null)
        {
            bool install = input != null && player.controller == null;
            var actual = install ? input : player.controller;
            var actorInput = actual as InputSource;
            if (install) player.controller = input;
            if (actorInput != null && actorInput.State != null)
            {
                actorInput.verifyRoute = (intent, retreat) => VerifyLiveRoute(player, intent, retreat);
                actorInput.recoverRoute = hazard => RecoverAirRoute(player, hazard);
                actorInput.navigate = (executor, frame) => RunPrimitiveNavigation(player, executor, frame);
            }
            try
            {
                var role = RoleFor(player);
                if (role == null) orig(player);
                else using (new RoleScope(this, role)) orig(player);
            }
            finally
            {
                if (actorInput != null)
                {
                    actorInput.verifyRoute = null; actorInput.recoverRoute = null;
                    actorInput.navigate = null;
                }
                if (install && player.controller == input) player.controller = null;
            }
            var route = actorInput == null ? null : actorInput.State;
            if (route == null) route = RoleControl(ActorSlot(player));
            string origin = actual == null ? "human" : actorInput == null ? "game_script" :
                actorInput.State == null ? "input_lock" : null;
            ObservePlayerInput(player, route, origin, origin == "input_lock" ? lockReason : null);
        }

        private void ObservePlayerInput(Player player, Control route, string origin, string reason)
        {
            if (route == null || player.room == null || player.inShortcut || player.input == null ||
                player.input.Length == 0) return;
            var keys = player.input[0];
            route.ObserveFinalPlayerInput(player, ActorSlot(player), player.room.abstractRoom.name, tick + 1, origin, reason,
                keys.x, keys.y, keys.jmp, keys.pckp, keys.thrw);
#if SLUGCHAT_QA
            RecordQaCombatInput(player, route, origin, keys);
#endif
        }

        private static bool AssignedGamePlayer(Player player, int slot)
        {
            if (!ActorStatus.ValidSlot(slot) || player.abstractCreature == null) return false;
            var world = player.abstractCreature.world;
            var game = world == null ? null : world.game;
            if (game == null || !game.processActive || game.Players == null || !game.Players.Contains(player.abstractCreature))
                return false;
            return MenuAgentRegistry.IsAssignedForMode(GameSessionMode(game), slot);
        }

        private void SoloSleepInput(On.Player.orig_SleepUpdate orig, Player player)
        {
            // The native wake check polls RWInput directly instead of using Player.controller.
            var previous = wakingActor;
            var role = RoleFor(player);
            bool soloWake = role != null && role.snapshot != null && role.snapshot.soloAvailable;
            bool controlled = soloWake
                ? player.sleepCounter == 99 && role.control.Solo && OwnsRoleInput(player, role)
                : AssignedGamePlayer(player, ActorSlot(player));
            wakingActor = controlled ? player : null;
            try { orig(player); }
            finally { wakingActor = previous; }
        }

        private Player.InputPackage ReadSoloWakeInput(On.RWInput.orig_PlayerInput_int orig, int playerNumber)
        {
            if (wakingActor != null && wakingActor.playerState.playerNumber == playerNumber)
            {
                var role = RoleFor(wakingActor);
                if (role == null || role.snapshot == null || !role.snapshot.soloAvailable)
                    return InputSource.Package(role != null && role.control.HasOwner ? role.control.ConsumedInput : null);
                var cmd = role.control.ConsumedInput;
                if (role.control.Solo && OwnsRoleInput(wakingActor, role) && cmd != null &&
                    (cmd.x != 0 || cmd.y != 0 || cmd.jump || cmd.pickup || cmd.toss))
                    return InputSource.Package(cmd);
            }
            return orig(playerNumber);
        }

        private void GameUpdate(On.RainWorldGame.orig_Update orig, RainWorldGame game)
        {
            NavigationBudget.Current = new NavigationBudget(3, foregroundExtra: 2,
                actors: game.Players == null ? 1 : game.Players.Count);
            try { RunGameUpdate(orig, game); }
            finally { NavigationBudget.Current = null; }
        }

        private void RunGameUpdate(On.RainWorldGame.orig_Update orig, RainWorldGame game)
        {
            if (!NavigationWarmup.Finished) NavigationWarmup.Stop();
            string mode = GameSessionMode(game);
            if (game.processActive) MenuAgentRegistry.SetActiveMode(mode);
            bool singlePlayer = game.Players != null && game.Players.Count == 1;
            var qaRole = roleSlots[singlePlayer ? 1 : 2];
#if SLUGCHAT_QA
            using (new RoleScope(this, qaRole)) if (HoldQaTrainingClock(game)) return;
            BeginQaCombatFrame(game, mode);
#endif
            var frame = FrameProfile.Measure(FrameProfile.Part.Game);
            soloContinueFollowup = false;
            suspendedSoloWin = false;
            BeforeChatEscapeUpdate(game);
            using (FrameProfile.Measure(FrameProfile.Part.Native)) orig(game);
            UpdateSpectatorCamera(game);
            tick++;
            RecoverActionScriptFlights();
            statusGame = game.processActive ? game : null;
            RefreshPlayerView(game);
            actorView = renderView;
            if (mode == "sandbox" && (sandboxGame != game || sandboxWorld != game.world))
            {
                if (sandboxGame != null)
                {
                    ReleaseSandboxSeats();
                    ResetStagedRoles();
                    control.SharedMessages.Reset();
                    storySession++;
                }
                control.SharedMessages.ClearTranscript();
                sandboxGame = game;
                sandboxWorld = game.world;
                sandboxArenaName = null;
                sandboxSessionSerial++;
            }

            var first = game.processActive && mode != "menu" ? FindActorSlot(game, 1) : null;
            EnsureCoopPlayerRoomsRealized(game, mode);
            int deadSeats = 0;
            int seats = mode == "story" ? StorySeats(game, out deadSeats) : 0;
            bool coopDeathReady = UpdateCoopGame(game, seats, deadSeats);
            bool soloDeath = seats == 1 && deadSeats == 1 && game.processActive;
            bool storySolo = mode == "story" && seats == 1 && (first != null || soloDeath);
            bool soloAvailable = storySolo || mode == "sandbox" && singlePlayer && first != null;
            if (game.processActive && (mode != "story" || seats > 1)) ClearPendingSoloSettlement();
            if (mode == "story" && game.processActive)
            {
                var save = game.GetStorySession.saveState;
                if (save != null) control.SharedMessages.EnterSave(game.rainWorld.options.saveSlot,
                    save.saveStateNumber.value, save.seed);
            }
            var soloSave = storySolo ? game.GetStorySession.saveState : null;
            int? soloSaveSlot = storySolo ? (int?)game.rainWorld.options.saveSlot : null;
            bool isolatedSolo = false;
            if (storySolo) ReadQaSoloAuthorization(game, ref isolatedSolo);
            PlaceQaActors(game, first, FindActorSlot(game, 2));
            if (mode == "sandbox" && sandboxArenaName == null)
                for (int slot = 1; slot <= 4 && sandboxArenaName == null; slot++)
                {
                    var actor = FindActorSlot(game, slot);
                    if (actor != null && actor.room != null) sandboxArenaName = actor.room.abstractRoom.name;
                }

            bool nativeSoloReady = storySolo && first != null && first.room != null && !first.dead && !game.GamePaused &&
                !first.inShortcut && first.Consious && first.controller == null;
            if (soloSave != null)
                control.TryResumeSolo(storySession, isolatedSolo, soloSave.seed, soloSave.cycleNumber,
                    nativeSoloReady, tick, soloSave.saveStateNumber.value, soloSaveSlot);
            control.ObserveSoloRebind(storySession, isolatedSolo, soloSave == null ? null : soloSave.saveStateNumber.value,
                soloSaveSlot, soloSave == null ? (int?)null : soloSave.seed,
                soloSave == null ? (int?)null : soloSave.cycleNumber, soloSave != null, nativeSoloReady, tick);
            if (!game.GamePaused)
                using (new RoleScope(this, qaRole)) RecoverItemOutcomes();

            for (int slot = 1; slot <= 4; slot++)
            {
                var actor = statusGame != null && mode != "menu" ? FindActorSlot(game, slot) : null;
                var role = roleSlots[slot];
                bool replaced = actor != null && actor != role.lastActor;
                bool changed = actor != role.actor || actor != null && actor.room != role.room;
                if (replaced)
                {
                    // A slot can go unrealized while a native passage owns input.
                    // Reset passage evidence only on replacement of its actual body.
                    if (role.lastActor != null)
                    {
                        pendingPassages.Remove(role.lastActor);
                        role.control.EndConversation();
                    }
                    role.lastActor = actor;
                    role.ClearBodyEvidence();
                    role.snapshot = null;
                }
                else if (changed) role.selfRescue = null;
                role.actor = actor;
                role.room = actor == null ? null : actor.room;
                role.partner = actor == null ? null : RolePartner(game, role);
                using (new RoleScope(this, role))
                    UpdateRole(game, mode, changed, role == qaRole, slot == 1 && soloAvailable,
                        slot == 1 ? soloSave : null, slot == 1 ? soloSaveSlot : null, slot == 1 && isolatedSolo,
                        slot == 1 && soloDeath,
                        mode == "story" && (deadSeats & CoopSettlementSeats.ForSlot(slot)) != 0);
            }
#if SLUGCHAT_QA
            RecordQaCombatFrame(game, mode);
#endif
            if (soloAvailable || !storySolo && first != null) control.SetSoloMenuSettlement(false);
            var feed = ObservationFeed.Active;
            if (feed != null) PublishObservation(feed, game, mode);
            using (new RoleScope(this, qaRole)) UpdateQaPlaytest(game, qaRole.snapshot, first);
            if (composing && (statusGame == null || statusGame.GamePaused)) CloseChat();
            RefreshChat();
            // A QA stage can invalidate every role after this tick was published.
            if (snapshot != null && snapshot.soloCanAbandon)
                control.StartSoloAbandon(() => !game.GamePaused && ActiveCoopSeats(game) == 1 &&
                    game.IsStorySession && game.GetStorySession.saveState == soloSave &&
                    soloSave != null && soloSave.cycleNumber == snapshot.soloSettledCycle &&
                    soloSave.seed == snapshot.soloSeed && soloSave.saveStateNumber.value == snapshot.soloCampaign &&
                    game.rainWorld.options.saveSlot == snapshot.soloSaveSlot && first == FindActorSlot(game, 1) &&
                    NativeRestraint(game, first), game.GoToDeathScreen);
            else if (CanContinueSolo(snapshot) && control.TakeSoloContinue()) game.GoToDeathScreen();
            else if (coopDeathReady && AllCoopSeatsAssigned(seats) && AllCoopSeatsConnected(seats))
            {
                coopContinueButton.Consume();
                game.GoToDeathScreen();
            }
            frame.Dispose();
            if (FrameProfile.Enabled && qaRole.snapshot != null) FrameProfile.Write(tick, qaRole.snapshot.room);
        }

        internal static bool CanContinueSolo(Observation current)
        { return current != null && current.status == "dead" && current.soloCanContinue; }

        private static bool NativeRetryOpen(RainWorldGame game)
        {
            var camera = game.cameras != null && game.cameras.Length > 0 ? game.cameras[0] : null;
            var prompt = camera == null || camera.hud == null ? null : camera.hud.textPrompt;
            return game.processActive && game.manager.upcomingProcess == null && prompt != null &&
                prompt.gameOverMode && game.GameOverModeActive && deathRestartDelay != null &&
                (int)deathRestartDelay.GetValue(prompt) <= 0;
        }

        private static bool NativeRestraint(RainWorldGame game, Player player)
        {
            return player != null && !player.dead && !player.Consious && player.room != null && !player.inShortcut &&
                (player.onBack != null || player.grabbedBy.Count > 0) && NativeRetryOpen(game);
        }

        internal static string GameSessionMode(RainWorldGame game)
        {
            if (game == null) return "menu";
            if (game.IsStorySession) return "story";
            var sandbox = game.session as SandboxGameSession;
            return sandbox != null && sandbox.arenaSitting != null && sandbox.arenaSitting.sandboxPlayMode
                ? "sandbox" : "menu";
        }

        private void ReleaseSandboxSeats()
        {
            for (int slot = 1; slot <= 4; slot++) roleSlots[slot].control.ReleaseSandboxSeat();
        }

        internal static void FillDeadStoryRole(Observation obs, RainWorldGame game, bool soloAvailable, bool slotDead)
        {
            if (obs == null || game == null || soloAvailable || !slotDead || !game.IsStorySession) return;
            var session = game.GetStorySession;
            var deadSave = session == null ? null : session.saveState;
            if (deadSave == null) return;
            obs.status = "dead";
            obs.habitat = new Habitat
            {
                campaign = deadSave.saveStateNumber == null ? null : deadSave.saveStateNumber.value,
                saveSlot = !object.ReferenceEquals(game.rainWorld, null) && game.rainWorld.options != null ? game.rainWorld.options.saveSlot : 0,
                seed = deadSave.seed,
                cycle = deadSave.cycleNumber,
                rainTicks = game.world != null && game.world.rainCycle != null ? game.world.rainCycle.TimeUntilRain : 0,
                region = game.world != null && game.world.region != null ? game.world.region.name : null
            };
        }

        private void UpdateRole(RainWorldGame game, string mode, bool changed, bool qa, bool soloAvailable,
            SaveState soloSave, int? soloSaveSlot, bool isolatedSolo, bool soloDeath, bool slotDead)
        {
            var role = CurrentRole;
            bool nativePassage = role.lastActor != null && pendingPassages.ContainsKey(role.lastActor);
            var obs = new Observation { tick = tick, slot = role.number,
                status = nativePassage ? "transition" : "no_p" + role.number,
                sessionMode = mode, sandboxSessionId = mode == "sandbox" ? (long?)sandboxSessionSerial : null,
                arenaName = mode == "sandbox" ? sandboxArenaName : null, storySession = storySession,
                soloAvailable = soloAvailable, soloCampaign = soloSave == null ? null : soloSave.saveStateNumber.value,
                soloSaveSlot = soloSaveSlot, soloSeed = soloSave == null ? (int?)null : soloSave.seed,
                soloTestAllowed = isolatedSolo, shelterReturnSupported = soloSave != null && control.Solo && control.AllowShelterReturn,
                coopSettlement = coopGameReceipt, ownEntry = role.entry, ownArrival = role.arrival,
                ownTunnelEntry = role.tunnelEntry, ownTunnelArrival = role.tunnelArrival };
            if (qa) ReadQaObservation(game, obs);
            RecordPlayerView(body, leader, obs);
            RecordRolePeers(game, obs, body);
            var closure = lastClosures[role.number];
            if (closure != null && game.IsStorySession &&
                closure.campaign == game.GetStorySession.saveStateNumber.value &&
                closure.saveSlot == game.rainWorld.options.saveSlot &&
                closure.seed == game.GetStorySession.saveState.seed) obs.lastClosure = closure;
            if (changed) ResetItems();
            if (body != null)
            {
                obs.status = BodyStatus(game, body);
                if (room != null)
                {
                    if (qa) PlaceQaFood(game, room);
                    ReadBodyFrame(body, obs);
                    ReadRoleItemEvidence(body, obs, changed);
                    if (qa) ReadQaPrimingEvidence(obs);
                    if (obs.status == "ready") ReadFood(body, obs);
                    if (!soloAvailable)
                    {
                        ReadRoomAudience(obs, body);
                        ReadCaptureDialogue(obs, body, leader, IsActorAssigned(role.number, control));
                    }
                    else ReadSelfCapture(obs, body);
                    UpdatePerception(game, obs, changed);
                    ObserveNativeSelfRescue(obs);
                    if (soloSave != null && control.Solo && obs.status == "ready") obs.gateState = ReadGateState(body);
                    if (mode == "story" && MenuAgentRegistry.IsAssignedForMode(mode, role.number) &&
                        obs.status == "ready" && obs.habitat != null && obs.habitat.campaign != null &&
                        (changed || SurveyTick || snapshot == null || snapshot.roomMemory == null))
                        obs.roomMemory = role.memory.Observe(obs);
                    else if (mode == "story" && MenuAgentRegistry.IsAssignedForMode(mode, role.number) &&
                        !changed && snapshot != null && snapshot.room == obs.room) obs.roomMemory = snapshot.roomMemory;
                }
            }
            // A dead P1 may already be unrealized. A live, stunned P1 still
            // owns its body even when the HUD offers a manual restart.
            if (soloDeath) obs.status = "dead";
            else if (obs.habitat == null) FillDeadStoryRole(obs, game, soloAvailable, slotDead);
            if (soloSave != null && !soloDeath && obs.carried && NativeRestraint(game, body))
            {
                obs.restraintCycle = soloSave.cycleNumber;
                obs.restraintClock = game.clock;
            }
            if (soloSave != null && control.Solo && obs.status == "dead" && (obs.soloTestAllowed || control.MenuSoloController))
            {
                obs.soloMenuContinuation = control.MenuSoloController;
                if (soloDeathSince == 0) soloDeathSince = Time.realtimeSinceStartup;
                obs.soloSettledCycle = soloSave.cycleNumber;
                obs.soloCanContinue = !game.GamePaused && Time.realtimeSinceStartup - soloDeathSince >= 3f &&
                    NativeRetryOpen(game);
            }
            else if (role.number == 1) soloDeathSince = 0;
            using (FrameProfile.Measure(FrameProfile.Part.Publish)) control.Publish(obs, changed);
            if (role.escape.Active) role.escape.History.Published(obs, role.escape.Threat);
            role.snapshot = obs;
            if (qa) PublishQaFrame(obs);
        }
    }
}
