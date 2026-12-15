namespace Slugchat
{
    public sealed partial class Plugin
    {
        private void QueueNativeNavigation(Observation frame, Player actor, NavigationTarget target, string source)
        {
            var driver = RoleControl(ActorSlot(actor));
            if (driver != null) driver.SetNativeNavigation(frame, target, source);
        }
    }
}
