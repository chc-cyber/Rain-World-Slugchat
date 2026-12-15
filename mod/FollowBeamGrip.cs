using RWCustom;

namespace Slugchat
{
    internal sealed partial class PrimitiveExecutor
    {
        // Up is a native grip request, including on intervening horizontal
        // beams. Only defer it during the detached part of a follow descent.
        private bool DeferFollowBeamGrip(Player actor, Observation frame, Room room, PrimitiveStep step,
            IntVector2 from, IntVector2 to)
        {
            if (Source != "follow" || !detached || frame.grounded || BeamPose(frame) ||
                step.toSupport != "horizontalBeam" || from.y <= to.y ||
                step.fromSupport != "floor" && step.fromSupport != "horizontalBeam") return false;
            var head = actor.mainBodyChunk;
            // Restore grip one tile above the destination or before the next
            // downward sweep can reach its row, whichever comes first.
            float height = head.pos.y - room.MiddleOfTile(to).y;
            return height > 20f && height + head.vel.y - frame.physics.effectiveGravity > 10f;
        }
    }
}
