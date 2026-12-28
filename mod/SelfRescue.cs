using System;
using System.Collections.Generic;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    public sealed class SelfRescueObservation
    {
        public long id, graspTick;
        public long? inputTick, launchTick, throwId, hitTick, releaseTick, recoveredTick;
        public int slot, age, stun;
        public int? inputAge, inputStun;
        public string room, captorId, weaponId, blocker;
        public bool held;

        internal SelfRescueObservation Snapshot() { return (SelfRescueObservation)MemberwiseClone(); }
    }

    public sealed partial class Plugin
    {
        private sealed class SelfRescueAttempt
        {
            internal Player actor;
            internal Creature.Grasp grasp;
            internal Spear spear;
            internal int hand;
            internal SelfRescueObservation receipt;
        }

        private SelfRescueAttempt selfRescue { get { return CurrentRole.selfRescue; } set { CurrentRole.selfRescue = value; } }
        private long selfRescueId;
        private bool nativeSelfRescueInputInstalled;

        private void InstallNativeSelfRescueInput(ILContext method)
        {
            int match = FindNativeSelfRescueInput(method.Body.Instructions);
            if (match < 0)
            {
                Logger.LogWarning("Slugchat self-rescue unavailable: native input site not uniquely recognized");
                return;
            }
            var cursor = new ILCursor(method) { Index = match + 1 };
            cursor.Emit(OpCodes.Ldarg_0);
            cursor.EmitDelegate<Func<Player.InputPackage, Player, Player.InputPackage>>(SelfRescueInput);
            nativeSelfRescueInputInstalled = true;
        }

        private static int FindNativeSelfRescueInput(IList<Instruction> instructions)
        {
            int match = -1;
            for (int i = 0; i < instructions.Count; i++)
            {
                var inputRead = instructions[i].Operand as MethodReference;
                if (instructions[i].OpCode != OpCodes.Call || inputRead == null ||
                    inputRead.DeclaringType.FullName != "RWInput" || inputRead.Name != "PlayerInput" ||
                    inputRead.Parameters.Count != 1 || inputRead.Parameters[0].ParameterType.MetadataType != MetadataType.Int32)
                    continue;
                bool testsThrowEdge = false;
                for (int j = i + 1; j < Math.Min(i + 48, instructions.Count); j++)
                {
                    var edge = instructions[j].Operand as FieldReference;
                    if (edge != null && edge.DeclaringType.FullName == "Player" && edge.Name == "dangerGraspLastThrowButton")
                        testsThrowEdge = true;
                    var nativeThrow = instructions[j].Operand as MethodReference;
                    if (!testsThrowEdge || nativeThrow == null || nativeThrow.DeclaringType.FullName != "Player" ||
                        nativeThrow.Name != "ThrowToGetFree") continue;
                    if (match != -1) return -1;
                    match = i;
                    break;
                }
            }
            return match;
        }

        private bool OwnsSelfRescue(Player actor)
        {
            return nativeSelfRescueInputInstalled && snapshot != null && actor != null && actor == body &&
                room != null && actor.room == room && !actor.dead && !actor.inShortcut && actor.onBack == null &&
                actor.controller == null && !room.game.GamePaused && actor.playerState != null &&
                snapshot.slot == actor.playerState.playerNumber + 1 && CombatScene(snapshot) &&
                control.OwnsSelfRescue(snapshot.slot, storySession, room.abstractRoom.name);
        }

        private SelfRescueAttempt TrackSelfRescueGrasp(Player actor, Creature.Grasp grasp, long observedTick)
        {
            var captor = grasp == null ? null : grasp.grabber;
            if (!(captor is Lizard) || captor.dead || captor.room != room || captor.inShortcut ||
                !NativeCapture.Holds(grasp, actor) || !SeeItem(captor) || !SeeItem(actor)) return null;
            if (selfRescue == null || selfRescue.actor != actor || selfRescue.grasp != grasp)
                selfRescue = new SelfRescueAttempt { actor = actor, grasp = grasp, receipt = new SelfRescueObservation {
                    id = ++selfRescueId, graspTick = observedTick, slot = snapshot.slot, room = room.abstractRoom.name,
                    captorId = ItemId(captor), held = true } };
            var receipt = selfRescue.receipt;
            receipt.age = actor.dangerGraspTime;
            receipt.stun = actor.stun;
            return selfRescue;
        }

        private static int NativeSelfRescueSpearHand(Player actor)
        {
            // ThrowToGetFree chooses the first spear in either hand before considering any other weapon.
            for (int hand = 0; hand < actor.grasps.Length; hand++)
                if (ItemInHand(actor, hand) is Spear) return hand;
            return -1;
        }

        private static string SelfRescueBlocker(int age, int stun, bool spear, bool clearLane, bool throwHeld)
        {
            if (age <= 0 || age >= 30) return "window_expired";
            if (stun >= 30) return "stunned";
            if (!spear) return "ordinary_spear_unavailable";
            if (!clearLane) return "throw_lane_unclear";
            return throwHeld ? "waiting_for_throw_release" : null;
        }

        private static BodyChunk NativeSelfRescueAim(Vector2 origin, BodyChunk[] chunks)
        {
            // Match ThrowToGetFree's strict distance comparison and first-chunk tie order.
            BodyChunk closest = null;
            float distance = Single.MaxValue;
            foreach (var chunk in chunks)
            {
                if (!Custom.DistLess(origin, chunk.pos, distance)) continue;
                closest = chunk;
                distance = Vector2.Distance(origin, chunk.pos);
            }
            return closest;
        }

        private bool SelfRescueLaneClear(Player actor, Creature captor)
        {
            var origin = actor.mainBodyChunk.pos;
            var closest = NativeSelfRescueAim(origin, captor.bodyChunks);
            return closest != null && Visible(room, closest.pos) && room.VisualContact(origin, closest.pos) &&
                AlliesClearOfThrow(origin + Vector2.up * 6f, origin.x < closest.pos.x ? 1 : -1, true, captor);
        }

        private Player.InputPackage SelfRescueInput(Player.InputPackage input, Player actor)
        {
            var role = RoleFor(actor);
            if (role == null || !AssignedGamePlayer(actor, role.number)) return input;
            using (new RoleScope(this, role)) return RoleSelfRescueInput(input, actor);
        }

        private Player.InputPackage RoleSelfRescueInput(Player.InputPackage input, Player actor)
        {
            if (!OwnsSelfRescue(actor)) return input;
            var attempt = TrackSelfRescueGrasp(actor, actor.dangerGrasp, tick + 1);
            if (attempt == null || attempt.receipt.inputTick.HasValue) return input;
            int hand = NativeSelfRescueSpearHand(actor);
            var spear = ItemInHand(actor, hand) as Spear;
            bool usable = spear != null && spear.GetType() == typeof(Spear) && spear.room == room &&
                !spear.slatedForDeletetion && CanThrowItem(actor, spear);
            attempt.receipt.weaponId = ItemId(spear);
            bool clearLane = usable && SelfRescueLaneClear(actor, attempt.grasp.grabber);
            attempt.receipt.blocker = SelfRescueBlocker(actor.dangerGraspTime, actor.stun, usable, clearLane,
                input.thrw || actor.dangerGraspLastThrowButton);
            if (attempt.receipt.blocker != null) return input;

            attempt.spear = spear;
            attempt.hand = hand;
            attempt.receipt.inputTick = tick + 1;
            attempt.receipt.inputAge = actor.dangerGraspTime;
            attempt.receipt.inputStun = actor.stun;
            input.thrw = true;
            control.ObserveSelfRescueInput(snapshot.slot, room.abstractRoom.name, tick + 1,
                ReadGrip(attempt.grasp.grabber, actor, snapshot.slot), input.x, input.y, input.jmp, input.pckp);
            return input;
        }

        private void ObserveNativeSelfRescueThrow(On.Player.orig_ThrowToGetFree orig, Player actor, bool eu)
        {
            var role = RoleFor(actor);
            var attempt = role == null ? null : role.selfRescue;
            bool tracked = attempt != null && actor == attempt.actor && actor.dangerGrasp == attempt.grasp &&
                attempt.receipt.inputTick == tick + 1 && !attempt.receipt.launchTick.HasValue &&
                ItemInHand(actor, attempt.hand) == attempt.spear;
#if SLUGCHAT_QA
            var qaRoom = actor.room;
            var qaHolding = QaCombatWeaponsInHands(actor);
#endif
            orig(actor, eu);
#if SLUGCHAT_QA
            ObserveQaCombatSelfRescue(actor, qaRoom, qaHolding, role == null ? null : role.snapshot);
#endif
            if (!tracked || actor.room != role.room || attempt.spear.room != role.room || attempt.spear.thrownBy != actor ||
                attempt.spear.mode != Weapon.Mode.Thrown || ItemInHand(actor, attempt.hand) == attempt.spear) return;
            var launch = RecordItem("thrown", attempt.spear, attempt.hand, 0, role.snapshot, attempt.receipt);
            if (launch == null) return;
#if SLUGCHAT_QA
            LinkQaCombatSelfRescue(attempt.spear, launch);
#endif
            inFlight[attempt.spear] = launch;
            attempt.receipt.launchTick = launch.tick;
            attempt.receipt.throwId = launch.throwId;
        }

        private SelfRescueAttempt MatchingSelfRescue(Weapon weapon, Creature victim)
        {
            for (int slot = 1; slot <= 4; slot++)
            {
                var role = Role(slot);
                var attempt = role == null ? null : role.selfRescue;
                if (attempt != null && attempt.receipt.launchTick.HasValue && attempt.actor == role.actor &&
                    attempt.spear == weapon && attempt.grasp.grabber == victim) return attempt;
            }
            return null;
        }

        private void ObserveNativeSelfRescue(Observation frame)
        {
            if (!nativeSelfRescueInputInstalled) return;
            if (OwnsSelfRescue(body)) TrackSelfRescueGrasp(body, body.dangerGrasp, tick);
            var attempt = selfRescue;
            if (attempt == null || attempt.actor != body) return;
            var receipt = attempt.receipt;
            receipt.held = NativeCapture.Holds(attempt.grasp, body);
            if (receipt.held && !receipt.inputTick.HasValue && body.dangerGrasp == attempt.grasp && body.dangerGraspTime >= 30)
                receipt.blocker = "window_expired";
            if (!receipt.held && !receipt.releaseTick.HasValue) receipt.releaseTick = tick;
            if (!receipt.held && !receipt.recoveredTick.HasValue && frame.status == "ready" && !frame.carried)
                receipt.recoveredTick = tick;
            frame.selfRescue = receipt.Snapshot();
        }
    }
}
