using System;
using RWCustom;
namespace Slugchat
{
    internal sealed partial class RoomTravel
    {
        internal static bool EnclosedExitApproach(Room room, IntVector2 approach, IntVector2 outward, Predicate<IntVector2> known)
        {
            var side = new IntVector2(-outward.y, outward.x);
            var left = approach + side;
            var right = approach - side;
            return outward != new IntVector2(0, 0) && known(left) && known(right) && room.GetTile(left).Solid && room.GetTile(right).Solid;
        }
        internal bool ReservedRoomExit(IntVector2 position)
        {
            if (!room.shortCutsReady || room.shortcuts == null) return false;
            foreach (var pipe in room.shortcuts)
            {
                if (pipe.shortCutType != ShortcutData.Type.RoomExit) continue;
                var mouth = pipe.StartTile;
                var outward = room.ShorcutEntranceHoleDirection(mouth);
                if (position == mouth || position == mouth + outward && EnclosedExitApproach(room, position, outward, Known)) return true;
            }
            return false;
        }
        internal NativeSegmentHint FoodRecovery(IntVector2 goal, NativeSegmentBudget budget, bool allowSlice)
        {
            return QueryNativeSegment(goal, budget);
        }
    }
}
