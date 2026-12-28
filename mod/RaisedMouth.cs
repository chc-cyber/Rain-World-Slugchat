using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    internal static class OrdinaryJump
    {
        internal static bool Profile(PhysicsProfile p)
        {
            return p.headRadius == 9f && p.rearRadius == 8f && p.bodyLength == 17f &&
                p.effectiveGravity == .9f && p.airFriction == .999f && p.runSpeed == 4.2f &&
                p.jumpImpulse == 4f && p.jumpRearImpulse == 3f && p.jumpHoldBoost == 8f &&
                p.jumpMultiplier == 1f && p.jumpBoostDecay == 1.5f;
        }

        internal static bool VerticalProfile(PhysicsProfile p)
        {
            return p.headRadius == 9f && p.rearRadius == 8f && p.bodyLength == 17f &&
                p.effectiveGravity == .9f && p.airFriction == .999f &&
                p.runSpeed >= 3.5f && p.runSpeed <= 5.5f &&
                p.jumpImpulse == 4f && p.jumpRearImpulse == 3f && p.jumpHoldBoost == 8f &&
                p.jumpMultiplier == 1f && p.jumpBoostDecay == 1.5f;
        }

    }

    // The stacked wall opening admits a native LedgeGrab then LedgeCrawl.
    // Its lower recess cannot be an alternative player shortcut.
    internal static class RaisedMouth
    {
        internal static bool Matches(Room room, IntVector2 from, int side, int span,
            Func<IntVector2,bool> known, Func<IntVector2,Room.Tile> read)
        {
            if (span != 2 && span != 4) return false;
            var mouth = from + new IntVector2((span+1) * side, 3);
            if (Math.Abs(side) != 1 || !known(mouth) || !known(mouth + new IntVector2(0,-2)) ||
                read(mouth).Terrain != Room.Tile.TerrainType.ShortcutEntrance ||
                !room.shortCutsReady || room.shortcuts == null) return false;
            bool exit = false;
            foreach (var pipe in room.shortcuts)
            {
                if (pipe.StartTile == mouth && pipe.shortCutType == ShortcutData.Type.RoomExit) exit = true;
                if (pipe.StartTile == mouth + new IntVector2(0,-2) &&
                    (pipe.shortCutType == ShortcutData.Type.RoomExit || pipe.shortCutType == ShortcutData.Type.Normal))
                    return false;
            }
            if (!exit) return false;
            for (int dx = 0; dx <= span; dx++)
                for (int dy = -1; dy <= 4; dy++)
                {
                    var tile = from + new IntVector2(side * dx, dy);
                    if (!known(tile)) return false;
                    var t = read(tile);
                    if (t.AnyWater || t.wormGrass) return false;
                    // The wide variant launches off a single step above a dry runout.
                    bool wall = dy == -1 ? span == 2 || dx == 0 : dx == span && dy % 2 == 0;
                    if (span == 4 && dy == -1 && dx > 0)
                    {
                        var below = tile + new IntVector2(0,-1);
                        if (!known(below) || !read(below).Solid) return false;
                    }
                    if (wall ? !t.Solid : t.Terrain != Room.Tile.TerrainType.Air ||
                        t.verticalBeam || t.horizontalBeam) return false;
                }
            return true;
        }
    }

    internal sealed partial class PrimitiveGrid
    {
        private PrimitiveEdge RaisedMouthJump(PrimitiveNode from, int side)
        {
            int span = RaisedMouth.Matches(room, from.tile, side, 2, knownTile, readTile) ? 2 : 4;
            if (span == 4 && !RaisedMouth.Matches(room, from.tile, side, span, knownTile, readTile)) return null;
            var lip = from.tile + new IntVector2(span * side, 3);
            if (ShortcutDirection(lip + new IntVector2(side,0)) != new IntVector2(-side,0)) return null;
            foreach (var target in At(lip))
                if (target.support == "corridor")
                {
                    var edge = Edge("JumpTo", from, target, span == 2 ? 34 : 46, span == 2 ? 26 : 38, 6);
                    edge.step.launchMode = "raised_mouth";
                    edge.step.inward = new[] {side,0};
                    return edge;
                }
            return null;
        }
    }

    internal sealed partial class PrimitiveExecutor
    {
        private Command PrepareRaisedMouth(Player actor, Observation frame, Room room, HashSet<IntVector2> seen,
            Rect view, IntVector2 from, IntVector2 to, int side)
        {
            int span = Math.Abs(to.x - from.x);
            if (to != from + new IntVector2(span * side, 3) || !(span == 2 ? OrdinaryJump.VerticalProfile(frame.physics) : OrdinaryJump.Profile(frame.physics)) ||
                !RaisedMouth.Matches(room, from, side, span, p => ObserveTile(room,p,seen,view), p => room.GetTile(p)))
            {
                End("blocked", "raised_mouth_changed", frame.tick);
                return new Command();
            }
            if (!frame.grounded || !actor.standing || frame.jumpStun != 0 || frame.canJump <= 0)
            {
                receipt.phase = "waiting_for_jump_ready";
                return new Command();
            }
            float center = room.MiddleOfTile(from).x;
            if (span == 4)
            {
                receipt.phase = "aligning_raised_mouth";
                float offset = (frame.x - center) * side;
                // A standing start at the center falls into the lower recess.
                // Build speed while the rear still has the launch step.
                if (offset >= 4f && offset <= 9f && frame.vx * side >= 2f &&
                    frame.vx * side <= frame.physics.runSpeed && Math.Abs(frame.footX - center) <= 10f)
                    return null;
                if (offset >= 8f) return new Command { x = -side };
                return new Command { x = side };
            }
            if (Math.Abs(frame.x - center) <= 5f && Math.Abs(frame.footX - center) <= 5f &&
                Math.Abs(frame.vx) <= 2f && Math.Abs(frame.footVx) <= 2f) return null;
            receipt.phase = "aligning_raised_mouth";
            return new Command { x = Steer(actor, center, false, 5f) };
        }

        private bool ClimbingIntoMouth(Player actor, Observation frame, Room room, PrimitiveStep step,
            IntVector2 end, HashSet<IntVector2> seen, Rect view)
        {
            return step.kind == "ClimbBeam" && step.fromSupport == "horizontalBeam" && step.toSupport == "corridor" &&
                receipt.stepIndex + 1 < plan.steps.Length && receipt.inputTick > stepTick &&
                step.takeoffTile[1] == end.y && Math.Abs(step.takeoffTile[0] - end.x) == 1 &&
                KnownOpen(room,end,seen,view) &&
                OwnedLipContact(actor, frame, room, step, plan.steps[receipt.stepIndex+1], end, seen, view);
        }

        private bool OwnedLipContact(Player actor, Observation frame, Room room, PrimitiveStep step,
            PrimitiveStep next, IntVector2 end, HashSet<IntVector2> seen, Rect view)
        {
            if ((frame.animation != "LedgeCrawl" && !(step.kind == "ClimbBeam" && frame.animation == "None")) || !ValidStep(next) || next.kind != "EnterPipe" ||
                next.inward == null || next.inward.Length != 2 || Math.Abs(next.inward[0]) != 1 || next.inward[1] != 0)
                return false;
            var dx = new IntVector2(next.inward[0],0);
            if (step.kind == "ClimbBeam")
            {
                var source = end - dx;
                var rear = room.GetTilePosition(actor.bodyChunks[1].pos);
                if (source.x != step.takeoffTile[0] || !KnownOpen(room,source,seen,view) ||
                    !room.GetTile(source).horizontalBeam || rear.x != source.x ||
                    rear.y < source.y - 1 || rear.y > source.y) return false;
            }
            var mouth = end + dx;
            return next.takeoffTile[0] == mouth.x && next.takeoffTile[1] == mouth.y &&
                KnownOpen(room,mouth,seen,view) && room.GetTile(mouth).Terrain == Room.Tile.TerrainType.ShortcutEntrance &&
                (room.GetTilePosition(actor.mainBodyChunk.pos) == end - dx ||
                 room.GetTilePosition(actor.mainBodyChunk.pos) == end) &&
                (step.kind == "ClimbBeam" ? BodyValid(actor,frame.physics,room) &&
                    room.GetTile(end).horizontalBeam &&
                    PrimitiveGrid.CorridorContact(room,end,p => ObserveTile(room,p,seen,view)) :
                    CaptureObserved(actor,frame,room,step,seen,view));
        }
    }
}
