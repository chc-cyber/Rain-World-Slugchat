using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    public sealed class DryCorridorHint
    {
        public int column, direction;
        public int? outletX;
    }

    public sealed class DryCorridorObservation
    {
        public string phase, reason;
        public int column, firstRow, exitRow, direction, x, y;
        public int? outletX;
        public bool jump;
        public long startedTick, lastProgressTick;
    }

}
