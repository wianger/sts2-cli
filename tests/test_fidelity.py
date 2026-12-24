"""Runs follow the rules of the real game where the engine's test mode or its test helpers would not."""
import json

from test_regressions import begin


def test_both_versions_of_the_first_act_appear(game):
    acts = {game.start(seed=f"act{i}")["context"]["act_name"] for i in range(12)}
    assert acts == {"Overgrowth", "Underdocks"}


def test_seed_is_read_like_in_the_game(game):
    # The game shows seeds in capitals, without the letters O and I.
    assert game.start(seed="oil7") == game.start(seed="01L7")


def test_potion_prices_vary(game):
    prices = set()
    for i in range(4):
        begin(game, seed=f"price{i}")
        prices |= {p["cost"] for p in game.enter_room("shop")["potions"]}
    assert prices - {50, 75, 100}


def test_cauldron_brews_random_potions(game):
    brews = []
    for i in range(300):
        game.start(seed=f"brew{i}")
        game.set_player(gold=999)
        relic = next((r for r in game.enter_room("shop")["relics"] if r["id"] == "CAULDRON"), None)
        if relic:
            state = game.act("buy_relic", relic_index=relic["index"])
            assert state["decision"] == "potion_reward"
            brews.append([p["id"] for p in state["player"]["potions"]])
        if len(brews) == 2:
            break
    assert brews[0] != brews[1]


def test_loading_keeps_the_odds_of_unknown_rooms(game, tmp_path):
    path = tmp_path / "odds.save"
    begin(game)
    game.send({"cmd": "write_continue_save", "path": str(path)})
    save = json.loads(path.read_text())
    save["odds"]["unknown_map_point_monster_odds_value"] = 0.5
    path.write_text(json.dumps(save))
    game.send({"cmd": "load_save", "path": str(path)})
    game.send({"cmd": "write_continue_save", "path": str(path)})
    assert json.loads(path.read_text())["odds"] == save["odds"]


def test_fool_arrows_are_reported(game):
    begin(game, "Fool")
    game.set_player(deck=["QUICK_SHOT"] * 5)
    state = game.enter_room("combat")
    assert state["arrows"] == {"available": 1, "total": 1}
    assert game.act("play_card", card_index=0)["arrows"] == {"available": 0, "total": 1}


def test_relic_counters_are_reported(game):
    begin(game)
    game.set_player(relics=["NUNCHAKU"], deck=["STRIKE_IRONCLAD"] * 5)
    state = game.enter_room("combat")
    assert state["player"]["relics"][0]["counter"] == 0
    assert game.act("play_card", card_index=0)["player"]["relics"][0]["counter"] == 1
