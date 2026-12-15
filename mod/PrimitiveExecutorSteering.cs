using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    internal sealed partial class PrimitiveExecutor
    {
        private static int CaptureDirection(PrimitiveStep step)
        { return Math.Sign(CaptureAxis(step).x); }
        private static Vector2 CaptureAxis(PrimitiveStep step)
        { return step.inward != null && step.inward.Length == 2 ? new Vector2(step.inward[0], step.inward[1]) :
            new Vector2(Math.Sign(step.landingTile[0] - step.takeoffTile[0]), Math.Sign(step.landingTile[1] - step.takeoffTile[1])); }

        private static float LandingTolerance(PhysicsProfile physics)
        { return Math.Max(physics.headRadius, physics.rearRadius) + physics.bodyLength / 3f; }
        private static float TakeoffTolerance(PhysicsProfile physics)
        { return Math.Max(physics.headRadius, physics.rearRadius) + physics.bodyLength * .1f; }
        private static float ApproachTolerance(PhysicsProfile physics)
        { return physics.bodyLength + physics.headRadius + physics.rearRadius * .5f; }

        private static Vector2 BodyAnchor(Player actor, Observation frame, string support)
        {
            var middle = (actor.mainBodyChunk.pos + actor.bodyChunks[1].pos) * .5f;
            if (support == "floor" && !CorridorPose(frame)) middle.y = actor.bodyChunks[1].pos.y;
            return middle;
        }
        private static Vector2 BodyVelocity(Player actor)
        { return (actor.mainBodyChunk.vel + actor.bodyChunks[1].vel) * .5f; }

        private static int Steer(Player actor, float targetX, bool airborne, float tolerance = Single.PositiveInfinity)
        {
            float rear = actor.bodyChunks[1].pos.x, head = actor.mainBodyChunk.pos.x;
            float center = (rear + head) * .5f;
            float speed = (actor.bodyChunks[1].vel.x + actor.mainBodyChunk.vel.x) * .5f;
            float predicted = center + speed * (airborne ? 3f : 2f);
            float stop = Math.Min(Math.Min(actor.mainBodyChunk.rad, actor.bodyChunks[1].rad) * .75f, Math.Max(0f, tolerance - Math.Abs(head - rear) * .5f));
            if (Math.Abs(center - targetX) <= stop && Math.Abs(speed) <= 2f) return 0;
            return Math.Sign(targetX - predicted);
        }
        private static int SteerAxis(float position, float speed, float target, PhysicsProfile physics)
        {
            if (Math.Abs(position - target) <= Math.Min(physics.headRadius, physics.rearRadius) * .75f && Math.Abs(speed) <= physics.runSpeed * .5f) return 0;
            return Math.Sign(target - position - speed * 2f);
        }
    }
}
