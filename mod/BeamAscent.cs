using System;
using System.Diagnostics;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    public sealed class BeamAscentHint
    {
        public int column, targetY;
    }

    public sealed class BeamAscentObservation
    {
        public int column, startY, targetY;
        public string source;
        public bool upApplied, bothChunksRising;
    }

    public sealed class BeamExitBlock
    {
        public int column, targetY;
        public float threatY;
        public string creatureId;
    }

    internal static class BeamAscent
    {
        internal const int ScanTiles = 12;

        internal static int? End(int start, int? target, Func<int, bool> watched, Func<int, bool> open,
            Func<int, bool> beam)
        {
            for (int row = start; row <= start + ScanTiles; row++)
            {
                if (!watched(row) || !open(row)) return null;
                if (!beam(row)) return row > start ? (int?)(row - 1) : null;
                if (row == target) return row;
            }
            return null;
        }

        internal static bool Occupied(BeamAscentObservation segment, Vector2 head, Vector2 foe,
            bool openLine, bool openAtEnd)
        {
            if (segment == null || !openLine || !openAtEnd || foe.y <= head.y + 8f) return false;
            float column = segment.column * 20 + 10, end = segment.targetY * 20 + 10;
            return Math.Abs(foe.x - column) <= 23f && foe.y >= segment.startY * 20 + 10 && foe.y <= end + 25f;
        }

        internal static BeamAscentObservation Observe(Room room, Observation frame, Observation previous,
            Control control, Func<Vector2, bool> observed)
        {
            if (!NativeMovement.OnVerticalBeam(frame) || frame.status != "ready" || frame.carried ||
                frame.room != frame.viewRoom) return null;
            string source;
            bool upApplied;
            var input = control.ReadBeamAscent(frame, out source, out upApplied);
            if (input == null) return null;
            var head = room.GetTilePosition(new Vector2(frame.x, frame.y));
            var foot = room.GetTilePosition(new Vector2(frame.footX, frame.footY));
            var contact = room.GetTile(head).verticalBeam ? head : foot;
            if (!room.GetTile(contact).verticalBeam || !OnColumn(frame, contact.x)) return null;
            bool explicitSegment = input.beamAscent != null;
            if (explicitSegment && (input.beamAscent.column != contact.x || input.beamAscent.targetY < contact.y)) return null;
            Func<int, IntVector2> at = row => new IntVector2(contact.x, row);
            var end = End(contact.y, explicitSegment ? (int?)input.beamAscent.targetY : null,
                row => row >= 0 && row < room.TileHeight && observed(room.MiddleOfTile(at(row))),
                row => !room.GetTile(at(row)).Solid && !room.GetTile(at(row)).wormGrass,
                row => room.GetTile(at(row)).verticalBeam);
            if (!end.HasValue || explicitSegment && end.Value != input.beamAscent.targetY) return null;
            return new BeamAscentObservation { column = contact.x, startY = contact.y, targetY = end.Value,
                source = source, upApplied = upApplied,
                bothChunksRising = previous != null && previous.room == frame.room && previous.tick + 1 == frame.tick &&
                    NativeMovement.OnVerticalBeam(previous) && OnColumn(previous, contact.x) &&
                    BothRising(previous.y, previous.footY, frame.y, frame.footY) };
        }

        internal static bool OnColumn(Observation frame, int column)
        {
            float center = column * 20 + 10;
            return Math.Abs(frame.x - center) <= 16f && Math.Abs(frame.footX - center) <= 16f;
        }

        internal static bool BothRising(float oldHead, float oldFoot, float head, float foot)
        { return head - oldHead >= .5f && foot - oldFoot >= .5f; }
    }

    internal sealed partial class Control
    {
        private bool BlocksBeamInput(Command input)
        {
            var block = latest.beamExitBlock;
            if (block == null || input == null || input.x != 0 || input.y <= 0 || !NativeMovement.OnVerticalBeam(latest))
                return false;
            return BeamAscent.OnColumn(latest, block.column) &&
                (input.beamAscent == null || input.beamAscent.column != block.column ||
                 Math.Max(input.beamAscent.targetY * 20f + 35f, latest.y + 27f) >= block.threatY);
        }

        internal Command ReadBeamAscent(Observation frame, out string source, out bool upApplied)
        {
            lock (gate)
            {
                source = null;
                upApplied = false;
                if (latest.status != "ready" || latest.defenseActive || latest.slot != frame.slot ||
                    latest.room != frame.room || latest.storySession != frame.storySession) return null;
                if (frame.appliedInput != null && frame.appliedInputFinal && frame.appliedInput.x == 0 && frame.appliedInput.y > 0)
                {
                    source = frame.appliedInput.source;
                    upApplied = true;
                    return new Command { y = frame.appliedInput.y };
                }
                return null;
            }
        }
    }
}
