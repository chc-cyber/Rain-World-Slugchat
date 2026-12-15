"""Supervise one native primitive route for a selected visible mouth."""
from time import monotonic
from food_support_route import SupportRoute, SupportWait
from support_graph import plan_portal_support_route
from threat_state import emergency_danger
from exploration_state import ExitPosture
from support_graph import current_support
from journey_memory import portal_key


class RoomMovement:
    @staticmethod
    def exit_posture(state, mouth):
        support = current_support(state)
        if support is None:
            return None
        arrival = state.get("ownArrival") or {}
        return ExitPosture(state["room"], mouth, portal_key(arrival) if arrival.get("room") == state["room"] else None,
                           (support.kind, support.x, support.y))

    def local_exit_blocks(self, state):
        return self.route_obstructions.blocked_exits(state)

    def remember_exit_failure(self, state, goal):
        if not goal.paused and not emergency_danger(state):
            self.goal_cooldowns[goal.room, goal.key] = state["tick"] + self.GOAL_RETRY_DELAY

    def wait_for_native_plan(self, state, goal, diagnostic):
        reason = diagnostic.get("reason") or "native_plan_unavailable"
        if reason in ("waiting_for_support", "waiting_for_shelter_door", "waiting_for_planner"):
            if goal.support_wait is None:
                goal.support_wait = SupportWait()
            if not goal.support_wait.expired(state, goal.key, monotonic(), reason):
                if reason == "waiting_for_shelter_door":
                    return "wait_for_shelter_door", {"frames": 8}
                return reason, {"frames": 1}
            reason += "_timeout"
        self.finish_goal(state, reason)
        return None

    def portal_support_move(self, state, goal, mark, candidate=None, *, complete_only=False):
        if not mark:
            return None
        if goal.support_route is None:
            detail = {}
            candidate = candidate or plan_portal_support_route(state, mark, diagnostic=detail)
            if candidate is None:
                return self.wait_for_native_plan(state, goal, detail)
            goal.support_wait = None
            goal.support_route = SupportRoute(candidate, state, portal=mark)
            self.goal_event(state, "navigation_support_started", candidate.reason)
        route = goal.support_route
        _, status, move = self.step_support(state, route, "navigation_support")
        if status == "blocked":
            self.finish_goal(state, route.failure or "native_navigation_blocked")
        elif status == "arrived":
            goal.support_route = None
        if move:
            self.brain.target = goal.key
        return move

    def step_support(self, state, route, event):
        edge = route.edge
        status, move = route.choose(state)
        if status in ("arrived", "blocked", "interrupted"):
            self.support_event(state, event + "_" + status, status, route, edge)
        return edge, status, move

    def support_event(self, state, event, status, route, edge, *, transfer=False):
        self.goal_event(state, event, route.failure or status)
        self.goal_events[-1].update(supportPlan=route.plan.status, supportReceipt=route.receipt,
                                   fromSupport=edge.source.point if edge else None,
                                   toSupport=edge.target.point if edge else None,
                                   supportTransfer=edge.kind if edge else None)

    def note_exit_tunnel(self, state, entry, arrival):
        if self.goal:
            self.goal.via_tunnel = self.goal.via_tunnel_arrival = None
