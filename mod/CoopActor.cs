using System;
using System.Collections.Generic;
using RWCustom;
using UnityEngine;

namespace Slugchat
{
    public sealed class RolePeer
    {
        public int slot;
        public bool visible, audible;
        public bool? rendezvousEligible;
        public float? x, y, footX, footY;
    }

    public sealed partial class Plugin
    {
        private RoleSlot[] roleSlots;
        private RoleSlot scopedRole;
        private RoleSlot CurrentRole { get { return scopedRole ?? roleSlots[1]; } }
        private Control control { get { return CurrentRole.control; } }
        private Player body { get { return CurrentRole.actor; } }
        private Room room { get { return CurrentRole.room; } }
        private Player leader { get { return CurrentRole.partner; } }
        private Observation snapshot { get { return CurrentRole.snapshot; } }
        private bool ready { get { return snapshot != null && snapshot.status == "ready"; } }

        private sealed class SurveyWork
        {
            internal PrimitivePlanner.Session search;
            internal long since;
        }

        private sealed class RoleSlot
        {
            internal readonly int number;
            internal readonly Control control;
            internal readonly InputSource input;
            internal readonly ActorMemory memory;
            internal readonly HashSet<IntVector2> known = new HashSet<IntVector2>(TileComparer.Instance);
            internal readonly EscapeRun escape = new EscapeRun();
            internal readonly FollowTrack follow = new FollowTrack();
            internal readonly ThreatMemory threats = new ThreatMemory();
            internal readonly Dictionary<IntVector2, bool> threatSupport = new Dictionary<IntVector2, bool>();
            internal Player actor, lastActor, partner, combatActor;
            internal Room room, travelRoom, combatRoom;
            internal Observation snapshot;
            internal Habitat habitat;
            internal readonly SurveyWork survey = new SurveyWork();
            internal Danger danger;
            internal Creature predator, attemptedRescue;
            internal Passage entry, arrival, tunnelEntry, tunnelArrival, seenEntry;
            internal SelfRescueAttempt selfRescue;
            internal bool recoveringBreath;
            internal long returningAgreement;

            internal RoleSlot(int number, Control control, ActorMemory memory)
            {
                this.number = number;
                this.control = control;
                this.memory = memory;
                input = new InputSource(control);
            }

            internal void ClearBodyEvidence()
            {
                entry = arrival = tunnelEntry = tunnelArrival = null;
                combatActor = null;
                combatRoom = null;
                attemptedRescue = null;
                selfRescue = null;
                escape.Reset();
            }
        }

        private struct RoleScope : IDisposable
        {
            private readonly Plugin plugin;
            private readonly RoleSlot previous;
            private readonly ViewScope view;

            internal RoleScope(Plugin plugin, RoleSlot role)
            {
                this.plugin = plugin;
                previous = plugin.scopedRole;
                plugin.scopedRole = role;
                view = new ViewScope(plugin, plugin.RoleView(role.actor));
            }

            public void Dispose()
            {
                view.Dispose();
                plugin.scopedRole = previous;
            }
        }

        private void CreateRoleSlots(string memoryPath)
        {
            roleSlots = new RoleSlot[5];
            var messages = new Conversation();
            for (int slot = 1; slot <= 4; slot++)
            {
                var route = new Control(messages, slot) { TraceDecisions = decisionDebugAvailable,
                    TraceRoutes = routeDebugEnabled, AllowShelterReturn = true };
                var memory = new ActorMemory(memoryPath, msg => Logger.LogWarning(msg));
                roleSlots[slot] = new RoleSlot(slot, route, memory);
                route.Publish(new Observation { slot = slot, tick = tick, storySession = storySession }, true);
            }
        }

        private RoleSlot Role(int slot)
        { return roleSlots != null && ActorStatus.ValidSlot(slot) ? roleSlots[slot] : null; }

        internal Control RoleControl(int slot)
        {
            var role = Role(slot);
            return role == null ? null : role.control;
        }

        private RoleSlot RoleFor(Player actor)
        {
            var role = Role(ActorSlot(actor));
            return role != null && role.actor == actor ? role : null;
        }

        private static int ActorSlot(Player actor)
        { return actor != null && !actor.isNPC && actor.playerState != null ? actor.playerState.playerNumber + 1 : 0; }

        private static Player FindActorSlot(RainWorldGame game, int slot)
        {
            if (game == null || game.Players == null || !ActorStatus.ValidSlot(slot)) return null;
            var actor = game.RealizedPlayerOfPlayerNumber(slot - 1);
            return ActorSlot(actor) == slot ? actor : null;
        }

        private static Player RoleFollowTarget(RainWorldGame game, Control route, Player fallback)
        {
            int? target = route == null ? null : route.FollowTargetSlot;
            return target.HasValue ? FindActorSlot(game, target.Value) : fallback;
        }

        private static Player RolePartner(RainWorldGame game, RoleSlot role)
        {
            Player closest = null;
            float distance = float.MaxValue;
            for (int slot = 1; slot <= 4; slot++)
            {
                if (slot == role.number) continue;
                var candidate = FindActorSlot(game, slot);
                if (candidate == null || candidate.dead) continue;
                if (closest == null) closest = candidate;
                if (role.actor.room == null || candidate.room != role.actor.room || candidate.inShortcut) continue;
                float squared = (candidate.mainBodyChunk.pos - role.actor.mainBodyChunk.pos).sqrMagnitude;
                if (squared >= distance) continue;
                closest = candidate;
                distance = squared;
            }
            return RoleFollowTarget(game, role.control, closest);
        }

        private void RecordRolePeers(RainWorldGame game, Observation frame, Player actor)
        {
            if (actor == null || game.Players == null || game.Players.Count < 2) return;
            var peers = new List<RolePeer>(Math.Min(3, game.Players.Count - 1));
            foreach (var entity in game.Players)
            {
                if (entity == null || entity == actor.abstractCreature) continue;
                var state = entity.state as PlayerState;
                if (state == null || state is MoreSlugcats.PlayerNPCState || state.playerNumber < 0 || state.playerNumber > 3) continue;
                var peer = entity.realizedCreature as Player;
                if (peer != null && peer.isNPC) continue;
                bool visible = peer != null && !peer.inShortcut && peer.room == actor.room &&
                    (Visible(peer.room, peer.mainBodyChunk.pos) || Visible(peer.room, peer.bodyChunks[1].pos));
                var reading = new RolePeer { slot = state.playerNumber + 1, visible = visible, audible = CanHearPartner(actor, peer) };
                if (visible)
                {
                    reading.x = peer.mainBodyChunk.pos.x;
                    reading.y = peer.mainBodyChunk.pos.y;
                    reading.footX = peer.bodyChunks[1].pos.x;
                    reading.footY = peer.bodyChunks[1].pos.y;
                }
                peers.Add(reading);
            }
            frame.peers = peers.ToArray();
        }

        private static bool OwnsRoleInput(Player player, RoleSlot role)
        { return ReadyForRoleInput(player, role) && role.control.HasOwner; }

        private static bool ReadyForRoleInput(Player player, RoleSlot role)
        {
            return role != null && player == role.actor && role.room != null && player.room == role.room &&
                role.snapshot != null && role.snapshot.status == "ready" && player.controller == null &&
                !player.inShortcut && player.Consious && !player.dead && !role.room.game.GamePaused;
        }

        private void ResetRoleBody(RoleSlot role)
        {
            if (role.lastActor != null) pendingPassages.Remove(role.lastActor);
            role.actor = role.lastActor = role.partner = null;
            role.room = null;
            role.snapshot = null;
            role.ClearBodyEvidence();
            using (new RoleScope(this, role)) ClearRoute();
        }

        private void ResetStagedRoles()
        {
            for (int slot = 1; slot <= 4; slot++) ResetRoleBody(roleSlots[slot]);
        }
    }
}
