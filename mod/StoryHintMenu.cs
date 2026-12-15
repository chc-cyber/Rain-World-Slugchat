using System.Runtime.CompilerServices;
using Menu;
using UnityEngine;

namespace Slugchat
{
    internal sealed partial class Control
    {
        internal void CycleStoryHints()
        {
            lock (gate)
            {
                storyHints = storyHints == "ask" ? "silent" : storyHints == "silent" ? "gentle" : "ask";
                if (latest != null) latest.storyHints = storyHints;
            }
        }
    }

    public sealed partial class Plugin
    {
        private readonly ConditionalWeakTable<PauseMenu, HintRow> hintRows =
            new ConditionalWeakTable<PauseMenu, HintRow>();

        private int HintSeats(PauseMenu menu)
        {
            if (menu.continueButton == null || menu.game == null || menu.game.Players == null ||
                MenuAgentRegistry.ActiveMode != MenuAgentRegistry.StoryMode) return 0;
            int mask = 0;
            foreach (var player in menu.game.Players)
            {
                var state = player == null ? null : player.state as PlayerState;
                if (state == null || state is MoreSlugcats.PlayerNPCState) continue;
                int slot = state.playerNumber + 1;
                var route = RoleControl(slot);
                if (route == null) continue;
                bool assigned = MenuAgentRegistry.IsManaged ? MenuAgentRegistry.IsAssigned(slot) :
                    route.HasActorAssignment(slot) || (slot == 1 && route.Solo);
                if (assigned) mask |= 1 << slot;
            }
            return mask;
        }

        private void UpdateStoryHints(On.Menu.PauseMenu.orig_Update orig, PauseMenu menu)
        {
            orig(menu);
            var row = hintRows.GetOrCreateValue(menu);
            row.Sync(this, menu, HintSeats(menu));
        }

        private void SignalStoryHints(On.Menu.PauseMenu.orig_Singal orig, PauseMenu menu,
            MenuObject sender, string message)
        {
            if (message != "SLUGCHAT_HINTS") { orig(menu, sender, message); return; }
            HintRow row;
            if (sender == null || !hintRows.TryGetValue(menu, out row)) return;
            int slot = System.Array.IndexOf(row.buttons, sender);
            if (slot < 1 || (HintSeats(menu) & (1 << slot)) == 0) return;
            RoleControl(slot).CycleStoryHints();
            menu.PlaySound(SoundID.MENU_Button_Standard_Button_Pressed);
        }

        private sealed class HintRow
        {
            internal readonly SimpleButton[] buttons = new SimpleButton[5];
            private SimpleButton anchor;
            private MenuObject previousUp;
            private int mask;
            public HintRow() { }

            internal void Sync(Plugin plugin, PauseMenu menu, int seats)
            {
                // Exit confirmation removes Continue and creates a new one on cancellation.
                if (anchor != menu.continueButton || seats != mask)
                {
                    var page = menu.pages[0];
                    if (anchor != null && System.Array.IndexOf(buttons, anchor.nextSelectable[1]) > 0)
                        anchor.nextSelectable[1] = previousUp;
                    for (int i = 1; i <= 4; i++)
                    {
                        var old = buttons[i];
                        if (old == null) continue;
                        if (menu.selectedObject == old) menu.selectedObject = menu.continueButton ?? menu.confirmNoButton;
                        if (page.lastSelectedObject == old) page.lastSelectedObject = menu.selectedObject;
                        old.RemoveSprites();
                        page.RemoveSubObject(old);
                        buttons[i] = null;
                    }
                    anchor = menu.continueButton;
                    mask = seats;
                    if (mask == 0) return;
                    previousUp = anchor.nextSelectable[1];
                    // Two columns keep all four seats on screen when native buttons shift left.
                    var cells = new SimpleButton[4];
                    int count = 0;
                    for (int i = 4; i >= 1; i--)
                    {
                        if ((mask & (1 << i)) == 0) continue;
                        var position = anchor.pos + new Vector2(anchor.size.x - 196f - 206f * (count % 2),
                            42f * (1 + count / 2));
                        var button = cells[count] = buttons[i] = new SimpleButton(menu, page, "", "SLUGCHAT_HINTS",
                            position, new Vector2(196f, 30f));
                        page.subObjects.Add(button);
                        button.nextSelectable[3] = anchor;
                        button.nextSelectable[1] = previousUp == anchor ? button : previousUp;
                        if (count == 0) anchor.nextSelectable[1] = button;
                        if (count % 2 == 1)
                        {
                            cells[count - 1].nextSelectable[0] = button;
                            button.nextSelectable[2] = cells[count - 1];
                        }
                        if (count >= 2)
                        {
                            cells[count - 2].nextSelectable[1] = button;
                            button.nextSelectable[3] = cells[count - 2];
                        }
                        count++;
                    }
                }
                for (int slot = 1; slot <= 4; slot++)
                {
                    var button = buttons[slot];
                    if (button == null) continue;
                    string hints = plugin.RoleControl(slot).StoryHints;
                    bool zh = menu.CurrLang == InGameTranslator.LanguageID.Chinese;
                    string label = zh ? (hints == "ask" ? "问我再说" : hints == "silent" ? "不提示" : "轻度提示")
                        : (hints == "ask" ? "On request" : hints == "silent" ? "Off" : "Gentle");
                    button.menuLabel.text = "P" + slot + (zh ? " 剧情提示 · " : " Story hints · ") + label;
                    button.buttonBehav.greyedOut = anchor.buttonBehav.greyedOut;
                }
            }
        }
    }
}
