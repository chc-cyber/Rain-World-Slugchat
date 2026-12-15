using System;

namespace Slugchat
{
    public sealed class FlatFloorHint
    {
        public int fromX, toX, row;
        public bool continues;
    }

    public sealed class FlatFloorReceipt
    {
        public long action, epoch, storySession, startedTick, tick;
        public int slot, fromX, toX, row, appliedFrames;
        public string room, status, reason;
    }

}
