"""Regression tests for native save/load behavior."""

import json

from conftest import Game


def test_load_map_save_does_not_retrigger_neow(tmp_path):
    save_path = tmp_path / "map_select.save"

    game = Game()
    try:
        state = game.start(seed="sl1")
        state = game.skip_neow(state)
        assert state["decision"] == "map_select"

        save_result = game.send({"cmd": "write_continue_save", "path": str(save_path)})
        assert save_result["type"] == "save_result"
        assert save_result["success"] is True
    finally:
        game.close()

    game = Game()
    try:
        state = game.send({"cmd": "load_save", "path": str(save_path)})
        assert state["decision"] == "map_select"
    finally:
        game.close()


def test_load_pre_neow_save_preserves_neow_choice(tmp_path):
    save_path = tmp_path / "pre_neow.save"

    game = Game()
    try:
        state = game.start(seed="sl2")
        assert state["decision"] == "event_choice"

        save_result = game.send({"cmd": "write_continue_save", "path": str(save_path)})
        assert save_result["type"] == "save_result"
        assert save_result["success"] is True
    finally:
        game.close()

    game = Game()
    try:
        state = game.send({"cmd": "load_save", "path": str(save_path)})
        assert state["decision"] == "event_choice"
    finally:
        game.close()


def test_save_from_another_game_version_is_rejected(game, tmp_path):
    game.start(seed="old_schema")
    path = tmp_path / "old.save"
    assert game.send({"cmd": "write_continue_save", "path": str(path)})["success"]
    save = json.loads(path.read_text())
    save["schema_version"] -= 1
    path.write_text(json.dumps(save))
    state = game.send({"cmd": "load_save", "path": str(path)})
    assert state["type"] == "error"
    assert "Save schema mismatch" in state["message"]


def save(game, path):
    result = game.send({"cmd": "write_continue_save", "path": str(path)})
    assert result.get("success"), result


def test_saving_after_a_fight_returns_to_before_it(game, tmp_path):
    before = game.skip_neow(game.start(seed="replayed-fight"))
    choice = before["choices"][0]
    game.act("select_map_node", col=choice["col"], row=choice["row"])
    game.set_player(hp=70, deck=["BLUDGEON"] * 10)
    state = game.auto_play_combat(game.send({"cmd": "get_state"}))
    assert state["decision"] == "card_reward"
    assert state["player"]["gold"] > before["player"]["gold"]

    path = tmp_path / "won.save"
    save(game, path)
    # Loading must not combine the rewards with a map where the fight is still ahead.
    assert game.send({"cmd": "load_save", "path": str(path)}) == before


def test_saving_in_a_room_undoes_everything_done_there(game, tmp_path):
    before = game.skip_neow(game.start(seed="mid-fight"))
    choice = before["choices"][0]
    state = game.act("select_map_node", col=choice["col"], row=choice["row"])
    for _ in range(3):
        state = game.act("end_turn")
    assert state["player"]["hp"] < before["player"]["hp"]
    path = tmp_path / "fight.save"
    save(game, path)
    assert game.send({"cmd": "load_save", "path": str(path)}) == before
    # Saving again right after loading keeps the same state.
    save(game, path)
    assert game.send({"cmd": "load_save", "path": str(path)}) == before
