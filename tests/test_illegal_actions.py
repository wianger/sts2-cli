"""Rejected input reports an error and changes nothing."""
import pytest
from test_regressions import begin


def rejected(game, action, **args):
    before = game.send({"cmd": "get_state"})
    response = game.act(action, **args)
    assert response["type"] == "error", response
    assert game.send({"cmd": "get_state"}) == before
    return response["message"]


def smith(game):
    begin(game)
    state = game.enter_room("rest_site")
    option = next(o for o in state["options"] if o["option_id"] == "SMITH")
    return game.act("choose_option", option_index=option["index"])


class TestCardSelection:
    @pytest.mark.parametrize("indices", ["0,1,2", "0,0", "99", "-1", "x", ""])
    def test_invalid_selection(self, game, indices):
        assert smith(game)["max_select"] == 1
        rejected(game, "select_cards", indices=indices)
        state = game.act("select_cards", indices="0")
        assert state["decision"] == "map_select"
        assert sum(c["upgraded"] for c in state["player"]["deck"]) == 1

    @pytest.mark.parametrize("indices", ["0", "0,0"])
    def test_too_few_cards(self, game, indices):
        begin(game)
        game.enter_room("event", event="AMALGAMATOR")
        state = game.act("choose_option", option_index=0)
        assert (state["min_select"], state["can_skip"]) == (2, False)
        rejected(game, "select_cards", indices=indices)
        rejected(game, "skip_select")

    def test_smith_can_be_cancelled(self, game):
        state = smith(game)
        assert state["can_skip"] is True
        assert state["prompt"]
        state = game.act("skip_select")
        assert state["decision"] == "rest_site"
        assert state["can_leave"] is False

    def test_shop_removal_can_be_cancelled_without_paying(self, game):
        begin(game)
        game.set_player(gold=500)
        game.enter_room("shop")
        assert game.act("remove_card")["can_skip"] is True
        state = game.act("skip_select")
        assert state["decision"] == "shop"
        assert (state["player"]["gold"], state["player"]["deck_size"]) == (500, 10)

    def test_bundle_out_of_range(self, game):
        state = game.start(seed="neow-18")
        option = next(o for o in state["options"] if o["text_key"].endswith(".SCROLL_BOXES"))
        assert game.act("choose_option", option_index=option["index"])["decision"] == "bundle_select"
        rejected(game, "select_bundle", bundle_index=9)


class TestWrongRoom:
    def test_combat(self, game):
        begin(game)
        game.enter_room("combat")
        for action, args in (("choose_option", {"option_index": 0}), ("skip_select", {}), ("leave_room", {}),
                             ("buy_card", {"card_index": 0}), ("skip_potion_reward", {}), ("proceed", {})):
            rejected(game, action, **args)

    def test_map(self, game):
        begin(game)
        for action, args in (("end_turn", {}), ("play_card", {"card_index": 0}), ("leave_room", {}),
                             ("choose_option", {"option_index": 0})):
            rejected(game, action, **args)

    def test_events_cannot_be_skipped(self, game):
        game.start(seed="neow")
        rejected(game, "leave_room")
        rejected(game, "choose_option", option_index=9)

    def test_locked_event_option(self, game):
        begin(game)
        game.set_player(gold=0)
        state = game.enter_room("event", event="TEA_MASTER")
        locked = next(o["index"] for o in state["options"] if o["is_locked"])
        assert "locked" in rejected(game, "choose_option", option_index=locked)


def test_target_out_of_range(game):
    begin(game)
    state = game.enter_room("combat", encounter="NIBBITS_NORMAL")
    card = next(c["index"] for c in state["hand"] if c["target_type"] == "AnyEnemy")
    assert "Invalid target_index 9" in rejected(game, "play_card", card_index=card, target_index=9)
    assert "required" in rejected(game, "play_card", card_index=card)


@pytest.mark.parametrize("ascension", [-1, 11, 99])
def test_ascension_out_of_range(game, ascension):
    assert "Ascension" in game.start(ascension=ascension)["message"]
