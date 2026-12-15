using System;

namespace Slugchat
{
    internal sealed class SpectatorCameraTap
    {
        private int frames;
        private bool released;

        internal void Reset()
        {
            frames = 0;
            released = false;
        }

        internal bool Read(bool down, int limit)
        {
            if (down)
            {
                if (frames <= limit) frames++;
                return false;
            }
            bool tapped = released && frames > 0 && frames <= limit;
            released = true;
            frames = 0;
            return tapped;
        }
    }

    public sealed partial class Plugin
    {
        private RainWorldGame spectatorGame;
        private readonly SpectatorCameraTap spectatorTap = new SpectatorCameraTap();
        internal static readonly Func<int, Player.InputPackage> spectatorInput = ReadSpectatorInput();

        private static Func<int, Player.InputPackage> ReadSpectatorInput()
        {
            var type = typeof(Player).Assembly.GetType("RWInput");
            var method = type == null ? null : type.GetMethod("PlayerInput", new[] { typeof(int) });
            return method == null ? null : (Func<int, Player.InputPackage>)Delegate.CreateDelegate(
                typeof(Func<int, Player.InputPackage>), method, false);
        }

        private static bool ManagedCoopGame(RainWorldGame game)
        {
            return game != null && game.processActive && game.Players != null && game.Players.Count >= 2 &&
                (GameSessionMode(game) == "sandbox" || game.IsStorySession && ModManager.CoopAvailable);
        }

        private void UpdateSpectatorCamera(RainWorldGame game)
        {
            string mode = GameSessionMode(game);
            if (!ManagedCoopGame(game) || !MenuAgentRegistry.IsManagedForMode(mode) || game.GamePaused ||
                game.cameras == null || game.cameras.Length == 0 || game.cameras[0] == null || game.cameras[0].InCutscene)
            {
                spectatorGame = null;
                spectatorTap.Reset();
                return;
            }
            var camera = game.cameras[0];
            foreach (var entity in game.Players)
            {
                var state = entity == null ? null : entity.state as PlayerState;
                if (state == null || !MenuAgentRegistry.IsAssignedForMode(mode, state.playerNumber + 1))
                {
                    spectatorGame = null;
                    spectatorTap.Reset();
                    return;
                }
            }
            if (spectatorGame != game)
            {
                spectatorGame = game;
                spectatorTap.Reset();
            }
            bool rawMap = false;
            foreach (var entity in game.Players)
            {
                int index = ((PlayerState)entity.state).playerNumber;
                rawMap |= spectatorInput != null ? spectatorInput(index).mp :
                    game.rainWorld.options.controls[index].GetButton(11);
            }
            var followed = camera.followAbstractCreature;
            var focus = followed == null ? null : followed.realizedCreature as Player;
            var speed = game.rainWorld.options.jollyCameraInputSpeed;
            int limit = speed == Options.JollyCameraInputSpeed.FAST ? 3 :
                speed == Options.JollyCameraInputSpeed.NORMAL ? 5 : 7;
            if (!spectatorTap.Read(rawMap, limit)) return;

            if (focus != null && game.Players.Contains(followed) && game.rainWorld.options.cameraCycling)
                focus.TriggerCameraSwitch();
            else
            {
                int next = (game.Players.IndexOf(followed) + 1) % game.Players.Count;
                camera.ChangeCameraToPlayer(game.Players[next]);
            }
        }
    }
}
