using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    internal sealed partial class PrimitiveExecutor
    {
        private Command ExecutePipe(Player actor, Observation frame, Room room, HashSet<IntVector2> seen, Rect view,
            PrimitiveStep step, IntVector2 from)
        {
            receipt.phase = "entering_pipe";
            if (step.inward == null || step.inward.Length != 2 || Math.Abs(step.inward[0]) + Math.Abs(step.inward[1]) != 1)
            { End("blocked", "invalid_pipe_direction", frame.tick); return new Command(); }
            // Native suction captures the first chunk at the mouth;
            // the connected rear need not share its approach height.
            bool nearMouth = NearPipeMouth(actor, room.MiddleOfTile(from), frame.physics);
            if (airbornePipeApproach)
            {
                if (frame.grounded || frame.tick - stepTick >= AirbornePipeTicks)
                {
                    Replan(frame.grounded ? "pipe_approach_landed" : "airborne_pipe_capture_timeout",
                        actor, frame, room, seen, view, frame.physics);
                    return new Command();
                }
                receipt.phase = nearMouth ? "entering_pipe" : "waiting_for_pipe_landing";
                return nearMouth ? new Command { x = step.inward[0], y = step.inward[1] } : new Command();
            }
            if (!nearMouth)
            {
                failureDetail = "pipe_mouth_out_of_range";
                End("blocked", "pipe_approach_lost", frame.tick); return new Command();
            }
            if (!Supported(actor, frame, room, from, TargetSupport(frame)))
            {
                if (WaitForFloorContact(actor, frame, room, seen, view, step)) return new Command();
                // The leading chunk can reach the mouth one update before
                // CorridorClimb. Never push without native support or infer entry.
                var inward = new IntVector2(step.inward[0], step.inward[1]);
                var approach = from - inward;
                var head = room.GetTilePosition(actor.mainBodyChunk.pos);
                var rear = room.GetTilePosition(actor.bodyChunks[1].pos);
                bool inside = step.fromSupport == "corridor" && head == from && rear == approach;
                // A jump into a single-cell throat hands off before the head
                // reaches the mouth. Wait only along the confirmed approach.
                bool lip = step.fromSupport == "pipe" && head == approach && rear == approach - inward &&
                    KnownOpen(room, rear, seen, view) && KnownFloor(room, approach, seen, view);
                if ((inside || lip) && room.GetTile(from).Terrain == Room.Tile.TerrainType.ShortcutEntrance &&
                    KnownOpen(room, approach, seen, view) &&
                    PrimitiveGrid.CorridorContact(room, approach, p => KnownTile(room, p, seen, view)))
                {
                    if (WaitForPipeContact(frame.tick)) return new Command();
                    failureDetail = lip ? "pipe_lip_contact_timeout" : "pipe_mouth_contact_timeout";
                }
                else failureDetail = "pipe_approach_unsupported";
                End("blocked", "pipe_approach_lost", frame.tick); return new Command();
            }
            return new Command { x = step.inward[0], y = step.inward[1] };
        }

        // One deadline per step, even if contact flickers.
        private bool WaitForPipeContact(long tick)
        {
            if (pipeContactGapTick < 0) pipeContactGapTick = tick;
            if (tick - pipeContactGapTick >= 4) return false;
            receipt.phase = "waiting_for_pipe_contact";
            return true;
        }

        private static bool NearPipeMouth(Player actor, Vector2 center, PhysicsProfile physics)
        {
            return Math.Min(Vector2.Distance(actor.mainBodyChunk.pos, center),
                Vector2.Distance(actor.bodyChunks[1].pos, center)) <= ApproachTolerance(physics);
        }
    }
}
