using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    // Native side jumps can turn into a one-cell-high aperture even when the
    // roof does not extend back over the pole. Only the lip face may arrest
    // the head. Require the entire approach column above and below the arc.
    internal static class PoleApertureGeometry
    {
        internal static bool Supported(PhysicsProfile p)
        {
            return p.headRadius == 9f && p.rearRadius == 8f && p.bodyLength == 17f &&
                p.jumpMultiplier == 1f && p.effectiveGravity == .9f && p.airFriction == .999f &&
                p.runSpeed == 4.2f && p.surfaceFriction == .5f;
        }

        internal static string Failure(IntVector2 from, IntVector2 to, Func<IntVector2,bool> known,
            Func<IntVector2,Room.Tile> read)
        {
            int side = Math.Sign(to.x - from.x), distance = Math.Abs(to.x - from.x);
            if (to.y != from.y + 1 || (distance != 2 && distance != 3)) return "invalid_span";
            if (!known(to) || !known(from)) return "unobserved_endpoint";
            if (!read(from).verticalBeam) return "missing_pole";
            var next = to + new IntVector2(side,0);
            if (!known(next) || !TerrainContact.DryOpen(read(next))) return "unsafe_destination";
            if (distance == 2 ? read(next).Terrain != Room.Tile.TerrainType.ShortcutEntrance :
                read(next).Terrain != Room.Tile.TerrainType.Air) return "destination_type";
            var up = new IntVector2(0,1);
            if (!known(to + up) || !known(to - up) || !read(to + up).Solid || !read(to - up).Solid ||
                !TerrainContact.DryOpen(read(to)) || read(to).Terrain != Room.Tile.TerrainType.Air) return "lip_shape";
            for (int i = 0; i < distance; ++i)
                for (int j = -1; j <= 3; ++j)
                {
                    var point = from + new IntVector2(side * i,j);
                    if (!known(point)) return "unobserved_approach";
                    var tile = read(point);
                    if (tile.Terrain != Room.Tile.TerrainType.Air || !TerrainContact.DryOpen(tile)) return "obstructed_approach";
                }
            return null;
        }
    }

    internal sealed partial class PrimitiveGrid
    {
        private PrimitiveEdge PoleAperture(PrimitiveNode from, int side)
        {
            if (!PoleApertureGeometry.Supported(physics)) return null;
            for (int distance = 2; distance <= 3; distance++)
            {
                var lip = from.tile + new IntVector2(side * distance,1);
                if (PoleApertureGeometry.Failure(from.tile, lip, knownTile, readTile) != null || !Corridor(lip)) continue;
                var next = lip + new IntVector2(side,0);
                if (distance == 2 ? !PlayerMouth(next) || ShortcutDirection(next) != new IntVector2(-side,0) :
                    !Corridor(next)) continue;
                var edge = Edge("JumpTo",from,new PrimitiveNode(lip,"corridor"),28,20);
                edge.step.launchMode = edge.step.InferredLaunchMode();
                edge.step.inward = new[]{side,0};
                edge.step.poleAperture = true;
                return edge;
            }
            return null;
        }
    }

    internal sealed partial class PrimitiveExecutor
    {
        private Command AlignPoleAperture(Player actor, Observation frame, Room room, HashSet<IntVector2> seen,
            Rect view, IntVector2 from, IntVector2 to, bool atTakeoff)
        {
            string failure = !PoleApertureGeometry.Supported(frame.physics) ? "unsupported_physics" :
                PoleApertureGeometry.Failure(from,to,p => ObserveTile(room,p,seen,view),p => room.GetTile(p));
            if (failure != null)
            {
                failureDetail = failure;
                End("blocked","pole_aperture_changed",frame.tick);
                return new Command();
            }
            // Calibrated with both facing directions at offsets -5/0/+5.
            // Launching lower can transfer to a neighboring stacked pipe.
            float y = actor.mainBodyChunk.pos.y - to.y * 20f;
            if (atTakeoff && frame.animation == "ClimbOnBeam" && y >= -5f && y <= -1f &&
                Math.Abs(actor.mainBodyChunk.pos.x - room.MiddleOfTile(from).x) <= 5f)
                return null;
            receipt.phase = "aligning_pole_aperture";
            return new Command { y = y < -5f ? 1 : y > -1f ? -1 : 0 };
        }
    }
}