using System;
using System.Diagnostics;

namespace Slugchat
{
    public sealed class ShelterReturnHint
    {
        public string room, destination, shelter;
        public int mouthX, mouthY, cycle, requiredTicks;
        public long storySession;
    }

    internal sealed partial class Control
    {
        private const int ShelterHintLifetime = 48;
        internal bool AllowShelterReturn { get; set; }
        private ShelterReturnHint shelterReturn;
        private long shelterClient, shelterEpoch, shelterGeneration, shelterEpisode, shelterExpires;

        private void ClearShelterReturn()
        {
            shelterReturn = null;
            shelterClient = 0;
        }

        private Reply AcceptShelterReturn(long client, Command request)
        {
            var hint = request.shelterReturn;
            var habitat = latest.habitat;
            if (!AllowShelterReturn || !solo || latest.slot != 1 || intent != "manual" || latest.status != "ready" ||
                latest.carried || !latest.defenseActive || latest.danger == null)
                return Error("shelter_return_unavailable");
            if (request.epoch != epoch || request.tick < 0 || request.tick > latest.tick || latest.tick - request.tick > 12 ||
                Stopwatch.GetTimestamp() - publishedAt > Stopwatch.Frequency / 2)
                return Error("stale_observation");
            if (request.dangerGeneration != latest.dangerGeneration || request.episode != latest.danger.episode)
                return Error("stale_danger_generation");
            if (hint == null || habitat == null || habitat.campaign == null ||
                request.expectedCampaign != habitat.campaign || request.expectedSaveSlot != habitat.saveSlot ||
                request.expectedSeed != habitat.seed || hint.room != latest.room || hint.storySession != latest.storySession ||
                hint.cycle != habitat.cycle || hint.requiredTicks <= 0 || hint.requiredTicks > 60000 ||
                habitat.rainTicks >= hint.requiredTicks ||
                String.IsNullOrEmpty(hint.destination) || String.IsNullOrEmpty(hint.shelter) ||
                hint.destination == hint.room || hint.shelter == hint.room)
                return Error("shelter_return_scope_changed");
            if (latest.roomMemory == null || !Array.Exists(latest.roomMemory, fact => fact.kind == "exit" &&
                fact.source == "traversed" && fact.room == hint.room && fact.x == hint.mouthX && fact.y == hint.mouthY &&
                fact.to == hint.destination) || !ShelterMouthVisible(latest, hint))
                return Error("shelter_mouth_unconfirmed");
            shelterReturn = hint;
            shelterClient = client;
            shelterEpoch = epoch;
            shelterGeneration = latest.dangerGeneration;
            shelterEpisode = latest.danger.episode;
            shelterExpires = latest.tick + ShelterHintLifetime;
            return new Reply { ok = true };
        }

        private static bool ShelterMouthVisible(Observation frame, ShelterReturnHint hint)
        {
            return frame.room == frame.viewRoom && frame.habitat != null && frame.habitat.visible != null &&
                Array.Exists(frame.habitat.visible, mark => mark.kind == "exit" && mark.tileX == hint.mouthX &&
                    mark.tileY == hint.mouthY && (mark.inwardX != 0 || mark.inwardY != 0));
        }

        internal ShelterReturnHint ReadShelterReturn(Observation frame)
        {
            lock (gate)
            {
                var hint = shelterReturn;
                if (hint == null || !solo || !latest.defenseActive || frame.tick > shelterExpires ||
                    epoch != shelterEpoch || latest.dangerGeneration != shelterGeneration || defenseFirstMove == null ||
                    defenseFirstMove.epoch != shelterEpoch || defenseFirstMove.generation != shelterGeneration ||
                    defenseFirstMove.episode != shelterEpisode ||
                    frame.danger == null || latest.danger == null || frame.danger.creatureId != latest.danger.creatureId ||
                    frame.danger.episode != shelterEpisode || frame.status != "ready" || frame.carried ||
                    frame.room != hint.room || frame.storySession != hint.storySession || frame.slot != 1 ||
                    !ShelterMouthVisible(frame, hint) || frame.habitat.cycle != hint.cycle ||
                    frame.habitat.rainTicks >= hint.requiredTicks)
                    return null;
                return hint;
            }
        }
    }
}
