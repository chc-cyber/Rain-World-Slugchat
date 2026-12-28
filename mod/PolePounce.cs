using System;
using RWCustom;

namespace Slugchat
{
    // Full dry charge from a supported lip to the bottom of a suspended pole.
    internal static class PolePounce
    {
        internal const string Mode = "pole_pounce";

        internal static string Failure(PhysicsProfile physics, IntVector2 from, IntVector2 to,
            Func<IntVector2,bool> known, Func<IntVector2,Room.Tile> read)
        {
            if (!OrdinaryJump.VerticalProfile(physics) || physics.pounceImpulse != 9f || physics.pounceAirSpeed != 4f)
                return "pounce_grip_profile";
            if (to.y != from.y || Math.Abs(to.x-from.x) != 7) return "pounce_grip_span";
            if (!known(to) || !read(to).verticalBeam) return "pounce_grip_missing";
            int side = Math.Sign(to.x-from.x);
            // Require a clear rear swing, no intervening grips or mouths and
            // a continuous grab column for the subsequent upward command.
            for (int i=-1; i<=7; i++)
                for (int j=i<=0 ? 0 : -1; j<=2; j++)
                {
                    var p=from+new IntVector2(i*side,j);
                    if (!known(p)) return "pounce_grip_unobserved";
                    var tile=read(p);
                    if (!TerrainContact.DryOpen(tile) || tile.Terrain != Room.Tile.TerrainType.Air ||
                        tile.horizontalBeam || tile.verticalBeam != (i==7 && j>=0))
                        return "pounce_grip_path_changed";
                }
            return null;
        }
    }
}
