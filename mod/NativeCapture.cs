namespace Slugchat
{
    internal static class NativeCapture
    {
        internal static bool Holds(Creature.Grasp grasp, PhysicalObject victim)
        {
            if (victim == null || grasp == null || grasp.grabbed != victim || grasp.grabber == null ||
                victim.grabbedBy == null || !victim.grabbedBy.Contains(grasp)) return false;
            var hands = grasp.grabber.grasps;
            int hand = grasp.graspUsed;
            return hands != null && hand >= 0 && hand < hands.Length && hands[hand] == grasp;
        }

        internal static bool Grips(Creature captor, PhysicalObject victim)
        {
            if (captor == null || captor.grasps == null) return false;
            foreach (var grasp in captor.grasps)
                if (grasp != null && grasp.grabber == captor && Holds(grasp, victim)) return true;
            return false;
        }
    }
}
