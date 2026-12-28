"""Check import boundaries and module state without importing the game or its SDK."""

import ast
from importlib.util import resolve_name
from pathlib import Path
import sys

FORBIDDEN = set("""
    slugchat_mcp mcp_profiles mcp_companion mcp_diagnostics
    intent_runtime intent_lifecycle intent_commands intent_choices intent_survival
    event_stream p1_event_wait api_actor codex_actor codex_companion actor_client legacy
""".split())


def executor_root(source):
    """The public tree mirrors the ZIP. The development checkout keeps its old imports."""
    return source / "executor" if (source / "executor").is_dir() else source


PACKAGE = executor_root(Path(__file__).resolve().parents[1]) / "slugchat"


def imported(node, package):
    if isinstance(node, ast.Import):
        yield from (a.name for a in node.names)
    elif isinstance(node, ast.ImportFrom):
        base = resolve_name("." * node.level + (node.module or ""), package)
        if base != package or node.module:
            yield base
        # "from . import peer" has no node.module. Resolve the alias too.
        yield from (f"{base}.{a.name}" for a in node.names)
    elif isinstance(node, ast.Call) and node.args:
        func = node.func
        name = getattr(func, "id", None) or getattr(func, "attr", None)
        literal = node.args[0]
        if (name in {"__import__", "import_module"} and isinstance(literal, ast.Constant)
                and isinstance(literal.value, str)):
            yield resolve_name(literal.value, package)


def immutable(value):
    if isinstance(value, (ast.Constant, ast.Name, ast.Lambda)):
        return True
    if isinstance(value, ast.Tuple):
        return all(map(immutable, value.elts))
    if isinstance(value, ast.BinOp):
        return immutable(value.left) and immutable(value.right)
    if isinstance(value, ast.UnaryOp):
        return immutable(value.operand)
    if isinstance(value, ast.Subscript):
        return isinstance(value.value, ast.Name) and value.value.id == "Literal"
    if isinstance(value, ast.Call):
        if not isinstance(value.func, ast.Name):
            return False
        if value.func.id == "tuple":
            return all(map(immutable, value.args))
        return value.func.id in {"frozenset", "TypeVar", "NewType", "namedtuple"}
    return False


def static_metadata(module, name, value, is_package):
    # Existing package exports and literal timing tables are declarations, not runtime stores.
    if is_package and name == "__all__" and isinstance(value, ast.List):
        return all(isinstance(v, ast.Constant) and isinstance(v.value, str) for v in value.elts)
    if module == "slugchat.runtime.attention" and name in {"_QUIET_INTERVALS", "_EXPERIENCE_INTERVALS"}:
        return (isinstance(value, ast.Dict) and len(value.keys) == 2
                and {getattr(k, "value", None) for k in value.keys} == {"normal", "curious"}
                and all(map(immutable, value.values)))
    return False


def top_level(node):
    """Include conditional and try blocks, but exclude function and class namespaces."""
    if isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef, ast.ClassDef, ast.Lambda)):
        return
    yield node
    for child in ast.iter_child_nodes(node):
        yield from top_level(child)


def cycles(graph):
    seen, active = set(), []

    def visit(name):
        if name in active:
            yield " -> ".join(active[active.index(name):] + [name])
        elif name not in seen:
            seen.add(name)
            active.append(name)
            for dep in sorted(graph[name]):
                yield from visit(dep)
            active.pop()

    for name in graph:
        yield from visit(name)


def check(root):
    files = {}
    for path in sorted(root.rglob("*.py")):
        parts = path.relative_to(root.parent).with_suffix("").parts
        module = ".".join(parts[:-1] if path.stem == "__init__" else parts)
        files[module] = path
    graph = {name: set() for name in files}
    banned, mutable = [], []
    for module, path in files.items():
        package = module if path.stem == "__init__" else module.rpartition(".")[0]
        tree = ast.parse(path.read_text(encoding="utf-8-sig"), filename=str(path))
        static = set(top_level(tree))
        for node in ast.walk(tree):
            offenders = set()
            for target in imported(node, package):
                if target.split(".")[0] in FORBIDDEN:
                    offenders.add(target.split(".")[0])
                if node in static and target in files:
                    graph[module].add(target)
            banned.extend(f"{module}:{node.lineno} imports {name}" for name in sorted(offenders))
            if isinstance(node, ast.Global):
                mutable.append(f"{module}:{node.lineno} global {', '.join(node.names)}")
            if node not in static or not isinstance(node, (ast.Assign, ast.AnnAssign, ast.NamedExpr, ast.AugAssign)):
                continue
            if node.value is None:
                continue
            for target in node.targets if isinstance(node, ast.Assign) else [node.target]:
                name = ast.unparse(target)
                if (isinstance(target, (ast.Attribute, ast.Subscript)) or isinstance(node, ast.AugAssign)
                        or not (immutable(node.value) or static_metadata(module, name, node.value, module == package))):
                    mutable.append(f"{module}:{node.lineno} mutable global {name}")
    loops = list(cycles(graph))
    for issue in banned + loops + mutable:
        print(issue, file=sys.stderr)
    print(f"v2 AST: {len(files)} modules, {len(banned)} forbidden imports, "
          f"{len(loops)} cycles, {len(mutable)} mutable globals")
    return 1 if not files or banned or loops or mutable else 0


if __name__ == "__main__":
    sys.exit(check(PACKAGE))
