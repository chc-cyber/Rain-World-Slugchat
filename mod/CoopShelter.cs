namespace Slugchat
{
    internal sealed partial class Control
    {
        private Reply ReleaseCompanionForShelter(Command req)
        {
            if (!latest.parallelDialogue || !ConversationReady(req) || req.target != latest.slot || latest.carried)
                return Error("companion_shelter_unavailable");
            if (req.actionRevision != actionRevision || req.dangerGeneration != latest.dangerGeneration)
                return Error("stale_companion_observation");
            if (latest.defenseActive || latest.breathSurfacing || DangerLevels.IsEmergency(latest.danger) ||
                latest.danger != null && latest.danger.blocksRoute)
                return Error("danger_active");
            if (ActionScriptRunning || primitiveExecutor.TrustedPipeTransfer) return Error("input_in_use");

            // A same-tick observe must agree with the revision returned to the caller.
            return CommitRoleIntent("manual", 0);
        }
    }
}
