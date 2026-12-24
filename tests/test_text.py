"""The engine resolves every text it exports."""
import json
import re
from collections import Counter
from pathlib import Path

import pytest
from test_regressions import begin

ROOT = Path(__file__).resolve().parents[1]
UNRESOLVED = re.compile(r"[{}]|\[(?!energy\]|star\])|res://")


def texts(value):
    if isinstance(value, dict):
        for key, item in value.items():
            if key in ("name", "description", "title", "prompt") and isinstance(item, str):
                yield item
            yield from texts(item)
    elif isinstance(value, list):
        for item in value:
            yield from texts(item)


@pytest.mark.parametrize("lang", ["en", "zh"])
@pytest.mark.parametrize("part", range(4))
def test_all_cards_relics_and_potions(game, lang, part):
    def give(field, table):
        keys = json.loads((ROOT / f"localization_eng/{table}.json").read_text())
        ids = sorted({k.split(".")[0] for k in keys if k.endswith(".title")})[part::4]
        while (response := game.set_player(**{field: ids}))["type"] == "error":
            # The tables also name content that is no longer in the game.
            ids.remove(re.search(r"Model id=\w+\.(\w+) not found", response["message"])[1])

    begin(game, "Regent", lang=lang)
    give("deck", "cards")
    give("relics", "relics")
    state = game.enter_room("shop")
    assert state["player"]["deck_size"] > 100
    assert len(state["player"]["relics"]) > 50
    assert not [text for text in texts(state) if UNRESOLVED.search(text)]


def test_combat_values_are_live(game):
    begin(game)
    game.set_player(deck=["STRIKE_IRONCLAD"] * 5 + ["INFLAME"] * 5, relics=["VAJRA"])
    state = game.enter_room("combat")
    strike = next(c for c in state["hand"] if c["id"] == "CARD.STRIKE_IRONCLAD")
    assert strike["stats"]["damage"] == 7
    assert "7" in strike["description"]
    assert "1" in state["player_powers"][0]["description"]
    assert all(i["description"] for e in state["enemies"] for i in e["intents"])


def test_upgrade_preview_has_its_own_text(game):
    strike = game.start()["player"]["deck"][0]
    assert "6" in strike["description"]
    assert "9" in strike["after_upgrade"]["description"]


def test_piles(game):
    begin(game)
    assert game.send({"cmd": "get_piles"})["type"] == "error"
    game.enter_room("combat")
    state = game.act("end_turn")
    piles = game.send({"cmd": "get_piles"})
    for name in ("draw", "discard", "exhaust"):
        assert len(piles[name]) == state[f"{name}_pile_count"]
    seen = Counter(c["id"] for pile in ("draw", "discard", "exhaust") for c in piles[pile])
    seen += Counter(c["id"] for c in state["hand"])
    assert not Counter(c["id"] for c in state["player"]["deck"]) - seen
