"""Relics from chests, fights and other relics can be taken or skipped, one by one."""
import pytest
from test_regressions import begin


def relic_ids(state):
    return [r["id"] for r in state["player"]["relics"]]


@pytest.fixture
def elite_reward(game):
    begin(game)
    game.set_player(hp=900, max_hp=900, relics=["BLACK_STAR"], deck=["BLUDGEON"] * 10)
    state = game.auto_play_combat(game.enter_room("combat", encounter="BYRDONIS_ELITE"))
    assert state["decision"] == "relic_reward"
    return state


def test_each_relic_of_an_elite_is_a_choice(game, elite_reward):
    first = elite_reward["relic"]["id"]
    state = game.act("skip_relic_reward")
    assert state["decision"] == "relic_reward"
    second = state["relic"]["id"]
    assert first != second
    state = game.act("take_relic_reward")
    assert state["decision"] == "card_reward"
    assert relic_ids(state) == ["BLACK_STAR", second]


def test_nothing_else_is_possible_before_the_answer(game, elite_reward):
    for action in ("skip_card_reward", "skip_potion_reward", "leave_room", "end_turn"):
        assert game.act(action)["type"] == "error"
    assert game.send({"cmd": "get_state"}) == elite_reward


def test_chests_can_be_skipped_and_taken_in_turn(game):
    begin(game)
    for action in ("skip_relic_reward", "take_relic_reward", "skip_relic_reward", "skip_relic_reward",
                   "take_relic_reward"):
        state = game.enter_room("treasure")
        assert state["decision"] == "relic_reward"
        before = relic_ids(state)
        after = game.act(action)
        assert after["decision"] == "map_select"
        assert relic_ids(after) == before + ([state["relic"]["id"]] if action.startswith("take") else [])


def test_answers_without_a_relic_are_rejected(game):
    state = begin(game)
    for action in ("take_relic_reward", "skip_relic_reward"):
        assert game.act(action)["type"] == "error"
    assert game.send({"cmd": "get_state"}) == state


def test_relics_that_cannot_be_skipped_are_taken(game):
    state = game.choose_blessing("NEOWS_BONES")
    assert state["decision"] != "relic_reward"
    state = game.skip_neow(state)
    assert len(state["player"]["relics"]) >= 4  # the starting relic, Neow's Bones, and two more
