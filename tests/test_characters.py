"""Tests for all characters."""
import random

import pytest
from agent import next_action

CHARACTERS = ["Ironclad", "Silent", "Defect", "Regent", "Necrobinder", "Fool"]


class TestCharacterMechanics:
    def test_defect_has_orbs(self, game):
        state = game.start(character="Defect", seed="dm1")
        game.skip_neow(state)
        state = game.enter_room("combat", encounter="SHRINKER_BEETLE_WEAK")
        assert "orbs" in state or "orb_slots" in state

    def test_regent_has_stars(self, game):
        state = game.start(character="Regent", seed="dm2")
        game.skip_neow(state)
        state = game.enter_room("combat", encounter="SHRINKER_BEETLE_WEAK")
        assert "stars" in state

    def test_necrobinder_has_osty(self, game):
        state = game.start(character="Necrobinder", seed="dm3")
        game.skip_neow(state)
        state = game.enter_room("combat", encounter="SHRINKER_BEETLE_WEAK")
        assert "osty" in state
        assert "hp" in state["osty"]
        assert "alive" in state["osty"]


class TestFullRun:
    @pytest.mark.parametrize("character", CHARACTERS)
    @pytest.mark.slow
    def test_full_run(self, game, character):
        state = game.start(character=character, seed=f"full_{character.lower()}")
        rng = random.Random(0)
        for _ in range(2000):
            assert state["type"] == "decision", state
            if state["decision"] == "game_over":
                return
            action, args = next_action(state, rng)
            state = game.act(action, **args)
        pytest.fail(f"{character} did not finish")
