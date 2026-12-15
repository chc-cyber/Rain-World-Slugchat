using System;
using System.Diagnostics;
using RWCustom;

namespace Slugchat
{
    public sealed partial class SupportNavigation
    {
        public long id;
        public string kind, support;
        public int x, y;
        public Landmark mouth;
        public bool corridorSupported;

        internal static bool CanMove(Observation state)
        {
            if (state.breathControl || state.breathSurfacing) return false;
            if (state.submersion <= .12f) return true;
            var terrain = state.habitat == null ? null : state.habitat.supportTerrain;
            if (terrain == null || terrain.waterSurface == null || terrain.waterInverted ||
                terrain.waterLethal || terrain.waterBrine || !state.waterSurface.HasValue) return false;
            float surface = state.waterSurface.Value;
            return state.air >= Math.Max(.65f, (state.breathReserve ?? 0f) + .1f) &&
                state.y >= surface - 12f && state.y <= surface + 20f &&
                state.footY >= surface - 25f && state.footY <= surface + 17f;
        }

        internal bool Offers(int? tileX, int? tileY)
        {
#if SLUGCHAT_QA
            return tileX == x && tileY == y || kind == "hunt" && alternatives != null &&
                Array.Exists(alternatives, option => option.x == tileX && option.y == tileY);
#else
            return tileX == x && tileY == y;
#endif
        }
    }

    public sealed partial class Plugin
    {
        private void OfferSupportNavigation(Observation state, Room current, IntVector2 point, string kind, long id,
            Passage passage = null)
        {
            if (Role(state.slot) == null || state.status != "ready" || state.viewSource != "actor_room" ||
                state.carried || !SupportNavigation.CanMove(state) ||
                DangerLevels.IsEmergency(state.danger) || point.x < 0 || point.y < 0 ||
                point.x >= current.TileWidth || point.y >= current.TileHeight ||
                !Visible(current, current.MiddleOfTile(point))) return;
            var tile = current.GetTile(point);
            if (tile.Solid || tile.wormGrass || tile.Terrain == Room.Tile.TerrainType.ShortcutEntrance) return;
            var below = new IntVector2(point.x, point.y - 1);
            var terrain = state.habitat == null ? null : state.habitat.supportTerrain;
            string support = null;
            if (tile.AnyWater)
            {
                if (!tile.WaterSurface || terrain == null || terrain.waterInverted ||
                    terrain.waterLethal || terrain.waterBrine) return;
                support = "water";
            }
            else if (NativeMovement.FloorSlope(current, point)) support = "slope";
            else if (below.y >= 0 && Visible(current, current.MiddleOfTile(below)))
            {
                if (NativeMovement.FloorSlope(current, below))
                {
                    point = below;
                    support = "slope";
                }
                else if (HasFloor(current, below.x, below.y)) support = "floor";
            }
            if (support == null && tile.horizontalBeam && (!tile.verticalBeam || NativeMovement.OnHorizontalBeam(state)))
            {
                var above = new IntVector2(point.x, point.y + 1);
                if (NativeMovement.Open(current, above, p => Visible(current, current.MiddleOfTile(p))))
                    support = state.animation == "HangFromBeam" && NativeMovement.Open(current, below) ? "beam_hang" : "beam_stand";
                else if (NativeMovement.Open(current, below, p => Visible(current, current.MiddleOfTile(p))))
                    support = "beam_hang";
            }
            if (support == null && tile.verticalBeam) support = "beam";
            if (support == null && passage == null) return;
            Landmark mouth = null;
            if (passage != null)
            {
                var visible = state.habitat == null ? null : state.habitat.visible;
                if (visible == null) return;
                mouth = Array.Find(visible, mark => mark.kind == passage.kind && mark.tileX == passage.tileX &&
                    mark.tileY == passage.tileY && mark.inwardX == passage.inwardX && mark.inwardY == passage.inwardY);
                if (mouth == null) return;
                mouth = new Landmark { kind = mouth.kind, tileX = mouth.tileX, tileY = mouth.tileY,
                    inwardX = mouth.inwardX, inwardY = mouth.inwardY };
            }
            state.supportNavigation = new SupportNavigation { kind = kind, id = id, x = point.x, y = point.y,
                support = support ?? "floor", mouth = mouth, corridorSupported = true };
        }

        private static long SupportPointId(IntVector2 point)
        { return ((long)(point.x + 1) << 20) + point.y + 1; }

        private void OfferWaitSupport(Observation state, Room current, IntVector2 point, long id)
        {
            OfferSupportNavigation(state, current, point, "wait", id);
            if (state.supportNavigation == null)
                OfferSupportNavigation(state, current, new IntVector2(point.x, point.y - 1), "wait", id);
        }
    }
}
