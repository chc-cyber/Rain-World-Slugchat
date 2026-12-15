"""Actor-scoped play outcomes learned from matched native receipts."""

from contextlib import closing
from dataclasses import replace
import json
from pathlib import Path
import sqlite3
from statistics import median

from actor_session import ActorSessionIdentity
from journey_memory import inward_input, portal_key, room_crossing, route_node, same_footing, story_identity
from memory.history import HISTORY_FILE, OUTCOMES, OUTCOME_FIELDS, PASSAGES, PASSAGE_FIELDS, SCHEMAS, already_archived


DEFAULT_LEG_TICKS = 850
STORE_TIMEOUT_SECONDS = 0.05

NATIVE_SKILL_PHASES = {"jump": ("takeoff", "flight"), "pounce": ("charge", "flight"),
                       "pounce_boost": ("charge", "flight"), "backflip": ("run", "turn", "flight")}


def skill_steps(variant, phases):
    observed = tuple(dict.fromkeys(phases))
    required = NATIVE_SKILL_PHASES[variant]
    if tuple(phase for phase in observed if phase in required) == required:
        throw = ["verify_native_throw"] if variant.endswith("_boost") else []
        return ["prepare_on_ground", *required, *throw, "verify_target_landing"]
    return None


def maneuver_outcome(state, move, result, phases):
    """Only native launch or input-phase evidence is eligible for learning."""
    start = begin_passage(state, move["technique"])
    context = move.get("terrainContext")
    if (not start or not state.get("grounded") or state.get("carried") or not context
            or not result.get("id") or result.get("source") != "exploration"):
        return None
    if result.get("startTick") != state["tick"] or result.get("technique") != move["technique"]:
        return None
    if (result.get("targetX"), result.get("targetY")) != (move["bank"], move["height"]):
        return None
    variant = move["technique"] + ("_boost" if move["boost"] else "")
    launch, landing = result.get("launchTick", 0), result.get("landingTick", 0)
    succeeded = (result["status"] == "succeeded" and state["tick"] < launch < landing
                 and result.get("reason") == "native_landing"
                 and (not move["boost"] or bool(result.get("itemId") and result.get("throwId"))))
    if not succeeded and (result["status"] != "blocked" or not (launch or phases)):
        return None
    recipe = skill_steps(variant, phases) if succeeded else None
    ended = result.get("observedTick") or landing or launch or start["tick"] + 1
    return {**start, "kind": "maneuver", "target": variant, "context": context, "ended": ended,
            "elapsed": (landing if succeeded else ended) - start["tick"],
            "outcome": "succeeded" if succeeded else "blocked",
            "reason": result.get("reason"), "action": result["id"], "recipe": recipe}


def begin_passage(state, target):
    habitat = state.get("habitat") or {}
    scope = story_identity(state)
    session, cycle = state.get("storySession"), habitat.get("cycle")
    if scope is None or session is None or cycle is None or state.get("danger") or state.get("defenseActive"):
        return None
    node = route_node(state)
    return {"identity": scope, "room": state["room"], "exit": target, "cycle": cycle,
            "session": session, "tick": state["tick"], "ingress": node.ingress,
            "footing": node.footing, "zone": [int(state["x"] // 80), int(state["y"] // 60)]}


def confirmed_passage(start, state):
    """Use the committed mouth, live inward input and native destination."""
    if not start or not (crossing := room_crossing(state)):
        return None
    entry, arrival = crossing
    habitat = state.get("habitat") or {}
    scope = story_identity(state)
    if (scope != start["identity"] or habitat.get("cycle") != start["cycle"]
            or state.get("storySession") != start["session"] or entry["room"] != start["room"]
            or portal_key(entry) != start["exit"] or entry["tick"] < start["tick"]
            or entry.get("carried") or arrival.get("carried") or not inward_input(entry)):
        return None
    elapsed = arrival["tick"] - start["tick"]
    return {**start, "destination": arrival["room"], "arrived": arrival["tick"], "duration": elapsed}


class GameplayExperience:
    """Small local store. Opening an empty profile performs no write."""

    def __init__(self, path, identity):
        actor = ActorSessionIdentity.from_actor(identity)
        if actor is None or not actor.persistent:
            raise ValueError("Story actor identity required")
        self.path = Path(path)
        self.identity = actor.actor
        self.actor = json.dumps(self.identity, separators=(",", ":"))

    @classmethod
    def for_actor(cls, directory, identity):
        return cls(Path(directory) / HISTORY_FILE, identity)

    def record(self, sample, run):
        if not sample or sample["identity"] != self.identity:
            return False
        try:
            self.path.parent.mkdir(parents=True, exist_ok=True)
            values = (self.actor, run, sample["session"], sample["room"], sample["exit"], sample["destination"],
                      sample["tick"], sample["arrived"], *sample["zone"], sample["duration"])
            with closing(sqlite3.connect(self.path, timeout=STORE_TIMEOUT_SECONDS)) as db, db:
                db.execute("BEGIN IMMEDIATE")
                if already_archived(db, PASSAGES, dict(zip(PASSAGE_FIELDS, values))):
                    return False
                db.execute(f"CREATE TABLE IF NOT EXISTS {PASSAGES} {SCHEMAS[PASSAGES]}")
                row = db.execute(f"INSERT OR IGNORE INTO {PASSAGES} ({','.join(PASSAGE_FIELDS)}) "
                                 "VALUES (?,?,?,?,?,?,?,?,?,?,?)", values)
                if row.rowcount == 1 and sample.get("ingress") and sample.get("footing"):
                    db.execute("""CREATE TABLE IF NOT EXISTS passage_footing_v1 (
                        passage_id INTEGER PRIMARY KEY, ingress TEXT, posture TEXT, foot_x INTEGER, foot_y INTEGER)""")
                    db.execute("INSERT INTO passage_footing_v1 VALUES (?,?,?,?,?)",
                               (row.lastrowid, sample["ingress"], *sample["footing"]))
                return row.rowcount == 1
        except (OSError, sqlite3.Error):
            return False

    def estimate(self, room, mouth, destination=None, state=None, *, node=None):
        node = route_node(state) if state is not None and node is None else node
        ingress = node.ingress if node else None
        contextual = []
        try:
            if not self.path.is_file():
                return None
            with closing(sqlite3.connect(self.path, timeout=STORE_TIMEOUT_SECONDS)) as db:
                rows = db.execute("""SELECT duration, x_zone, y_zone FROM passages_v1
                    WHERE actor=? AND origin=? AND mouth=? AND (? IS NULL OR destination=?)
                    ORDER BY rowid DESC LIMIT 12""",
                                  (self.actor, room, mouth, destination, destination)).fetchall()
                if ingress and db.execute("SELECT 1 FROM sqlite_master WHERE name='passage_footing_v1'").fetchone():
                    contextual = db.execute("""SELECT p.duration, f.posture, f.foot_x, f.foot_y
                        FROM passages_v1 p JOIN passage_footing_v1 f ON f.passage_id=p.rowid
                        WHERE p.actor=? AND p.origin=? AND p.mouth=? AND (? IS NULL OR p.destination=?) AND f.ingress=?
                        ORDER BY p.rowid DESC LIMIT 12""",
                                            (self.actor, room, mouth, destination, destination, ingress)).fetchall()
        except (OSError, sqlite3.Error):
            return None
        if not rows:
            return None
        if ingress:
            matching = [row for row in contextual if same_footing(node.footing, row[1:])]
        elif state is None:
            matching = []
        else:
            zone = int(state["x"] // 80), int(state["y"] // 60)
            matching = [row for row in rows if row[1:] == zone]
        observed = [row[0] for row in (matching or contextual or rows)]
        typical = round(median(observed))
        # A few fast passes may improve the estimate without relaxing the
        # existing rain budget. Slow evidence can extend the budget at once.
        guarded = max(DEFAULT_LEG_TICKS, max(observed) + 80)
        if len(matching) >= 3:
            guarded = max(DEFAULT_LEG_TICKS // 2, max(observed) + max(80, max(observed) - min(observed)))
        return {"samples": len(observed), "sameStart": len(matching), "expectedTicks": typical,
                "guardedTicks": guarded}

    def passage_prior(self):
        """Predict unknown passages without relaxing the unknown-route rain reserve."""
        if not self.path.is_file():
            return DEFAULT_LEG_TICKS
        try:
            with closing(sqlite3.connect(self.path, timeout=STORE_TIMEOUT_SECONDS)) as db:
                rows = db.execute("SELECT duration FROM passages_v1 WHERE actor=? ORDER BY rowid DESC LIMIT 48",
                                  (self.actor,)).fetchall()
        except (OSError, sqlite3.Error):
            return DEFAULT_LEG_TICKS
        return round(median(row[0] for row in rows)) if len(rows) >= 3 else DEFAULT_LEG_TICKS

    def record_outcome(self, sample, run):
        if sample["identity"] != self.identity:
            return False
        try:
            self.path.parent.mkdir(parents=True, exist_ok=True)
            values = (self.actor, run, sample["kind"], sample["room"], sample["target"],
                      sample.get("context", ""), sample["tick"], sample["ended"], json.dumps(sample))
            with closing(sqlite3.connect(self.path, timeout=STORE_TIMEOUT_SECONDS)) as db, db:
                db.execute("BEGIN IMMEDIATE")
                if already_archived(db, OUTCOMES, dict(zip(OUTCOME_FIELDS, values))):
                    return False
                db.execute(f"CREATE TABLE IF NOT EXISTS {OUTCOMES} {SCHEMAS[OUTCOMES]}")
                db.execute("""CREATE INDEX IF NOT EXISTS play_outcomes_lookup ON play_outcomes_v1
                    (actor, kind, room, target, context)""")
                row = db.execute(f"INSERT OR IGNORE INTO {OUTCOMES} ({','.join(OUTCOME_FIELDS)}) "
                                 "VALUES (?,?,?,?,?,?,?,?,?)", values)
                return row.rowcount == 1
        except (OSError, sqlite3.Error):
            return False

    def outcomes(self, kind, *, room=None, target=None, context=None, limit=24):
        if not self.path.is_file():
            return []
        try:
            with closing(sqlite3.connect(self.path, timeout=STORE_TIMEOUT_SECONDS)) as db:
                rows = db.execute("""SELECT payload FROM play_outcomes_v1 WHERE actor=? AND kind=?
                    AND (? IS NULL OR room=?) AND (? IS NULL OR target=?) AND (? IS NULL OR context=?)
                    ORDER BY rowid DESC LIMIT ?""",
                                  (self.actor, kind, room, room, target, target, context, context, limit)).fetchall()
            return [json.loads(row[0]) for row in rows]
        except (OSError, sqlite3.Error, ValueError):
            return []

    def risk_ticks(self, room, mouth=None, *, node=None):
        rows = self.outcomes("exit" if mouth else "food", room=room, target=mouth, limit=8)
        if mouth and node and node.ingress:
            rows = [row for row in rows if row.get("ingress") == node.ingress
                    and (node.footing is None or same_footing(node.footing, row.get("footing")))]
        penalties = [min(3, row["retries"]) * 55 + 180 * row["threat"] + 360 * row["disabled"]
                     + 200 * (row["outcome"] != "succeeded") for row in rows]
        # Shrink small samples toward no observed risk and favor recent outcomes.
        weights = list(range(len(rows), 0, -1))
        return round(sum(p * w for p, w in zip(penalties, weights)) / (sum(weights) + 3))

    def forage_ticks(self, room):
        rows = [row["elapsed"] for row in self.outcomes("food", room=room, limit=8) if row["outcome"] == "succeeded"]
        if not rows:
            return 0
        return min(1200, round(median(rows)))

    def edge_ticks(self, room, mouth, destination, state=None, *, node=None):
        node = route_node(state) if state is not None and node is None else node
        evidence = self.estimate(room, mouth, destination, state, node=node)
        return (evidence["guardedTicks"] if evidence else DEFAULT_LEG_TICKS) + self.risk_ticks(room, mouth, node=node)

    def terrain_history(self, move):
        rows = self.outcomes("maneuver", target=move.variant, context=move.context, limit=12)
        successes = [row for row in rows if row["outcome"] == "succeeded"]
        # A neutral prior keeps a single lucky landing from changing the choice.
        reliability = (len(successes) + 2) / (len(rows) + 4)
        duration = round(median(row["elapsed"] for row in successes)) if successes else None
        verified = [row for row in successes if row["recipe"]]
        skill = None
        if len(verified) >= 2 and len(successes) / len(rows) >= .8 and rows[0]["outcome"] == "succeeded":
            skill = {"id": f"{move.context}/{move.variant}", "steps": verified[0]["recipe"],
                     "verified": len(verified), "rooms": sorted({row["room"] for row in verified})}
        return {"samples": len(rows), "reliability": reliability, "expectedTicks": duration, "skill": skill}

    def select_terrain(self, candidates):
        if not candidates:
            return None, None
        paired = [(move, self.terrain_history(move)) for move in candidates]
        if any(stats["samples"] >= 2 for _, stats in paired):
            def rank(pair):
                move, stats = pair
                reliability = stats["reliability"] if stats["samples"] >= 2 else .5
                return reliability, bool(stats["skill"]), not move.boost, -(stats["expectedTicks"] or 120)
            best = max(paired, key=rank)
        else:
            best = paired[0]
        move, stats = best
        if stats["skill"]:
            move = replace(move, skill=stats["skill"]["id"])
        return move, stats

    def route_ticks(self, memory, state, route, *, start_node=None):
        node = start_node or route_node(state)
        ticks = 0
        for index, mouth in enumerate(route):
            successor = memory.next_node(node, mouth)
            if successor is None:
                return ticks + DEFAULT_LEG_TICKS * (len(route) - index)
            live = state if index == 0 and start_node is None else None
            ticks += self.edge_ticks(node.room, mouth, successor.room, live, node=node)
            node = successor
        return ticks
