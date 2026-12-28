"""Zero-side-effect TCP bridge transport and menu seat management."""

from slugchat.transport.bridge import BridgeClient, BridgeConnection
from slugchat.transport.hud import HudPublisher
from slugchat.transport.seat import SeatManager

__all__ = ["BridgeClient", "BridgeConnection", "HudPublisher", "SeatManager"]
