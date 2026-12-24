"""Pytest fixtures: Game process wrapper for unit tests."""

import sys
from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "python"))

from engine import Engine  # noqa: E402


class Game:
    """Drives one engine process."""

    def __init__(self):
        self.engine = Engine()

    def send(self, cmd):
        return self.engine.send(**cmd)

    def start(self, character="Ironclad", seed="test", ascension=0, lang="en"):
        return self.send({"cmd": "start_run", "character": character,
                          "seed": seed, "ascension": ascension, "lang": lang})

    def act(self, action, **args):
        cmd = {"cmd": "action", "action": action}
        if args:
            cmd["args"] = args
        return self.send(cmd)

    def get_map(self):
        return self.send({"cmd": "get_map"})

    def deck(self):
        return self.send({"cmd": "get_deck"})["cards"]

    def set_player(self, **kwargs):
        cmd = {"cmd": "set_player", **kwargs}
        return self.send(cmd)

    def enter_room(self, room_type, **kwargs):
        cmd = {"cmd": "enter_room", "type": room_type, **kwargs}
        return self.send(cmd)

    def choose_blessing(self, relic):
        """Start a run whose first event offers this relic, and take it."""
        for i in range(200):
            for option in self.start(seed=f"NEOW{i}")["options"]:
                if option["text_key"].endswith(f".{relic}"):
                    return self.act("choose_option", option_index=option["index"])
        raise AssertionError(f"{relic} was never offered")

    def close(self):
        self.engine.close()

    # --- Auto-play helpers ---

    def auto_combat(self, state):
        """Play one card or end turn."""
        hand = state.get("hand", [])
        energy = state.get("energy", 0)
        playable = [c for c in hand if c.get("can_play") and c.get("cost", 99) <= energy]
        if playable:
            card = playable[0]
            args = {"card_index": card["index"]}
            if card.get("target_type") == "AnyEnemy":
                enemies = state.get("enemies", [])
                if enemies:
                    args["target_index"] = enemies[0]["index"]
            return self.act("play_card", **args)
        return self.act("end_turn")

    def auto_play_combat(self, state, max_steps=300):
        """Auto-play combat until it ends."""
        for _ in range(max_steps):
            if state.get("decision") != "combat_play":
                return state
            state = self.auto_combat(state)
        raise RuntimeError("Combat did not end")

    def skip_neow(self, state):
        """Skip the Neow event and all follow-up rewards until map_select."""
        for _ in range(20):
            dec = state.get("decision", "")
            if dec == "map_select":
                return state
            if dec == "event_choice":
                opts = [o for o in state["options"] if not o.get("is_locked")]
                state = self.act("choose_option", option_index=opts[0]["index"])
            elif dec == "card_reward":
                state = self.act("skip_card_reward")
            elif dec == "bundle_select":
                state = self.act("select_bundle", bundle_index=0)
            elif dec == "relic_reward":
                state = self.act("take_relic_reward")
            elif dec == "potion_reward":
                state = self.act("skip_potion_reward")
            elif dec == "card_select":
                if state.get("min_select", 0) == 0:
                    state = self.act("skip_select")
                else:
                    state = self.act("select_cards", indices=",".join(map(str, range(state["min_select"]))))
            else:
                raise AssertionError(f"Unexpected state after Neow: {state}")
        return state


@pytest.fixture(scope="session")
def shared():
    """One engine per test process: a run starts in milliseconds, an engine does not."""
    games = [Game()]
    yield games
    games[0].close()


@pytest.fixture
def game(shared):
    if shared[0].engine.proc.poll() is not None:
        shared[0] = Game()
    return shared[0]
