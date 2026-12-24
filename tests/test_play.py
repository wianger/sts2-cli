"""The terminal UI, driven through Textual's headless mode against the real engine."""

import asyncio
import os

import pytest

pytest.importorskip("textual")

import engine
import play
from play import InfoScreen, PlayApp
from rich.cells import cell_len
from rich.console import Console
from rich.text import Text
from textual.content import Content


@pytest.fixture(autouse=True)
def isolated(monkeypatch, tmp_path):
    monkeypatch.setattr(play, "SAVE_DIR", str(tmp_path / "saves"))
    engine.set_lang("en")
    yield
    engine.set_lang("zh")


async def settle(app, pilot):
    """Wait until the engine has answered."""
    for _ in range(3000):
        await pilot.pause(0.01)
        if not app.busy:
            return
    raise AssertionError("The engine did not answer")


def drive(app, script, size=(130, 45)):
    async def main():
        async with app.run_test(size=size) as pilot:
            await settle(app, pilot)
            await script(app, pilot)

    asyncio.run(main())


async def reach(app, pilot, decision):
    """Let the agent play until a decision shows up."""
    for _ in range(300):
        if app.state["decision"] == decision:
            return
        action, args = play.next_action(app.state, app.rng)
        app.act(action, **args)
        await settle(app, pilot)
    raise AssertionError(f"No {decision}")


def prompt(app):
    return str(app.query_one("#prompt").render())


@pytest.mark.parametrize("character", engine.CHARACTERS)
def test_menu_starts_a_run(character):
    async def script(app, pilot):
        await pilot.press(str(engine.CHARACTERS.index(character)))
        await pilot.press("0")
        await settle(app, pilot)
        assert app.state["event_name"] == "Neow"
        assert character.upper() in play.render.character_name(app.state["player"]["name"]).upper()

    drive(PlayApp(seed="ui", log=False), script)


def test_combat_with_the_keyboard():
    async def script(app, pilot):
        await reach(app, pilot, "combat_play")
        energy = app.state["energy"]
        card = next(c for c in app.state["hand"] if c["can_play"] and c["cost"] == 1)
        await pilot.press(str(card["index"]))
        if app.back:  # several enemies: a target is needed
            assert prompt(app) == "Choose a target"
            await pilot.press("escape")
            assert prompt(app) == "Play a card"
            await pilot.press(str(card["index"]), "0")
        await settle(app, pilot)
        assert app.state["energy"] == energy - 1

        for key, text in (("p", "Draw Pile"), ("d", "Strike"), ("m", "Merchant"), ("i", "Relics")):
            await pilot.press(key)
            assert isinstance(app.screen, InfoScreen)
            assert text in str(app.screen.body)
            await pilot.press("escape")
            assert not isinstance(app.screen, InfoScreen)

        await pilot.press("e")
        await settle(app, pilot)
        assert app.state["round"] == 2

    drive(PlayApp("Ironclad", "ui", log=False), script)


def test_choosing_several_cards():
    async def script(app, pilot):
        app.engine.send("enter_room", type="event", event="AMALGAMATOR")
        app.act("choose_option", option_index=0)
        await settle(app, pilot)
        assert app.state["min_select"] == 2
        await pilot.press("0", "c")  # not enough cards, so confirming does nothing
        assert app.state["decision"] == "card_select"
        await pilot.press("0", "1", "2", "3", "c")  # unselects 0; the maximum keeps 3 out
        await settle(app, pilot)
        assert app.state["decision"] == "map_select"
        assert app.state["player"]["deck_size"] == 9

    drive(PlayApp("Ironclad", "ui", log=False), script)


def test_crystal_sphere():
    async def script(app, pilot):
        app.engine.send("set_player", gold=500)
        app.engine.send("enter_room", type="event", event="CRYSTAL_SPHERE")
        app.act("choose_option", option_index=0)
        await settle(app, pilot)
        await pilot.press("t", "up", "enter")
        await settle(app, pilot)
        hidden = [(x, y) for y, row in enumerate(app.state["grid"]) for x, cell in enumerate(row) if cell == "hidden"]
        assert app.state["divinations_left"] == 2
        assert (5, 4) not in hidden and (5, 5) in hidden

    drive(PlayApp("Ironclad", "ui", log=False), script)


def test_errors_keep_the_current_decision():
    async def script(app, pilot):
        await reach(app, pilot, "map_select")
        before = app.state
        await pilot.pause()  # a notification is delivered as a message
        app.clear_notifications()
        app.act("select_map_node", col=0, row=99)
        await settle(app, pilot)
        await pilot.pause()
        assert app.state == before
        assert [n.severity for n in app._notifications] == ["error"]

    drive(PlayApp("Ironclad", "ui", log=False), script)


def test_save_quit_and_continue():
    first = PlayApp("Silent", "ui", ascension=2, log=False)

    async def save(app, pilot):
        await reach(app, pilot, "map_select")
        await pilot.press("q", "y")

    drive(first, save)
    assert os.path.dirname(first.saved_to) == play.SAVE_DIR
    assert "Ascension 2" in play.list_saves()[0][1]

    async def load(app, pilot):
        await pilot.press("end", "enter")  # the last entry of the menu
        await settle(app, pilot)
        assert app.state == first.state

    drive(PlayApp(log=False), load)


def test_runs_save_themselves_until_they_end():
    async def script(app, pilot):
        await reach(app, pilot, "map_select")
        assert [path for path, _ in play.list_saves()] == [app.save_path]
        app.engine.send("set_player", hp=1)
        await reach(app, pilot, "game_over")
        assert play.list_saves() == []
        assert "Seed U1" in app.query_one("#scene").content.text.plain

    drive(PlayApp("Ironclad", "ui", log=False), script)


def test_abandoning_a_run_deletes_its_save():
    async def script(app, pilot):
        await reach(app, pilot, "map_select")
        assert play.list_saves()
        await pilot.press("q", "a")
        assert "Are you sure?" in prompt(app)
        await pilot.press("c")
        assert play.list_saves() and prompt(app) == "Choose a path"
        await pilot.press("q", "a", "y")

    drive(PlayApp("Ironclad", "ui", log=False), script)
    assert play.list_saves() == []


def test_damage_summaries():
    async def script(app, pilot):
        app.state = app.engine.send("enter_room", type="combat", encounter="SHRINKER_BEETLE_WEAK")
        while app.state["decision"] == "combat_play" and not (app.state["last_turn"] or {}).get("damage_taken"):
            before = app.state["player"]["hp"]
            app.act("end_turn")
            await settle(app, pilot)
        last = app.state["last_turn"]
        assert last["damage_taken"] == before - app.state["player"]["hp"]
        assert f"{last['damage_taken']} damage taken" in app.query_one("#scene").content.text.plain
        assert any(p["debuff"] for p in app.state["player_powers"])

    drive(PlayApp("Ironclad", "ui", log=False), script)

    attack = {"type": "Attack", "damage": 4, "hits": 3, "total_damage": 12}
    enemy = {"index": 0, "name": "Slime", "hp": 20, "max_hp": 20, "block": 5, "intents": [attack], "powers": None}
    state = {"round": 1, "energy": 3, "max_energy": 3, "draw_pile_count": 0, "discard_pile_count": 0,
             "exhaust_pile_count": 0, "player": {"hp": 50, "block": 5}, "player_powers": None, "last_turn": None,
             "enemies": [enemy, enemy], "reviving": None}
    assert "Incoming damage 24, 19 after your Block" in play.render.combat(state).plain
    targets = play.enemy_targets(state, "play_card", {}, [{"target_index": 0, "damage": 4, "total_damage": 12}])
    assert "→ HP 13" in targets[0].label.plain


def test_page_keys_scroll_the_scene():
    async def script(app, pilot):
        await reach(app, pilot, "map_select")
        await pilot.press("pageup", "pageup", "pageup", "pageup")
        box = app.query_one("#scene-box")
        assert box.scroll_y == 0
        await pilot.press("pagedown")
        assert box.scroll_y > 0
        app.state = app.engine.send("enter_room", type="shop")
        app.show_state()
        await pilot.pause()
        await pilot.press("pagedown")  # without a scene, the keys move through the list
        assert app.query_one("#choices").highlighted > 1

    drive(PlayApp("Ironclad", "ui", log=False), script, size=(80, 24))


def test_stalled_combat_is_not_a_defeat():
    async def script(app, pilot):
        app.receive({"type": "error", "error_code": "combat_turn_timeout", "message": "stalled"}, None)
        assert "without recording a defeat" in app.query_one("#scene").content.text.plain
        assert [c.key for c in app.choices] == ["n", "x"]

    drive(PlayApp("Ironclad", "ui", log=False), script)


@pytest.mark.parametrize("lang, size", [("en", (130, 45)), ("zh", (70, 24))])
def test_auto_play_reaches_the_end(lang, size):
    engine.set_lang(lang)

    async def script(app, pilot):
        for _ in range(4000):
            if app.state["decision"] == "game_over":
                return
            await pilot.pause(0.01)
        raise AssertionError("The run did not end")

    drive(PlayApp("Ironclad", f"auto-{lang}", auto=True, log=False, delay=0.001), script, size)


def test_relic_rewards_can_be_taken_or_skipped():
    async def script(app, pilot):
        await reach(app, pilot, "map_select")
        for key, gained in (("s", 0), ("0", 1)):
            app.state = app.engine.send("enter_room", type="treasure")
            app.show_state()
            await pilot.pause()
            relics = len(app.state["player"]["relics"])
            assert prompt(app) == "Take this relic?"
            await pilot.press(key)
            await settle(app, pilot)
            assert len(app.state["player"]["relics"]) == relics + gained

    drive(PlayApp("Ironclad", "relic", log=False), script)


def test_targets_are_offered_without_a_damage_preview():
    # For example an attack whose damage is only known when it is played.
    enemies = [{"index": i, "name": "Slime", "hp": 5, "max_hp": 5, "block": 0, "intents": [], "powers": None}
               for i in range(2)]
    targets = play.enemy_targets({"enemies": enemies}, "play_card", {}, [{"target_index": 0, "repeat": 3}])
    assert [c.args["target_index"] for c in targets] == [0, 1]


def test_shop_items_have_number_keys():
    async def script(app, pilot):
        await reach(app, pilot, "map_select")
        app.engine.send("set_player", gold=999)
        app.state = app.engine.send("enter_room", type="shop")
        app.show_state()
        assert [c.key for c in app.choices[:10]] == list("0123456789")
        assert [c.key for c in app.choices[-2:]] == ["r", "l"]
        assert all(c.key for c in app.choices) and len({c.key for c in app.choices}) == len(app.choices)
        deck = app.state["player"]["deck_size"]
        await pilot.press("0")
        await settle(app, pilot)
        assert app.state["player"]["deck_size"] == deck + 1

    drive(PlayApp("Ironclad", "ui", log=False), script)


def test_map_shows_both_bosses():
    boss, second = ({"col": 3, "row": row, "type": "Boss", "name": f"Boss {row}"} for row in (16, 17))
    rest = {"col": 3, "row": 15, "type": "RestSite", "children": [{"col": 3, "row": 16}]}
    data = {"rows": [[rest]], "boss": boss, "second_boss": second, "current_coord": {"col": 3, "row": 16}}
    lines = play.render.game_map(data, {(3, 17): 0}).plain.splitlines()
    assert "0:B" in lines[0]
    assert "|" in lines[1]
    assert "[B]" in lines[2]


def test_long_lists_use_the_whole_height_and_texts_are_explained():
    async def script(app, pilot):
        await reach(app, pilot, "map_select")
        app.state = app.engine.send("enter_room", type="shop")
        app.show_state()
        await pilot.pause()
        assert app.query_one("#choices").size.height > 35
        app.state = app.engine.send("enter_room", type="event", event="AMALGAMATOR")
        app.show_state()
        await pilot.pause()
        assert app.query_one("#scene-box").display
        assert "Ultimate Strike" in str(app.choices[0].label)
        await pilot.press("h")
        assert "Ultimate Strike" in str(app.screen.body)

    drive(PlayApp("Ironclad", "ui", log=False), script)


def test_map_marks_and_relic_status_are_shown():
    node = {"col": 0, "row": 1, "type": "Monster", "children": [], "marks": [{"id": "FUR_COAT", "name": "Fur Coat"}]}
    boss = {"col": 0, "row": 2, "type": "Boss", "name": "Boss"}
    shown = play.render.game_map({"rows": [[node]], "boss": boss}, {(0, 1): 0}).plain
    assert "0:M★" in shown and "★ Fur Coat" in shown
    state = {"decision": "map_select", "choices": [node]}
    assert "Fur Coat" in play.choices_for(state)[0].label
    relic = {"name": "Lizard Tail", "description": "", "status": "UsedUp"}
    assert "Used up" in play.render.item(relic).plain


def test_map_fades_what_cannot_be_reached():
    def node(col, row, kind, *children, visited=False):
        return {"col": col, "row": row, "type": kind, "visited": visited,
                "children": [{"col": c, "row": row + 1} for c in children]}

    rows = [[node(0, 1, "Monster", 0, 1, visited=True), node(2, 1, "Monster", 2)],
            [node(0, 2, "Elite", 1), node(1, 2, "Shop", 1), node(2, 2, "Elite", 1)]]
    data = {"rows": rows, "boss": {"col": 1, "row": 3, "type": "Boss"}, "current_coord": {"col": 0, "row": 1}}
    shown = play.render.game_map(data, {(1, 2): 0})
    styles = {shown.plain[span.start:span.end]: str(span.style) for span in shown.spans}
    assert styles["0:$"] == "bold reverse yellow" and styles["[M]"] == "bold" and styles["B"] == "bold red"
    row = shown.split("\n")[2]
    assert [str(s.style) for s in row.spans if row.plain[s.start:s.end] == "E"] == ["dim", "dim"]


def test_health_changes_color():
    def color(hp, block=0):
        return str(play.render.health({"hp": hp, "max_hp": 100, "block": block}).spans[0].style)

    assert [color(80), color(40), color(20), color(20, 5)] == ["green", "yellow", "red", "dodger_blue1"]


def test_cards_line_up_and_wrapped_lines_stay_indented():
    cards = [{"name": name, "cost": 1, "type": "Attack", "rarity": "Basic", "description": "", **more}
             for name, more in (("打击", {}), ("Falling Star", {"star_cost": 2}))]
    titles = [play.render.card(card, cards).plain.splitlines()[0] for card in cards]
    assert len({cell_len(title[:title.index("Attack")]) for title in titles}) == 1
    console = Console(width=12)
    with console.capture() as capture:
        console.print(play.Hanging(Text("[0] Slime\n  Gain 4 Strength.\n")))
    assert [line.rstrip() for line in capture.get().splitlines()] == ["[0] Slime", "  Gain 4", "  Strength.", ""]


def test_equal_cards_are_counted():
    strike = {"name": "Strike", "cost": 1, "type": "Attack", "rarity": "Basic", "description": "Deal 6 damage."}
    shown = play.render.deck([{**strike, "index": 0}, {**strike, "index": 1}, {**strike, "cost": 0}]).plain
    assert shown.count("Strike") == 2 and "Strike ×2" in shown


def test_small_windows_leave_power_texts_to_the_explanations():
    async def script(app, pilot):
        app.state = app.engine.send("enter_room", type="combat", encounter="DECIMILLIPEDE_ELITE")
        app.show_state()
        text = app.state["enemies"][0]["powers"][0]["description"]
        assert text not in app.query_one("#scene").content.text.plain
        await pilot.press("h")
        assert text.replace("\n", " ") in str(app.screen.body)
        await pilot.resize_terminal(82, 24)  # with the explanations open
        await pilot.press("escape")
        await pilot.resize_terminal(130, 45)
        await pilot.pause()
        assert text.split("\n")[0] in app.query_one("#scene").content.text.plain

    drive(PlayApp("Ironclad", "ui", log=False), script, size=(80, 24))


def test_chinese_text_fills_the_line():
    def wrap(text, width):
        return [line.plain for line in Content(text).wrap(width)]

    assert wrap("饥饿 4 当有敌人死亡时，获得力量。", 14) == ["饥饿 4 当有敌", "人死亡时，获得", "力量。"]
    assert wrap("造成伤害，获得格挡。", 8) == ["造成伤", "害，获得", "格挡。"]  # no line starts with a comma
    assert wrap("他说：“你好”", 8) == ["他说：", "“你好”"]
    assert wrap("Gain 4 Strength.", 10) == ["Gain 4", "Strength."]
