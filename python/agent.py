"""A simple agent, used by `play.py --auto` and by the regression runs."""

from __future__ import annotations

import random


def best_divination(grid: list[list[str]]) -> tuple[int, int]:
    """Center of the 3x3 area that uncovers the most hidden cells."""
    height, width = len(grid), len(grid[0])

    def hidden(x: int, y: int) -> int:
        return sum(grid[j][i] == "hidden"
                   for j in range(max(0, y - 1), min(height, y + 2))
                   for i in range(max(0, x - 1), min(width, x + 2)))

    return max(((x, y) for y in range(height) for x in range(width)), key=lambda cell: hidden(*cell))


def next_action(state: dict, rng: random.Random) -> tuple[str, dict]:
    """The action to take for a decision, as (action, args)."""
    decision = state["decision"]
    if decision == "map_select":
        node = rng.choice(state["choices"])
        return "select_map_node", {"col": node["col"], "row": node["row"]}
    if decision == "combat_play":
        for card in state["hand"]:
            if card["can_play"]:
                needs_target = card["target_type"] == "AnyEnemy"
                return "play_card", {"card_index": card["index"], **({"target_index": 0} if needs_target else {})}
        return "end_turn", {}
    if decision == "event_choice":
        return "choose_option", {"option_index": next(o["index"] for o in state["options"] if not o["is_locked"])}
    if decision == "rest_site":
        options = [o for o in state["options"] if o["is_enabled"]]
        if not options:
            return "leave_room", {}
        heal = next((o for o in options if o["option_id"] == "HEAL"), options[0])
        return "choose_option", {"option_index": heal["index"]}
    if decision == "card_reward":
        return "select_card_reward", {"card_index": 0}
    if decision == "relic_reward":
        return "take_relic_reward", {}
    if decision == "potion_reward":
        return "discard_potion", {"potion_index": 0}
    if decision == "crystal_sphere":
        x, y = best_divination(state["grid"])
        return "divine", {"x": x, "y": y, "tool": "big"}
    if decision == "bundle_select":
        return "select_bundle", {"bundle_index": 0}
    if decision == "card_select":
        count = max(1, state["min_select"])
        return "select_cards", {"indices": ",".join(map(str, range(count)))}
    if decision == "shop":
        return "leave_room", {}
    raise ValueError(f"Unsupported decision: {decision!r}")
