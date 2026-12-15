using System;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using UnityEngine;

namespace Slugchat
{
    // One physical press may be read by multiple simulation ticks and GUI passes.
    // Ownership is decided on the first edge, not by the current editor visibility.
    internal sealed class ChatEscapePress
    {
        private bool held;
        internal bool Owned { get; private set; }

        internal void Reset() { held = Owned = false; }

        internal bool Observe(bool down, bool typing)
        {
            if (!down) Reset();
            if (!down || held) return false;
            held = true;
            Owned = typing;
            return Owned;
        }

        internal bool Filter(bool pressed, bool escapeSource, bool otherSource)
        {
            return pressed && !(Owned && escapeSource && !otherSource);
        }

        // A keyboard action can lack a map, or report None when recentController
        // is not the keyboard. Neither is evidence of a second physical press.
        internal bool NativeResult(bool typing, bool escapeDown, bool otherSource, out bool cancel)
        {
            cancel = escapeDown && Observe(true, typing);
            return Filter(true, Owned, otherSource);
        }
    }

    public sealed partial class Plugin
    {
        private readonly ChatEscapePress chatEscape = new ChatEscapePress();

        private static bool KeyHeld(KeyCode key)
        {
            // A focused IME field and Rewired do not necessarily agree with Unity's legacy input.
            return Input.GetKey(key) || (Rewired.ReInput.isReady &&
                Rewired.ReInput.controllers.Keyboard.GetKey(key));
        }

        private static readonly System.Reflection.FieldInfo pauseEdge = typeof(RainWorldGame)
            .GetField("lastPauseButton", System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);

        internal static void GuardPauseEdge(RainWorldGame game, bool consumed)
        {
            // Update branches on pressed && !lastPauseButton, then writes the current
            // result back. Guard the edge even if another detour replaces the IL filter.
            if (consumed && pauseEdge != null) pauseEdge.SetValue(game, true);
        }

        private void BeforeChatEscapeUpdate(RainWorldGame game)
        {
            if (!composing && !chatEscape.Owned) return;
            if (KeyHeld(KeyCode.Escape) && chatEscape.Observe(true, composing)) chatHud.EndTyping();
            if (!chatEscape.Owned) return;
            var control = game.rainWorld.options.controls[0];
            // RWInput is internal. Mirror CheckPauseButton(0, false) for this guard only.
            bool pressed = control.GetButton(5) ||
                (control.GetControlPreference() == Options.ControlSetup.ControlToUse.KEYBOARD &&
                 Input.GetKey(KeyCode.Escape));
            GuardPauseEdge(game, pressed && !FilterEscapeSource(control, 5));
        }

        private void ReadChatEscape(Event evt)
        {
            bool escape = evt.keyCode == KeyCode.Escape;
            if (escape && evt.rawType == EventType.KeyUp)
            {
                // Rewired may still deliver the held action after the GUI key-up.
                if (!KeyHeld(KeyCode.Escape)) chatEscape.Reset();
                return;
            }
            bool keyDown = escape && evt.rawType == EventType.KeyDown;
            if (keyDown || evt.type == EventType.Layout)
            {
                if (chatEscape.Observe(keyDown || KeyHeld(KeyCode.Escape), composing)) chatHud.EndTyping();
                if (keyDown && chatEscape.Owned && evt.type == EventType.KeyDown) evt.Use();
            }
        }

        // Patch only these consumers. The death prompt reads per-controller actions
        // directly and can short-circuit before RWInput.CheckPauseButton is reached.
        internal void FilterGameEscape(ILContext method) { FilterChatEscape(method, false); }
        internal void FilterPromptEscape(ILContext method) { FilterChatEscape(method, true); }

        private void FilterChatEscape(ILContext method, bool prompt)
        {
            var instructions = method.Body.Instructions;
            int pause = 0, direct = 0;
            for (int i = instructions.Count - 1; i >= 2; --i)
            {
                var call = instructions[i].Operand as MethodReference;
                if (call == null) continue;
                if (call.FullName == "System.Boolean RWInput::CheckPauseButton(System.Int32,System.Boolean)" &&
                    instructions[i-1].OpCode == OpCodes.Ldc_I4_0 && instructions[i-2].OpCode == OpCodes.Ldc_I4_0)
                {
                    var cursor = new ILCursor(method) { Index = i + 1 };
                    cursor.EmitDelegate<Func<bool, bool>>(ChatPauseResult);
                    pause++;
                }
                else if (prompt && call.FullName == "System.Boolean Options/ControlSetup::GetButton(System.Int32)" &&
                    instructions[i-2].OpCode == OpCodes.Ldelem_Ref)
                {
                    var load = instructions[i-1];
                    bool map = load.OpCode == OpCodes.Ldc_I4_S && Convert.ToInt32(load.Operand) == 11;
                    if (!map && load.OpCode != OpCodes.Ldc_I4_5) continue;
                    // Preserve the receiver alongside the original result, including custom bindings.
                    var cursor = new ILCursor(method) { Index = i - 1 };
                    cursor.Emit(OpCodes.Dup);
                    cursor.Index = i + 2;
                    cursor.Emit(OpCodes.Ldc_I4, map ? 11 : 5);
                    cursor.EmitDelegate<Func<Options.ControlSetup, bool, int, bool>>(ChatPromptResult);
                    direct++;
                }
            }
            if (pause != 1 || (prompt && direct != 2))
                Logger.LogWarning("Unexpected chat Escape input sites in " + method.Method.Name);
        }

        private bool ChatPauseResult(bool pressed)
        {
            if (!pressed || (!composing && !chatEscape.Owned)) return pressed;
            return FilterEscapeSource(RWCustom.Custom.rainWorld.options.controls[0], 5);
        }

        private bool ChatPromptResult(Options.ControlSetup control, bool pressed, int action)
        {
            if (!pressed || (!composing && !chatEscape.Owned)) return pressed;
            return FilterEscapeSource(control, action);
        }

        private bool FilterEscapeSource(Options.ControlSetup control, int action)
        {
            bool escape = KeyHeld(KeyCode.Escape), other = false;
            var sources = control.player == null ? null : control.player.GetCurrentInputSources(action);
            for (int i = 0; sources != null && i < sources.Count; ++i)
            {
                var source = sources[i];
                if (source.controllerType != Rewired.ControllerType.Keyboard) { other = true; continue; }
                var key = source.actionElementMap == null ? KeyCode.None : source.actionElementMap.keyCode;
                if (key == KeyCode.Escape) escape = true;
                else if (key != KeyCode.None && KeyHeld(key)) other = true;
            }
            int mouse;
            if (control.mouseButtonMappings != null &&
                control.mouseButtonMappings.TryGetValue(action == 5 ? "5,1" : "11,1", out mouse) &&
                Rewired.ReInput.controllers.Mouse.GetButton(mouse)) other = true;
            if (!other && (escape || chatEscape.Owned))
            {
                var bound = action == 5 ? control.KeyboardPause : control.KeyboardMap;
                other = bound != KeyCode.None && bound != KeyCode.Escape && KeyHeld(bound);
            }
            bool cancel;
            bool result = chatEscape.NativeResult(composing, escape, other, out cancel);
            if (cancel) chatHud.EndTyping();
            return result;
        }
    }
}
