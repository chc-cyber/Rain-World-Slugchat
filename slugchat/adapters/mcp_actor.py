"""Thin 4+1 MCP adapter over ActorRuntime (Scheme I: session, play, look, tactics + optional manual_move)."""

from __future__ import annotations

from contextlib import asynccontextmanager
import os
from typing import Any, Literal

from mcp.server.fastmcp import FastMCP
from mcp.types import InitializedNotification

from slugchat.runtime.actor_runtime import ActorRuntime

ACTOR_V2_INSTRUCTIONS = """Play as an embodied slugcat from your own sight, witnessed memory, and attributed teammate reports.
1. Call session(action="join", display_name=...) once; wait via play() for story_ready or sandbox_ready.
2. Each turn, use play(do=..., say=..., wait_sec=25): pass an option id like "s18:2" or semantic action (incl. "drop Rock" / "attack GreenLizard"), speak optionally (prefix "@P2" or "@Name" to mention/wake only one teammate), optionally set until=["see:Spear"] / ["food_sufficient"], and wait for the next decision moment.
3. On cycle_settlement or cycle_retry_available, pass cycle_prompt.confirm via play(do="continue_cycle"|"abandon_cycle", confirm=..., summary=...).
4. Use look(what="self"|"surroundings"|"memory"|"chat"|"blocker") for read-only details without advancing time.
5. Use tactics(stance=...) to adjust danger/combat posture without cancelling your current plan.
6. Call session(action="leave") when finished."""


def create_actor_v2_server(
    *,
    port: int | None = None,
    enable_manual_move: bool | None = None,
    enable_hud: bool = True,
) -> FastMCP:
    if enable_manual_move is None:
        enable_manual_move = os.environ.get("SLUGCHAT_DISABLE_MANUAL_MOVE") != "1"

    runtime = ActorRuntime(port=port, enable_hud=enable_hud)

    @asynccontextmanager
    async def lifespan(_server: FastMCP):
        runtime.start()
        try:
            yield
        finally:
            await runtime.close()

    server = FastMCP("Slugchat v2", lifespan=lifespan, instructions=ACTOR_V2_INSTRUCTIONS)

    async def on_initialized(_notification: Any) -> None:
        if runtime.hud is not None:
            runtime.hud.mark_initialized()

    server._mcp_server.notification_handlers[InitializedNotification] = on_initialized

    async def session(
        action: Literal["join", "status", "leave"],
        display_name: str = "Slugchat",
        profile: str | None = None,
    ) -> dict[str, Any]:
        """Join the game roster, check connection/seat status, or leave and restore manual control."""
        return await runtime.session_action(action=action, display_name=display_name, profile=profile)

    async def play(
        do: str | dict[str, Any] | None = None,
        say: str | None = None,
        wait_sec: float = 25.0,
        until: list[str] | None = None,
        note: str | None = None,
        reflect_after: int | None = None,
        pace: Literal["quiet", "normal", "curious"] | None = None,
        confirm: str | None = None,
        summary: str | None = None,
    ) -> dict[str, Any]:
        """One game turn: validate/apply `do`, send `say` (prefix `@P2` or `@Name` to target one teammate), and wait up to `wait_sec` (0 = immediate receipt)."""
        return await runtime.play(
            do=do,
            say=say,
            wait_sec=wait_sec,
            until=until,
            note=note,
            reflect_after=reflect_after,
            pace=pace,
            confirm=confirm,
            summary=summary,
        )

    async def look(
        what: Literal["self", "surroundings", "memory", "chat", "blocker"] = "self",
    ) -> dict[str, Any]:
        """Read-only inspection of body, visible camera, local map memory, chat history, or current blocker."""
        return await runtime.look(what=what)

    async def tactics(
        stance: Literal["ghost", "skirmisher", "hunter", "guardian"] | None = None,
        rescue: bool | None = None,
        preference: Literal["native_default", "evade_first", "deter_with_rock", "spear_counter", "prioritize_rescue"] | None = None,
        courage: int | None = None,
        retreat_bias: Literal["leave_room", "high_ground", "stay_near_ally"] | None = None,
        loadout: Literal["light", "deter", "armed"] | None = None,
    ) -> dict[str, Any]:
        """Adjust native danger/combat stance or rescue flag without stopping your current action."""
        return await runtime.set_tactics(
            stance=stance,
            rescue=rescue,
            preference=preference,
            courage=courage,
            retreat_bias=retreat_bias,
            loadout=loadout,
        )

    server.add_tool(session)
    server.add_tool(play)
    server.add_tool(look)
    server.add_tool(tactics)

    if enable_manual_move:
        async def manual_move(
            plan_id: str,
            steps: list[dict[str, Any]],
            success: dict[str, Any] | None = None,
            previous_attempt: str | None = None,
            expected_start: dict[str, Any] | None = None,
        ) -> dict[str, Any]:
            """Execute a bounded low-level key script for a blocked plan_id. First attempt requires `success` (e.g. {"kind": "floor"}); revisions pass prior `attemptId` as `previous_attempt`."""
            return await runtime.manual_move(
                plan_id=plan_id,
                steps=steps,
                success=success,
                previous_attempt=previous_attempt,
                expected_start=expected_start,
            )

        server.add_tool(manual_move)

    for tool_name in ("session", "play", "look", "tactics", *(("manual_move",) if enable_manual_move else ())):
        tool = server._tool_manager.get_tool(tool_name)
        if tool is not None:
            tool.parameters["additionalProperties"] = False

    return server


if __name__ == "__main__":
    create_actor_v2_server().run(transport="stdio")
