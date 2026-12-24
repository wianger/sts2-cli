"""Regression tests for engine-adapter bugs found while porting to v0.115.0."""
import pytest

GOD_DECK = ["BLUDGEON"] * 4 + ["OFFERING"] * 3 + ["BLOODLETTING"] * 3


def begin(game, character="Ironclad", seed="regression", **kwargs):
    return game.skip_neow(game.start(character, seed=seed, **kwargs))


class TestRunLifecycle:
    def test_second_run_in_one_process(self, game):
        begin(game)
        game.enter_room("combat")
        state = game.start("Silent", seed="again")
        assert state["decision"] == "event_choice"
        state = game.skip_neow(state)
        assert state["decision"] == "map_select"
        game.set_player(hp=999, max_hp=999, deck=["STRIKE_SILENT"] * 10)
        state = game.auto_play_combat(game.enter_room("combat"))
        assert state["decision"] == "card_reward"

    def test_restart_while_a_turn_waits_for_a_selection(self, game):
        begin(game, "Silent")
        game.set_player(deck=["TOOLS_OF_THE_TRADE"] + ["DEFEND_SILENT"] * 4)
        state = game.enter_room("combat")
        index = next(c["index"] for c in state["hand"] if c["id"] == "CARD.TOOLS_OF_THE_TRADE")
        game.act("play_card", card_index=index)
        assert game.act("end_turn")["decision"] == "card_select"
        begin(game, seed="again")
        assert game.enter_room("combat")["decision"] == "combat_play"

    def test_restart_while_event_card_reward_is_pending(self, game):
        assert game.choose_blessing("KALEIDOSCOPE")["decision"] == "card_reward"
        state = begin(game)
        assert state["decision"] == "map_select"
        assert state["player"]["deck_size"] >= 10

    def test_rejected_set_player_changes_nothing(self, game):
        state = begin(game)
        assert game.set_player(hp=5, gold=777, relics=["NOPE"])["type"] == "error"
        assert game.set_player(max_hp=5, hp="x")["type"] == "error"
        assert game.send({"cmd": "get_state"}) == state

    def test_get_state_does_not_change_anything(self, game):
        begin(game)
        state = game.enter_room("combat")
        assert game.send({"cmd": "get_state"}) == state


class TestMapLegality:
    def test_unreachable_node_is_rejected(self, game):
        state = begin(game)
        boss = game.get_map()["boss"]
        assert game.act("select_map_node", col=boss["col"], row=boss["row"])["type"] == "error"
        assert game.send({"cmd": "get_state"}) == state

    def test_travel_during_combat_is_rejected(self, game):
        choice = begin(game)["choices"][0]
        state = game.enter_room("combat")
        assert game.act("select_map_node", col=choice["col"], row=choice["row"])["type"] == "error"
        assert game.send({"cmd": "get_state"}) == state


class TestCardRewards:
    def test_prayer_wheel_offers_both_rewards(self, game):
        begin(game)
        game.set_player(hp=999, max_hp=999, relics=["PRAYER_WHEEL"])
        state = game.auto_play_combat(game.enter_room("combat"))
        deck = state["player"]["deck_size"]
        assert state["decision"] == "card_reward"
        assert game.act("leave_room")["type"] == "error"
        state = game.act("select_card_reward", card_index=0)
        assert state["decision"] == "card_reward"
        state = game.act("select_card_reward", card_index=0)
        assert state["decision"] == "map_select"
        assert state["player"]["deck_size"] == deck + 2


class TestRestSite:
    def test_miniature_tent_keeps_other_options(self, game):
        begin(game)
        game.set_player(hp=20, relics=["MINIATURE_TENT"])
        state = game.enter_room("rest_site")
        before = [o["option_id"] for o in state["options"]]
        heal = next(o for o in state["options"] if o["option_id"] == "HEAL")
        state = game.act("choose_option", option_index=heal["index"])
        assert state["decision"] == "rest_site"
        assert [o["option_id"] for o in state["options"]] == [o for o in before if o != "HEAL"]

        smith = next(o for o in state["options"] if o["option_id"] == "SMITH")
        state = game.act("choose_option", option_index=smith["index"])
        assert state["decision"] == "card_select"
        assert game.act("select_cards", indices="0")["decision"] == "map_select"

    def test_leaving_requires_using_the_rest_site(self, game):
        begin(game)
        game.set_player(hp=20, relics=["MINIATURE_TENT"])
        assert game.enter_room("rest_site")["can_leave"] is False
        assert game.act("leave_room")["type"] == "error"
        assert game.act("choose_option", option_index=0)["can_leave"] is True
        assert game.act("leave_room")["decision"] == "map_select"

    def test_invalid_option_does_not_use_up_the_rest(self, game):
        begin(game)
        state = game.enter_room("rest_site")
        assert game.act("choose_option", option_index=99)["type"] == "error"
        assert game.send({"cmd": "get_state"}) == state


class TestCombatActions:
    def test_card_returning_to_hand_is_not_an_error(self, game):
        begin(game, "Regent")
        game.set_player(deck=["PARTICLE_WALL"] * 10)
        state = game.enter_room("combat")
        block = state["player"]["block"]
        state = game.act("play_card", card_index=0)
        assert state["type"] == "decision", state
        assert state["player"]["block"] > block


class TestPotions:
    def test_buying_with_full_belt_reports_an_error(self, game):
        begin(game)
        game.set_player(gold=999, potions=["ENERGY_POTION"] * 3)
        state = game.enter_room("shop")
        result = game.act("buy_potion", potion_index=0)
        assert result["type"] == "error"
        assert "potion slot" in result["message"]
        assert game.send({"cmd": "get_state"}) == state

    def test_refused_potion_is_kept(self, game):
        begin(game)
        game.set_player(potions=["FIRE_POTION"])  # needs an enemy, so unusable in a shop
        state = game.enter_room("shop")
        assert game.act("use_potion", potion_index=0)["type"] == "error"
        assert game.send({"cmd": "get_state"}) == state


class TestPotionReward:
    """A potion reward that does not fit waits for the player instead of being lost."""

    @pytest.fixture
    def full_belt(self, game):
        begin(game)
        game.set_player(hp=900, max_hp=900, relics=["WHITE_BEAST_STATUE"], potions=["FIRE_POTION"] * 3,
                        deck=["BLUDGEON"] * 10)
        state = game.auto_play_combat(game.enter_room("combat"))
        assert state["decision"] == "potion_reward"
        return state

    def belt(self, state):
        return [p["id"] for p in state["player"]["potions"]]

    def test_discarding_makes_room(self, game, full_belt):
        state = game.act("discard_potion", potion_index=0)
        assert state["decision"] == "card_reward"
        assert sorted(self.belt(state)) == sorted(["FIRE_POTION"] * 2 + [full_belt["potion"]["id"]])

    def test_skipping_keeps_the_belt(self, game, full_belt):
        assert game.act("skip_card_reward")["type"] == "error"
        state = game.act("skip_potion_reward")
        assert state["decision"] == "card_reward"
        assert self.belt(state) == ["FIRE_POTION"] * 3


def play_with_god_mode(game, ascension):
    """Play a whole run; return its final state, act-3 boss fights and Ancient arrivals."""
    state = begin(game, seed="boss", ascension=ascension)
    bosses, arrivals, act, hp = [], [], 1, None
    for _ in range(3000):
        decision = state.get("decision")
        assert state["type"] == "decision", state
        context = state.get("context") or {}
        if decision == "game_over":
            return state, bosses, arrivals
        if context["act"] != act:
            act = context["act"]
            assert decision == "map_select"
            assert [c["type"] for c in state["choices"]] == ["Ancient"]
            assert state["player"]["hp"] == hp
            choice = state["choices"][0]
            state = game.act("select_map_node", col=choice["col"], row=choice["row"])
            arrivals.append((hp, state["player"]["hp"], state["player"]["max_hp"]))
            continue
        hp = state["player"]["hp"]
        if decision == "map_select":
            game.set_player(hp=500, max_hp=1000, deck=GOD_DECK)
            choice = state["choices"][-1]
            state = game.act("select_map_node", col=choice["col"], row=choice["row"])
        elif decision == "combat_play":
            if act == 3 and context.get("room_type") == "Boss" and context["floor"] not in bosses:
                bosses.append(context["floor"])
            if hp < 200:
                game.set_player(hp=500)
            state["hand"].sort(key=lambda c: c["cost"])
            result = game.auto_combat(state)
            state = game.act("end_turn") if result["type"] == "error" else result
        elif decision == "event_choice":
            options = [o for o in state["options"] if not o["is_locked"]]
            state = game.act("choose_option", option_index=options[-1]["index"])
        elif decision == "crystal_sphere":
            state = game.act("divine", x=5, y=5)
        elif decision == "card_reward":
            state = game.act("skip_card_reward")
        elif decision == "bundle_select":
            state = game.act("select_bundle", bundle_index=0)
        elif decision == "card_select":
            count = max(1, state["min_select"])
            state = game.act("select_cards", indices=",".join(map(str, range(count))))
        elif decision == "relic_reward":
            state = game.act("take_relic_reward")
        elif decision == "potion_reward":
            state = game.act("skip_potion_reward")
        elif decision == "rest_site":
            state = game.act("choose_option", option_index=0)
        elif decision == "shop":
            state = game.act("leave_room")
        else:
            pytest.fail(f"Unexpected decision {decision}")
    pytest.fail("Run did not finish")


@pytest.mark.parametrize("ascension, final_bosses", [(0, 1), (9, 1), (10, 2)])
def test_full_run_boss_count_and_single_heal(game, ascension, final_bosses):
    state, bosses, arrivals = play_with_god_mode(game, ascension)
    assert state["victory"] is True
    assert len(bosses) == final_bosses
    assert len(arrivals) == 2
    for before, after, maximum in arrivals:
        missing = maximum - before
        assert after == before + int(missing * (0.8 if ascension >= 2 else 1))


class TestRewardAlternatives:
    def reward_with(self, game, relic):
        begin(game)
        game.set_player(hp=999, max_hp=999, relics=[relic])
        state = game.auto_play_combat(game.enter_room("combat"))
        assert state["decision"] == "card_reward"
        return state

    def test_driftwood_rerolls_once(self, game):
        state = self.reward_with(game, "DRIFTWOOD")
        before = [c["id"] for c in state["cards"]]
        assert [a["id"] for a in state["alternatives"]] == ["REROLL"]
        state = game.act("card_reward_alternative", id="REROLL")
        assert state["decision"] == "card_reward"
        assert [c["id"] for c in state["cards"]] != before
        assert state["alternatives"] == []
        assert game.act("card_reward_alternative", id="REROLL")["type"] == "error"
        assert game.act("skip_card_reward")["decision"] == "map_select"

    def test_paels_wing_sacrifices_give_a_relic(self, game):
        state = self.reward_with(game, "PAELS_WING")
        relics = len(state["player"]["relics"])
        for expected in (relics, relics + 1):  # every second sacrifice grants one
            assert [a["id"] for a in state["alternatives"]] == ["SACRIFICE"]
            deck = state["player"]["deck_size"]
            state = game.act("card_reward_alternative", id="SACRIFICE")
            assert state["player"]["deck_size"] == deck
            assert len(state["player"]["relics"]) == expected
            if expected == relics:
                state = game.auto_play_combat(game.enter_room("combat"))

    def test_no_alternatives_without_relics(self, game):
        assert self.reward_with(game, "BURNING_BLOOD")["alternatives"] == []


class TestCrystalSphere:
    @pytest.mark.parametrize("option, divinations", [(0, 3), (1, 6)])
    @pytest.mark.parametrize("seed", ["sphere-a", "sphere-b", "sphere-c"])
    def test_minigame_runs_to_the_end(self, game, option, divinations, seed):
        begin(game, seed=seed)
        game.set_player(gold=500)
        game.enter_room("event", event="CRYSTAL_SPHERE")
        state = game.act("choose_option", option_index=option)
        cells = [(5, 5), (5, 8), (8, 5), (2, 5), (5, 2), (8, 8)][:divinations]
        for turn, (x, y) in enumerate(cells):
            assert state["decision"] == "crystal_sphere"
            assert state["divinations_left"] == divinations - turn
            grid = state["grid"]
            assert len(grid) == 11 and all(len(row) == 11 for row in grid)
            assert game.act("divine", x=11, y=0)["type"] == "error"
            state = game.act("divine", x=x, y=y, tool="big")
            if state.get("decision") == "crystal_sphere":
                assert all(state["grid"][j][i] != "hidden"
                           for j in range(y - 1, y + 2) for i in range(x - 1, x + 2))
        while state.get("decision") == "card_reward":
            state = game.act("skip_card_reward")
        assert state["decision"] == "map_select", state

    def test_small_tool_uncovers_one_cell(self, game):
        begin(game)
        game.set_player(gold=500)
        game.enter_room("event", event="CRYSTAL_SPHERE")
        before = game.act("choose_option", option_index=0)["grid"]
        after = game.act("divine", x=5, y=5, tool="small")["grid"]
        assert sum(r.count("hidden") for r in before) - sum(r.count("hidden") for r in after) == 1


class TestGameplayWithoutUi:
    """Effects whose engine code touches UI objects that do not exist here."""

    def run_event(self, game, event, *choices, **player):
        begin(game)
        game.set_player(gold=500, **player)
        state = game.enter_room("event", event=event)
        for choice in choices:
            assert state["decision"] == "event_choice", state
            state = game.act("choose_option", option_index=choice)
        assert state["type"] == "decision", state
        return state

    def test_amalgamator_gives_the_merged_card(self, game):
        state = self.run_event(game, "AMALGAMATOR", 0)
        assert state["decision"] == "card_select"
        state = game.act("select_cards", indices="0,1")
        assert state["decision"] == "map_select", state
        assert "CARD.ULTIMATE_STRIKE" in [c["id"] for c in state["player"]["deck"]]

    def test_trial_can_be_accepted(self, game):
        assert self.run_event(game, "TRIAL", 0)["decision"] == "event_choice"

    def test_trial_double_down_ends_the_run(self, game):
        state = self.run_event(game, "TRIAL", 1, 1)
        assert state["decision"] == "game_over"
        assert state["victory"] is False
        assert state["score"] >= 10  # at least the first floor

    @pytest.mark.parametrize("event, choice", [
        ("JUNGLE_MAZE_ADVENTURE", 0), ("JUNGLE_MAZE_ADVENTURE", 1), ("DENSE_VEGETATION", 0),
        ("DENSE_VEGETATION", 1), ("WATERFALL_OF_OBVIOUS_SECRETS", 0), ("PUNCH_OFF", 0),
    ])
    def test_event_option_resolves(self, game, event, choice):
        self.run_event(game, event, choice)

    @pytest.mark.parametrize("encounter", ["KAISER_CRAB_BOSS", "SOUL_NEXUS_ELITE", "DECIMILLIPEDE_ELITE", "QUEEN_BOSS"])
    def test_fight_can_be_won(self, game, encounter):
        begin(game)
        game.set_player(hp=900, max_hp=900, deck=GOD_DECK)
        state = game.enter_room("combat", encounter=encounter)
        for _ in range(300):
            if state.get("decision") != "combat_play":
                break
            game.set_player(hp=900)
            state = game.auto_combat(state)
        assert state["decision"] in ("relic_reward", "card_reward", "map_select"), state

    def test_stolen_card_is_returned(self, game):
        begin(game)
        game.set_player(hp=900, max_hp=900, deck=GOD_DECK)  # it flees after a few turns
        state = game.enter_room("combat", encounter="THIEVING_HOPPER_WEAK")
        for _ in range(2):
            state = game.act("end_turn")
        assert state["player"]["deck_size"] == 9
        state = game.auto_play_combat(state)
        assert state["player"]["deck_size"] == 10
