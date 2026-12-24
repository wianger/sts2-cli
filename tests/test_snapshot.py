"""Snapshots return to an earlier moment, any number of times, without a trace of what happened since."""
import random

import agent
import pytest
from test_regressions import begin


def snapshot(game):
    return game.send({"cmd": "snapshot"})["id"]


def restore(game, snap):
    return game.send({"cmd": "restore", "id": snap})


def everything(game, tmp_path):
    save = tmp_path / "run.save"
    game.send({"cmd": "write_continue_save", "path": str(save)})
    return [game.send({"cmd": cmd}) for cmd in ("get_state", "get_piles", "get_map")]


def play(game, state, steps, seed=0):
    """Let the agent play and return every state on the way."""
    rng, states = random.Random(seed), []
    for _ in range(steps):
        if state["decision"] == "game_over":
            break
        action, args = agent.next_action(state, rng)
        state = game.act(action, **args)
        states.append(state)
    return states


@pytest.mark.parametrize("character", ["Ironclad", "Silent", "Defect", "Regent", "Necrobinder", "Fool"])
def test_the_same_actions_have_the_same_results(game, tmp_path, character):
    begin(game, character)
    state = game.enter_room("combat")
    before = everything(game, tmp_path)
    snap = snapshot(game)
    first = play(game, state, 60)  # through the end of the fight, rewards, and into other rooms
    assert first[-1] != state
    for _ in range(2):
        assert restore(game, snap) == state
        assert everything(game, tmp_path) == before
        assert play(game, state, 60) == first


def test_snapshots_do_not_change_the_run(game):
    state = begin(game)
    plain = play(game, state, 150)
    state = begin(game)
    rng, watched = random.Random(0), []
    while len(watched) < len(plain):
        snap = snapshot(game)
        play(game, state, 5, seed=len(watched))
        assert restore(game, snap) == state
        game.send({"cmd": "drop_snapshot", "id": snap})
        action, args = agent.next_action(state, rng)
        state = game.act(action, **args)
        watched.append(state)
    assert watched == plain


def test_a_lost_fight_can_be_taken_back(game):
    begin(game)
    game.set_player(hp=1, deck=["DEFEND_IRONCLAD"] * 5)
    state = game.enter_room("combat")
    snap = snapshot(game)
    for _ in range(30):
        if game.act("end_turn")["decision"] == "game_over":
            break
    else:
        pytest.fail("The fight was not lost")
    assert restore(game, snap) == state
    assert game.act("play_card", card_index=0)["player"]["block"] == 5


def test_open_prompts_can_be_answered_again(game):
    """These effects are paused halfway, and wait for the player again after a restore."""
    for relic, action, answers in (("SCROLL_BOXES", "select_bundle", ({"bundle_index": 0}, {"bundle_index": 1})),
                                   ("KALEIDOSCOPE", "select_card_reward", ({"card_index": 0}, {"card_index": 1}))):
        state = game.choose_blessing(relic)
        snap = snapshot(game)
        results = [(restore(game, snap), game.act(action, **args)) for args in answers * 2]
        assert all(restored == state for restored, _ in results)
        assert results[0] == results[2] and results[1] == results[3]
        assert results[0][1]["player"]["deck"] != results[1][1]["player"]["deck"]


def test_several_snapshots_in_any_order(game):
    begin(game)
    game.set_player(hp=900, max_hp=900)
    moments = []
    state = game.enter_room("combat")
    for _ in range(4):
        moments.append((snapshot(game), state))
        state = game.act("end_turn")
    for i in (2, 0, 3, 1, 2):
        assert restore(game, moments[i][0]) == moments[i][1]


def test_unknown_snapshots_are_rejected(game):
    state = begin(game)
    snap = snapshot(game)
    assert game.send({"cmd": "drop_snapshot", "id": snap})["type"] == "ok"
    for cmd in ("restore", "drop_snapshot"):
        assert game.send({"cmd": cmd, "id": snap})["type"] == "error"
    assert game.send({"cmd": "get_state"}) == state
    snap = snapshot(game)
    game.start(seed="other")
    assert restore(game, snap)["type"] == "error"


def test_combat_potions_need_a_fight(game):
    begin(game)
    game.set_player(potions=["POWER_POTION", "BLOOD_POTION"])
    state = game.send({"cmd": "get_state"})
    assert [p["can_use"] for p in state["player"]["potions"]] == [False, True]
    assert game.act("use_potion", potion_index=0)["type"] == "error"
    assert game.send({"cmd": "get_state"}) == state
    assert game.enter_room("combat")["player"]["potions"][0]["can_use"]
