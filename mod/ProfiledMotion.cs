using System;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    public sealed class ProfiledMotionHint
    {
        public string kind;
        public int x, y;
    }

    internal sealed partial class Control
    {
        private static void CountSettledFrames(Observation previous, Observation next)
        {
            if (next.status != "ready" || next.carried || next.jumpStun != 0 || next.submersion > .1f ||
                Math.Max(Math.Abs(next.vx), Math.Abs(next.footVx)) > 1.5f || next.appliedInput != null && next.appliedInput.jump)
                return;
            bool adjacent = previous != null && previous.room == next.room && previous.epoch == next.epoch &&
                previous.slot == next.slot && previous.storySession == next.storySession && previous.tick + 1 == next.tick;
            if (next.groundedBoth) next.groundSettleFrames = adjacent ? Math.Min(6, previous.groundSettleFrames + 1) : 1;
            if (NativeMovement.OnVerticalBeam(next) || next.animation == "StandOnBeam")
                next.beamSettleFrames = adjacent && previous.animation == next.animation ? Math.Min(6, previous.beamSettleFrames + 1) : 1;
        }
    }
}
