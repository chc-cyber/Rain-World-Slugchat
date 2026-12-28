"""Read camera-local terrain for evidence exports; no jump planning or execution."""
from corridor_climb import terrain_cell
TILE = 20
OPEN = frozenset(".|-")
FLOOR_HEIGHT = 8
LEDGE_ANIMATIONS = frozenset(("LedgeGrab", "LedgeCrawl"))


class LocalTerrain:
    def __init__(self, habitat):
        self.tiles = habitat["tiles"]
        self.x, self.y = habitat["tileX"], habitat["tileY"]
        self.beam_floors = {tuple(tile) for tile in habitat.get("beamFloors") or ()}

    def tile(self, x, y):
        cell = terrain_cell(self.tiles, x - self.x + 12, self.y + 7 - y, outside=None)
        return "?" if cell is None else "=" if (x, y) in self.beam_floors else cell

    def clear(self, x, bottom, top):
        return all(self.tile(x, y) in OPEN for y in range(bottom, top + 1))

    def supported(self, x, y):
        return self.tile(x, y - 1) in ("#", "=") and self.clear(x, y, y + 1)
