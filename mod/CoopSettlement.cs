using System;
using UnityEngine;

namespace Slugchat
{
    public sealed class CoopSettlementReceipt
    {
        public long storySession, tick;
        public int cycle, saveSlot, seed;
        public int? resumedCycle;
        public string status, outcome, campaign;
        public bool canContinue;
    }

    // The local executor may press each native button once, after it has stayed
    // available long enough for every active role to see the settlement.
    internal sealed class CoopContinueButton
    {
        private object surface;
        private double readySince = -1;
        private bool consumed;

        internal bool Ready(object target, bool available, double now)
        {
            if (surface != target)
            {
                surface = target;
                readySince = -1;
                consumed = false;
            }
            if (!available) readySince = -1;
            else if (readySince < 0) readySince = now;
            return available && !consumed && now - readySince >= 3;
        }

        internal void Consume() { consumed = true; }
        internal void Reset() { Ready(null, false, 0); }
    }

    internal static class CoopSettlementSeats
    {
        private const int SlotMask = (1 << ActorStatus.SlotCount) - 1;

        internal static int ForSlot(int slot) { return ActorStatus.ValidSlot(slot) ? 1 << (slot - 1) : 0; }

        internal static bool All(int seats, Func<int, bool> check)
        {
            if ((seats & ~SlotMask) != 0 || (seats & (seats - 1)) == 0) return false;
            for (int slot = 1; slot <= ActorStatus.SlotCount; slot++)
                if ((seats & ForSlot(slot)) != 0 && !check(slot)) return false;
            return true;
        }
    }

    public sealed partial class Plugin
    {
        private sealed class CoopCycle
        {
            internal int slot, seed, cycle, seats;
            internal long story;
            internal string campaign, outcome;
            internal bool continued;

            internal bool Matches(int saveSlot, SaveState save)
            {
                return save != null && slot == saveSlot && seed == save.seed && campaign == save.saveStateNumber.value;
            }

            internal CoopSettlementReceipt Receipt(string status, long tick, bool available, int? resumed = null)
            {
                return new CoopSettlementReceipt { storySession = story, cycle = cycle, status = status,
                    tick = tick, outcome = outcome, canContinue = available, resumedCycle = resumed,
                    campaign = campaign, saveSlot = slot, seed = seed };
            }
        }

        private readonly CoopContinueButton coopContinueButton = new CoopContinueButton();
        private RainWorldGame coopGame;
        private CoopCycle coopCycle, suspendedCoopCycle;
        private CoopSettlementReceipt coopGameReceipt;

        private static int ActiveCoopSeats(RainWorldGame game)
        {
            int dead;
            return StorySeats(game, out dead);
        }

        // The game-over HUD also appears during a reversible grab. Only a
        // native death on every participating seat permits automatic retry.
        internal static int StorySeats(RainWorldGame game, out int dead)
        {
            dead = 0;
            if (game.session == null || game.Players == null) return 0;
            int seats = 0;
            foreach (var creature in game.Players)
            {
                if (creature == null) return 0;
                var state = creature.state as PlayerState;
                var player = creature.realizedCreature as Player;
                if (state is MoreSlugcats.PlayerNPCState || player != null && player.isNPC) continue;
                int bit = state == null ? 0 : CoopSettlementSeats.ForSlot(state.playerNumber + 1);
                if (bit == 0 || (seats & bit) != 0) return 0;
                seats |= bit;
                if (state.permaDead || (player == null ? state.dead : player.dead)) dead |= bit;
            }
            return seats;
        }

        private bool AllCoopSeatsAssigned(int seats)
        {
            return MenuAgentRegistry.ActiveMode == "story" && MenuAgentRegistry.IsManaged &&
                CoopSettlementSeats.All(seats, slot => RoleControl(slot) != null && MenuAgentRegistry.IsAssigned(slot));
        }

        private bool AllCoopSeatsConnected(int seats)
        {
            return CoopSettlementSeats.All(seats, slot =>
            {
                var route = RoleControl(slot);
                return route != null && MenuAgentRegistry.IsOnline(slot) && route.HasActorAssignment(slot) &&
                    route.HasActorPresence(slot);
            });
        }

        private bool UpdateCoopGame(RainWorldGame game, int seats, int dead)
        {
            var save = game.IsStorySession ? game.GetStorySession.saveState : null;
            if (save == null || !AllCoopSeatsAssigned(seats))
            {
                coopGame = null;
                coopCycle = suspendedCoopCycle = null;
                coopGameReceipt = null;
                coopContinueButton.Reset();
                return false;
            }

            if (coopGame != game || coopCycle.seats != seats || !coopCycle.Matches(game.rainWorld.options.saveSlot, save))
            {
                coopGame = game;
                coopCycle = new CoopCycle { slot = game.rainWorld.options.saveSlot, seed = save.seed,
                    cycle = save.cycleNumber, story = storySession, campaign = save.saveStateNumber.value, seats = seats };
                coopGameReceipt = null;
                coopContinueButton.Reset();
            }
            if (suspendedCoopCycle != null && !game.GamePaused && AllCoopSeatsConnected(seats) &&
                CoopSettlementSeats.All(seats, slot =>
            {
                var player = game.RealizedPlayerOfPlayerNumber(slot - 1);
                return player != null && player.room != null && !player.dead && player.Consious && !player.inShortcut;
            }))
            {
                var previous = suspendedCoopCycle;
                if (previous.continued && previous.seats == seats && previous.story + 1 == storySession &&
                    previous.Matches(game.rainWorld.options.saveSlot, save) &&
                    save.cycleNumber == previous.cycle + (previous.outcome == "sleep" ? 1 : 0))
                    coopGameReceipt = previous.Receipt("resumed", tick, false, save.cycleNumber);
                suspendedCoopCycle = null;
            }

            if (dead != seats || !game.GameOverModeActive)
            {
                coopCycle.outcome = null;
                if (coopGameReceipt != null && (coopGameReceipt.status == "game_over" || tick - coopGameReceipt.tick > 600))
                    coopGameReceipt = null;
                coopContinueButton.Reset();
                return false;
            }
            var camera = game.cameras != null && game.cameras.Length > 0 ? game.cameras[0] : null;
            var prompt = camera == null || camera.hud == null ? null : camera.hud.textPrompt;
            bool nativeReady = game.processActive && !game.GamePaused && game.manager.upcomingProcess == null && prompt != null &&
                prompt.gameOverMode && deathRestartDelay != null && (int)deathRestartDelay.GetValue(prompt) <= 0;
            bool advance = coopContinueButton.Ready(game, nativeReady && AllCoopSeatsConnected(seats), Time.realtimeSinceStartup);
            coopCycle.outcome = "death";
            coopGameReceipt = coopCycle.Receipt("game_over", tick, advance);
            return advance;
        }

        private void SuspendCoopSettlement(RainWorldGame game)
        {
            suspendedCoopCycle = coopGame == game && coopCycle != null && coopCycle.seats == ActiveCoopSeats(game) &&
                game.IsStorySession && coopCycle.Matches(game.rainWorld.options.saveSlot, game.GetStorySession.saveState) &&
                AllCoopSeatsAssigned(coopCycle.seats) ? coopCycle : null;
            if (suspendedCoopCycle != null &&
                (lastClosureStorySession == storySession || game.manager.upcomingProcess == ProcessManager.ProcessID.Dream))
                suspendedCoopCycle.outcome = "sleep";
            coopGame = null;
            coopCycle = null;
            coopGameReceipt = null;
            coopContinueButton.Reset();
        }

        private void CoopSettlementScreen(Menu.SleepAndDeathScreen screen, bool animationFinished)
        {
            var cycle = suspendedCoopCycle;
            if (cycle == null) return;
            if (!cycle.Matches(screen.manager.rainWorld.options.saveSlot, screen.saveState))
            {
                if (screen.saveState != null) suspendedCoopCycle = null;
                return;
            }
            if (screen.IsSleepScreen) cycle.outcome = "sleep";
            else if (screen.IsStarveScreen) cycle.outcome = "starve";
            else if (screen.IsDeathScreen) cycle.outcome = "death";
            else return;
            PublishCoopMenu(screen, screen.continueButton, cycle.outcome + "_screen", animationFinished);
        }

        private void PublishCoopMenu(Menu.Menu screen, Menu.SimpleButton button, string status, bool animationFinished)
        {
            var cycle = suspendedCoopCycle;
            if (cycle == null) return;
            var world = screen.manager.rainWorld;
            var save = world.progression == null ? null : world.progression.currentSaveState;
            if (cycle.story + 1 != storySession || world.options.saveSlot != cycle.slot ||
                save != null && !cycle.Matches(world.options.saveSlot, save))
            {
                suspendedCoopCycle = null;
                return;
            }
            bool allAssigned = AllCoopSeatsAssigned(cycle.seats);
            bool nativeReady = allAssigned && animationFinished && screen.manager.upcomingProcess == null &&
                button != null && !button.buttonBehav.greyedOut;
            bool advance = coopContinueButton.Ready(screen, nativeReady && AllCoopSeatsConnected(cycle.seats), Time.realtimeSinceStartup);
            var receipt = cycle.Receipt(status, tick, advance);
            if (allAssigned)
                for (int slot = 1; slot <= ActorStatus.SlotCount; slot++)
                    if ((cycle.seats & CoopSettlementSeats.ForSlot(slot)) != 0)
                        RoleControl(slot).Publish(new Observation { slot = slot, tick = tick, storySession = storySession,
                            status = status, sessionMode = "story", coopSettlement = receipt }, false);
            if (!advance || !AllCoopSeatsAssigned(cycle.seats) || !AllCoopSeatsConnected(cycle.seats)) return;
            coopContinueButton.Consume();
            cycle.continued = true;
            screen.Singal(button, button.signalText);
        }
    }
}
