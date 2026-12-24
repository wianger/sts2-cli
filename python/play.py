#!/usr/bin/env python3
"""
Play Slay the Spire 2 in the terminal.

Usage:
  python3 play.py                       # start menu: new run or saved run
  python3 play.py --character Silent    # start a run right away
  python3 play.py --auto                # watch the simple agent play
"""

from __future__ import annotations

import argparse
import json
import os
import random
import sys
from collections import Counter
from collections.abc import Callable
from dataclasses import dataclass, field
from datetime import datetime

try:
    from textual import on, work
    from textual.app import App, ComposeResult
    from textual.binding import Binding
    from textual.containers import Horizontal, Vertical, VerticalScroll
    from textual.coordinate import Coordinate
    from textual.screen import ModalScreen
    from textual.widgets import DataTable, Footer, OptionList, Static
    from textual.widgets.option_list import Option
except ModuleNotFoundError:
    sys.exit("缺少 Textual / Textual is missing. Run: python3 -m pip install textual")

import render
from agent import next_action
from engine import (
    CHARACTERS,
    MAX_ASCENSION,
    SAVE_DIR,
    Engine,
    EngineError,
    ensure_setup,
    set_lang,
    t,
    term,
)
from game_log import GameLogger
from render import Hanging, rich
from rich.text import Text


@dataclass
class Choice:
    """One line of the choice list: an engine action, or a function of the app."""
    label: Text | str
    action: str = ""
    args: dict = field(default_factory=dict)
    key: str = ""
    call: Callable[[], None] | None = None
    enabled: bool = True
    targets: list[Choice] | None = None  # ask for one of these first


KEYS = "0123456789abfgjkuvwxyz"  # the letters that mean nothing else


def numbered(items: list[Choice]) -> list[Choice]:
    for key, choice in zip(KEYS, items, strict=False):
        choice.key = key
    return items


def price(cost: int, gold: int) -> Text:
    return rich((f"{cost} {term('static_hover_tips', 'MONEY_POUCH.title')}", "green" if cost <= gold else "red"))


def enemy_targets(state: dict, action: str, args: dict, damage: list[dict] | None = None) -> list[Choice] | None:
    """The enemies to choose from, or None if the engine can pick the only one."""
    if len(state["enemies"]) < 2:
        return None
    hits = {d["target_index"]: d.get("total_damage", d["damage"]) for d in damage or [] if "damage" in d}
    return numbered([Choice(render.enemy(e, state["enemies"], hits.get(e["index"])), action,
                            {**args, "target_index": e["index"]})
                     for e in state["enemies"]])


def potion_choices(state: dict) -> list[Choice]:
    """Use or discard each potion."""
    choices = []
    for potion in state["player"]["potions"]:
        args = {"potion_index": potion["index"]}
        targets = None
        if potion["target_type"] == "AnyEnemy" and state["decision"] == "combat_play":
            targets = enemy_targets(state, "use_potion", args)
        choices.append(Choice(rich((t("Use ", "使用 "), "green"), render.item(potion)), "use_potion", args,
                              enabled=potion["can_use"], targets=targets))
        choices.append(Choice(rich((t("Discard ", "丢弃 "), "red"), potion["name"]), "discard_potion", args))
    return numbered(choices)


def choices_for(state: dict) -> list[Choice]:
    """Everything the player can do at a decision point, except card selections and the crystal sphere."""
    decision = state["decision"]
    skip = term("gameplay_ui", "CHOOSE_CARD_SKIP_BUTTON")

    if decision == "map_select":
        return numbered([Choice(rich((f"{render.MAP_ICON.get(n['type'], '?')}  {render.node_name(n['type'])}",
                                      render.MAP_COLOR.get(n["type"], "")), render.marks(n)),
                                "select_map_node", {"col": n["col"], "row": n["row"]}) for n in state["choices"]])

    if decision == "combat_play":
        cards = []
        for info in state["hand"]:
            args = {"card_index": info["index"]}
            targets = None
            if info["target_type"] == "AnyEnemy":
                targets = enemy_targets(state, "play_card", args, info.get("damage_by_target"))
            cards.append(Choice(render.card(info, state["hand"]), "play_card", args,
                                enabled=info["can_play"], targets=targets))
        end = term("gameplay_ui", "END_TURN_BUTTON").replace("{turnNumber}", str(state["round"]))
        return [*numbered(cards), Choice(end, "end_turn", key="e")]

    if decision == "card_reward":
        choices = [Choice(render.card(c, state["cards"]), "select_card_reward", {"card_index": c["index"]})
                   for c in state["cards"]]
        choices += [Choice(rich((a["name"], "cyan")), "card_reward_alternative", {"id": a["id"]})
                    for a in state["alternatives"]]
        return numbered(choices) + ([Choice(skip, "skip_card_reward", key="s")] if state["can_skip"] else [])

    if decision == "relic_reward":
        return [Choice(t("Take", "获得"), "take_relic_reward", key="0"), Choice(skip, "skip_relic_reward", key="s")]

    if decision == "potion_reward":
        return [*potion_choices(state), Choice(skip, "skip_potion_reward", key="s")]

    if decision == "bundle_select":
        return numbered([Choice(render.deck(b["cards"]),
                                "select_bundle", {"bundle_index": b["index"]}) for b in state["bundles"]])

    if decision == "event_choice":
        return numbered([Choice(render.option(o), "choose_option", {"option_index": o["index"]},
                                enabled=not o["is_locked"]) for o in state["options"]])

    if decision == "rest_site":
        choices = numbered([Choice(rich((o["name"], "bold"), (f"\n  {render.icons(o['description'])}", "dim")),
                                   "choose_option", {"option_index": o["index"]}, enabled=o["is_enabled"])
                            for o in state["options"]])
        leave = Choice(term("gameplay_ui", "PROCEED_BUTTON"), "leave_room", key="l")
        return choices + ([leave] if state["can_leave"] else [])

    if decision == "shop":
        gold = state["player"]["gold"]
        choices = []
        for kind in ("card", "relic", "potion"):
            offers = [offer for offer in state[f"{kind}s"] if offer["is_stocked"]]
            for offer in offers:
                cost = price(offer["cost"], gold)
                label = render.card(offer, offers, cost) if kind == "card" else render.item(offer, cost)
                choices.append(Choice(label, f"buy_{kind}", {f"{kind}_index": offer["index"]},
                                      enabled=offer["cost"] <= gold))
        removal = []
        if cost := state.get("card_removal_cost"):
            title = term("merchant_room", "MERCHANT.cardRemovalService.title")
            removal = [Choice(rich((title, "bold"), "  ", price(cost, gold)), "remove_card",
                              key="r", enabled=cost <= gold)]
        return [*numbered(choices), *removal, Choice(t("Leave the shop", "离开商店"), "leave_room", key="l")]

    return []


def prompt_for(state: dict) -> str:
    decision = state["decision"]
    if decision == "card_select":
        low, high = state["min_select"], state["max_select"]
        prompt = state["prompt"] or t("Choose cards", "选择卡牌")
        if low == high == 1:
            return prompt
        count = str(low) if low == high else f"{low}–{high}"
        return f"{prompt}  ({t(f'choose {count}', f'选择{count}张')})"
    return {
        "map_select": t("Choose a path", "选择路线"),
        "combat_play": t("Play a card", "出牌"),
        "card_reward": term("static_hover_tips", "CARD_REWARD.title"),
        "relic_reward": t("Take this relic?", "要获得这件遗物吗？"),
        "potion_reward": t("Your potion slots are full. Make room or skip this potion.",
                           "药水栏位已满。请腾出位置，或跳过这瓶药水。"),
        "bundle_select": t("Choose a card pack", "选择一个卡牌包"),
        "event_choice": term("static_hover_tips", "ROOM_EVENT.title"),
        "rest_site": term("static_hover_tips", "ROOM_REST.title"),
        "shop": term("static_hover_tips", "ROOM_MERCHANT.title"),
    }.get(decision, "")


def deck_changes(old: list[dict], new: list[dict]) -> str:
    """For example "-Strike +Bash x2"."""
    before, after = (Counter(c["name"] for c in cards) for cards in (old, new))
    return "  ".join(f"{sign}{name}" + (f" x{count}" if count > 1 else "")
                     for sign, diff in (("-", before - after), ("+", after - before))
                     for name, count in diff.items())


def list_saves() -> list[tuple[str, str]]:
    """(path, description) of every readable save, newest first."""
    saves = []
    if not os.path.isdir(SAVE_DIR):
        return saves
    paths = [os.path.join(SAVE_DIR, name) for name in os.listdir(SAVE_DIR) if name.endswith(".save")]
    for path in sorted(paths, key=os.path.getmtime, reverse=True):
        try:
            with open(path, encoding="utf-8") as f:
                data = json.load(f)
            player = data["players"][0]
            text = "  ".join([
                f"{datetime.fromtimestamp(os.path.getmtime(path)):%Y-%m-%d %H:%M}",
                render.character_name(player["character_id"]), render.ascension_name(data.get("ascension", 0)),
                render.act_name(data.get("current_act_index", 0) + 1),
                f"{term('static_hover_tips', 'FLOOR.title')} {len(data.get('visited_map_coords', []))}",
                f"HP {player['current_hp']}/{player['max_hp']}", f"{t('Seed', '种子')} {data['rng']['seed']}"])
        except (OSError, ValueError, LookupError, TypeError):
            continue
        saves.append((path, text))
    return saves


class InfoScreen(ModalScreen):
    """Scrollable text on top of the game."""
    BINDINGS = [Binding("escape,q,enter", "dismiss", "Close")]

    def __init__(self, title: str, body: Text):
        super().__init__()
        self.title_text, self.body = title, body

    def compose(self) -> ComposeResult:
        with VerticalScroll(id="info") as box:
            box.border_title = self.title_text
            box.border_subtitle = "Esc"
            yield Static(Hanging(self.body))


class PlayApp(App):
    TITLE = "sts2-cli"
    ENABLE_COMMAND_PALETTE = False
    # These come before the list of choices, which would take the page keys for itself.
    BINDINGS = [Binding("pagedown", "scroll(1)", "▼", priority=True),
                Binding("pageup", "scroll(-1)", "▲", priority=True)]
    HORIZONTAL_BREAKPOINTS = [(0, "-narrow"), (110, "-wide")]
    CSS = """
    #status { height: auto; padding: 0 1; background: $panel; }
    #main { height: 1fr; }
    #left { width: 2fr; }
    #scene-box { height: 1fr; padding: 0 1; }
    #side-box { width: 1fr; border-left: solid $panel; padding: 0 1; }
    .-narrow #side-box { display: none; }
    #prompt { padding: 0 1; text-style: bold; color: $accent; }
    #choices { height: auto; max-height: 65%; border: none; }
    #choices > .option-list--option-highlighted { background: $accent 25%; }
    #sphere { height: auto; max-height: 65%; display: none; }
    .no-scene #scene-box { display: none; }
    .no-scene #choices { height: 1fr; max-height: 100%; }
    .menu #side-box, .menu #scene-box { display: none; }
    .menu #left { align: center middle; }
    .menu #prompt { width: 90%; max-width: 100; text-align: center; }
    .menu #choices { width: 90%; max-width: 100; height: auto; max-height: 80%; }
    InfoScreen { align: center middle; }
    #info { width: 90%; height: 90%; border: round $accent; padding: 0 1; background: $surface; }
    """

    def __init__(self, character: str | None = None, seed: str | None = None, ascension: int = 0,
                 save_path: str | None = None, auto: bool = False, log: bool = True, delay: float = 0.3):
        super().__init__()
        self.character, self.seed, self.ascension = character, seed, ascension
        self.save_path = save_path  # an existing save to continue, or None for a new run; updated at every map
        self.auto, self.log_enabled, self.delay = auto, log, delay
        self.rng = random.Random(seed)
        self.engine: Engine | None = None
        self.state: dict | None = None
        self.deck: list[dict] | None = None  # as it was at the last decision outside of combat
        self.choices: list[Choice] = []
        self.picked: list[int] = []
        self.back: Callable[[], None] | None = None  # what Escape does
        self.busy = False
        self.saved_to: str | None = None
        for key, action, label in (
                ("d", "deck", t("Deck", "牌组")), ("m", "map", t("Map", "地图")),
                ("p", "piles", t("Piles", "牌堆")), ("o", "potions", t("Potions", "药水")),
                ("i", "items", t("Relics", "遗物")), ("h", "tips", t("Explain", "说明")),
                ("t", "tool", t("Divination size", "占卜大小")),
                ("escape", "back", t("Back", "返回")), ("q", "leave", t("Quit", "退出"))):
            self.bind(key, action, description=label)

    def compose(self) -> ComposeResult:
        yield Static(id="status")
        with Horizontal(id="main"):
            with Vertical(id="left"):
                with VerticalScroll(id="scene-box", can_focus=False):
                    yield Static(id="scene")
                yield Static(id="prompt")
                yield OptionList(id="choices")
                yield DataTable(id="sphere", show_header=False)
            with VerticalScroll(id="side-box", can_focus=False):
                yield Static(id="side")
        yield Footer()

    def on_mount(self) -> None:
        if self.save_path or self.character:
            self.start_run()
        else:
            self.show_menu()

    # ─── Start menu ───

    def show_menu(self) -> None:
        self.state = None
        self.query_one("#status", Static).update(rich(("sts2-cli", "bold")))
        self.query_one("#main").add_class("menu")
        self.ask(f"Slay the Spire 2\n\n{t('New run', '新游戏')}\n", numbered([
            Choice(render.character_name(c), call=lambda c=c: self.choose_ascension(c)) for c in CHARACTERS])
            + [Choice(rich((t("Continue: ", "继续："), "cyan"), text), call=lambda p=path: self.load(p))
               for path, text in list_saves()])

    def choose_ascension(self, character: str) -> None:
        def start(level: int) -> None:
            self.character, self.ascension, self.save_path = character, level, None
            self.start_run()

        levels = [Choice(render.ascension_name(n), call=lambda n=n: start(n)) for n in range(MAX_ASCENSION + 1)]
        self.ask(f"{render.character_name(character)}\n", numbered(levels), back=self.show_menu)

    def load(self, path: str) -> None:
        self.save_path = path
        self.start_run()

    # ─── Talking to the engine ───

    def start_run(self) -> None:
        run_seed = self.seed or "".join(random.choices("0123456789ABCDEFGHJKLMNPQRSTUVWXYZ", k=12))
        lang = t("en", "zh")
        if self.save_path:
            command = ("load_save", {"path": os.path.abspath(self.save_path), "lang": lang})
        else:
            command = ("start_run", {"character": self.character, "seed": run_seed,
                                     "ascension": self.ascension, "lang": lang})
            name = f"{self.character.lower()}_{run_seed}_{datetime.now():%Y%m%d_%H%M%S}.save"
            self.save_path = os.path.join(SAVE_DIR, name.replace("/", "_"))
        self.run_seed = run_seed
        self.deck = None
        self.set_busy(True)
        self.talk(*command, new_engine=True)

    def act(self, action: str, **args) -> None:
        self.set_busy(True)
        self.talk("action", {"action": action, "args": args})

    @work(thread=True, exclusive=True)
    def talk(self, cmd: str, fields: dict, new_engine: bool = False) -> None:
        """Send a command, then show the resulting state. Runs in a thread so the UI stays responsive."""
        try:
            if new_engine:
                self.close_engine()
                logger = GameLogger(self.character or "continued", self.run_seed) if self.log_enabled else None
                self.engine = Engine(logger)
            response = self.engine.send(cmd, **fields)
            error = response if response["type"] == "error" else None
            if error and error.get("error_code") != "combat_turn_timeout" and not new_engine:
                # The rejected action changed nothing, so ask for the current decision again.
                response = self.engine.send("get_state")
            map_data = saved = deck = None
            if response.get("decision") not in (None, "combat_play"):
                deck = self.engine.send("get_deck")["cards"]
            if response.get("decision") == "map_select":
                map_data = self.engine.send("get_map")
                saved = self.engine.send("write_continue_save", path=os.path.abspath(self.save_path))
        except EngineError as failure:
            error = response = {"type": "error", "message": str(failure)}
            map_data = saved = deck = None
        self.call_from_thread(self.receive, response, error, map_data, saved, deck)

    def receive(self, response: dict, error: dict | None, map_data: dict | None = None, saved: dict | None = None,
                deck: list[dict] | None = None) -> None:
        self.set_busy(False)
        if error:
            self.notify(error["message"], severity="error", timeout=8)
        if saved and not saved.get("success"):
            self.notify(t("Save failed: ", "存档失败：") + saved["message"], severity="error")
        if response["type"] == "error":
            self.show_failure(response)
            return
        if deck is not None:
            if self.deck is not None and (changes := deck_changes(self.deck, deck)):
                self.notify(changes, title=t("Deck", "牌组"))
            self.deck = deck
        if response["decision"] == "game_over":
            self.delete_save()
        self.state, self.map_data = response, map_data
        self.show_state()
        if self.auto and response["decision"] != "game_over":
            self.set_timer(self.delay, self.auto_step)

    def auto_step(self) -> None:
        action, args = next_action(self.state, self.rng)
        self.act(action, **args)

    def show_failure(self, error: dict) -> None:
        """The run cannot go on. This is not a defeat."""
        text = error["message"]
        if error.get("error_code") == "combat_turn_timeout":
            text = t("Combat stalled. Stopping without recording a defeat; see the game log for details.",
                     "战斗卡住了，本次运行已停止，未判定为死亡；详情请查看游戏日志。")
        self.auto, self.state = False, None
        self.set_scene(rich((text, "red")))
        self.ask("", self.end_choices())

    def end_choices(self) -> list[Choice]:
        return [Choice(t("New run", "新游戏"), key="n", call=self.new_run),
                Choice(t("Quit", "退出"), key="x", call=self.exit)]

    def new_run(self) -> None:
        self.save_path = self.seed = None
        self.show_menu()

    def delete_save(self) -> None:
        """Like in the game, a run that is over cannot be continued."""
        if os.path.isfile(self.save_path):
            os.remove(self.save_path)

    def close_engine(self) -> None:
        if self.engine:
            self.engine.close()
            self.engine = None

    def on_unmount(self) -> None:
        self.close_engine()

    def set_busy(self, busy: bool) -> None:
        self.busy = busy
        self.query_one("#choices").disabled = self.query_one("#sphere").disabled = busy

    # ─── Showing a decision ───

    def show_state(self) -> None:
        state = self.state
        self.show_scene()
        self.query_one("#side", Static).update(Hanging(render.side(state)))
        box = self.query_one("#scene-box")
        box.scroll_home(animate=False)
        if state["decision"] == "map_select":  # the map is taller than the box; show the next nodes
            above = max(n["row"] for n in self.map_nodes()) - max(n["row"] for n in state["choices"])
            self.call_after_refresh(lambda: box.scroll_to(y=2 * above - box.size.height // 2, animate=False))
        if state["decision"] == "crystal_sphere":
            self.show_sphere(state["grid"])
        elif state["decision"] == "card_select":
            self.picked = []
            self.ask_cards()
        elif state["decision"] == "game_over":
            self.ask("", self.end_choices())
        else:
            self.ask(prompt_for(state), choices_for(state))

    def show_scene(self) -> None:
        """The parts that depend on the size of the window."""
        state = self.state
        self.query_one("#status", Static).update(render.status(state, self.size.width - 2))
        if state["decision"] == "map_select":
            choices = {(n["col"], n["row"]): i for i, n in enumerate(state["choices"])}
            self.set_scene(render.game_map(self.map_data, choices))
        else:
            self.set_scene(render.scene(state, compact=self.size.height < 30))

    def on_resize(self) -> None:
        def update() -> None:
            if self.state and len(self.screen_stack) == 1:
                self.show_scene()

        self.call_later(update)  # the app takes over the new size after this event

    def set_scene(self, scene: Text) -> None:
        """Without a scene, the list of choices gets the whole height."""
        self.query_one("#main").remove_class("menu")
        self.query_one("#scene", Static).update(Hanging(scene))
        self.query_one("#left").set_class(not scene.plain, "no-scene")

    def map_nodes(self) -> list[dict]:
        bosses = [self.map_data[key] for key in ("boss", "second_boss") if self.map_data.get(key)]
        return [*bosses, *(n for row in self.map_data["rows"] for n in row)]

    def ask(self, prompt: str, choices: list[Choice], back: Callable[[], None] | None = None,
            highlight: int | None = None) -> None:
        """Show a list of choices. Number keys, letters, arrows with Enter, and clicks all work."""
        self.choices, self.back = choices, back
        self.query_one("#prompt", Static).update(prompt)
        self.query_one("#sphere").display = False
        widget = self.query_one("#choices", OptionList)
        widget.display = True
        widget.clear_options()
        labels = [rich((f"{c.key or ' '} ", "bold yellow"), c.label) for c in choices]
        widget.add_options([Option(Hanging(label if c.enabled else Text(label.plain, "dim")), disabled=not c.enabled)
                            for c, label in zip(choices, labels, strict=True)])
        first = next((i for i, c in enumerate(choices) if c.enabled), None)
        widget.highlighted = first if highlight is None else highlight
        if highlight is None:  # show the list from the top, even if the first choices are not available
            self.call_after_refresh(widget.scroll_home, animate=False)
        widget.focus()
        self.call_after_refresh(self.refresh_bindings)  # scrolling depends on the new layout

    def ask_cards(self, highlight: int | None = None) -> None:
        """Choose cards. With a maximum of one, choosing a card is the answer; otherwise it toggles."""
        state = self.state
        low, high = state["min_select"], state["max_select"]
        choices = []
        for info in state["cards"]:
            index = info["index"]
            if high == 1:
                choices.append(Choice(render.card(info, state["cards"]), "select_cards", {"indices": str(index)}))
            else:
                mark = ("[✓] ", "bold green") if index in self.picked else ("[ ] ", "dim")
                label = rich(mark, render.card(info, state["cards"]))
                choices.append(Choice(label, call=lambda i=index: self.toggle_card(i)))
        numbered(choices)
        if high > 1:
            choices.append(Choice(f"{t('Confirm', '确认')} ({len(self.picked)}/{high})", "select_cards",
                                  {"indices": ",".join(map(str, self.picked))}, key="c",
                                  enabled=low <= len(self.picked) <= high))
        if state["can_skip"]:
            label = term("gameplay_ui", "CHOOSE_CARD_SKIP_BUTTON") if low == 0 else t("Cancel", "取消")
            choices.append(Choice(label, "skip_select", key="s"))
        self.ask(prompt_for(state), choices, highlight=highlight)

    def toggle_card(self, index: int) -> None:
        if index in self.picked:
            self.picked.remove(index)
        elif len(self.picked) < self.state["max_select"]:
            self.picked.append(index)
        self.ask_cards(highlight=index)

    # ─── Crystal Sphere ───

    tool = "big"

    def show_sphere(self, grid: list[list[str]]) -> None:
        self.choices = []
        self.query_one("#choices").display = False
        table = self.query_one("#sphere", DataTable)
        cursor = table.cursor_coordinate if table.row_count else Coordinate(5, 5)
        table.display = True
        table.clear(columns=True)
        table.add_columns(*(f"{x}" for x in range(len(grid[0]))))
        table.add_rows([[render.SPHERE_SYMBOL[cell] for cell in row] for row in grid])
        table.cursor_coordinate = cursor
        table.focus()
        self.refresh_bindings()
        self.show_tool()

    def show_tool(self) -> None:
        size = t("big (3x3)", "大幅占卜（3x3）") if self.tool == "big" else t("small (1 cell)", "小幅占卜（1 格）")
        self.query_one("#prompt", Static).update(
            t(f"Divination: {size}. T changes it, Enter divines.", f"{size}。按 T 切换，按回车占卜。"))

    def action_tool(self) -> None:
        self.tool = "small" if self.tool == "big" else "big"
        self.show_tool()

    @on(DataTable.CellSelected, "#sphere")
    def divine(self, event: DataTable.CellSelected) -> None:
        if not self.busy:
            self.act("divine", x=event.coordinate.column, y=event.coordinate.row, tool=self.tool)

    # ─── Input ───

    def on_key(self, event) -> None:
        if len(self.screen_stack) > 1 or self.busy or not event.character:
            return
        for choice in self.choices:
            if choice.key == event.character and choice.enabled:
                event.stop()
                self.choose(choice)
                return

    @on(OptionList.OptionSelected, "#choices")
    def option_selected(self, event: OptionList.OptionSelected) -> None:
        if not self.busy and event.option_index < len(self.choices):
            self.choose(self.choices[event.option_index])

    def choose(self, choice: Choice) -> None:
        if choice.targets:
            self.ask(t("Choose a target", "选择目标"), choice.targets, back=self.show_state)
        elif choice.call:
            choice.call()
        else:
            self.act(choice.action, **choice.args)

    def check_action(self, action: str, parameters: tuple) -> bool:
        """Offer only the keys that do something now."""
        decision = self.state["decision"] if self.state else None
        if len(self.screen_stack) > 1:
            return action in ("dismiss", "quit")
        if action in ("deck", "map", "items"):
            return self.state is not None
        if action == "tips":
            return self.state is not None and bool(render.all_tips(self.state))
        if action == "piles":
            return decision == "combat_play"
        if action == "potions":
            return decision not in (None, "game_over", "crystal_sphere", "card_select", "card_reward",
                                    "bundle_select", "potion_reward", "relic_reward") \
                and bool(self.state["player"]["potions"])
        if action == "tool":
            return decision == "crystal_sphere"
        if action == "scroll":
            box = self.query_one("#scene-box")
            return box.display and box.max_scroll_y > 0
        if action == "back":
            return self.back is not None
        return True

    def action_back(self) -> None:
        if self.back:
            self.back()

    def action_scroll(self, pages: int) -> None:
        box = self.query_one("#scene-box")
        box.scroll_relative(y=pages * max(1, box.size.height - 1), animate=False)

    def action_deck(self) -> None:
        self.look("get_deck", lambda data: InfoScreen(f"{t('Deck', '牌组')} ({len(data['cards'])})",
                                                      render.deck(data["cards"])))

    def action_items(self) -> None:
        self.push_screen(InfoScreen(t("Relics and potions", "遗物和药水"), render.side(self.state)))

    def action_tips(self) -> None:
        self.push_screen(InfoScreen(t("Explanations", "说明"), render.tips(render.all_tips(self.state))))

    def action_map(self) -> None:
        self.look("get_map", lambda data: InfoScreen(t("Map", "地图"), render.game_map(data, {})))

    def action_piles(self) -> None:
        def show(data: dict) -> InfoScreen:
            names = {"draw": term("gameplay_ui", "DRAW_PILE"), "discard": term("gameplay_ui", "DISCARD_PILE"),
                     "exhaust": t("Exhaust Pile", "消耗牌堆")}
            parts = []
            for key, name in names.items():
                parts += [rich((f"{name} ({len(data[key])})", "bold underline")), render.deck(data[key]), Text()]
            return InfoScreen(t("Piles (the draw pile is sorted)", "牌堆（抽牌堆已排序）"), render.lines(parts))

        self.look("get_piles", show)

    def look(self, cmd: str, screen: Callable[[dict], InfoScreen]) -> None:
        if not self.busy and (data := self.query_engine(cmd)):
            self.push_screen(screen(data))

    def query_engine(self, cmd: str, **fields) -> dict | None:
        """Send a command that answers at once and so needs no worker. Failures are shown, not raised."""
        try:
            response = self.engine.send(cmd, **fields)
        except EngineError as failure:
            response = {"type": "error", "message": str(failure)}
        if response["type"] == "error":
            self.notify(response["message"], severity="error", timeout=8)
            return None
        return response

    def action_potions(self) -> None:
        if not self.busy:
            self.ask(t("Potions", "药水"), potion_choices(self.state), back=self.show_state)

    def action_leave(self) -> None:
        if self.state is None or self.state["decision"] == "game_over" or not self.engine:
            self.exit()
            return
        if self.busy:
            return
        self.auto = False
        note = "" if self.state["decision"] == "map_select" else t(
            " (as it was before entering this room)", "（进度为进入本房间之前）")
        self.ask(t("Quit", "退出"), [
            Choice(t("Save and quit", "存档并退出") + note, key="y", call=self.save_and_quit),
            Choice(term("main_menu_ui", "ABANDON_RUN"), key="a", call=self.ask_abandon),
            Choice(t("Keep playing", "继续游戏"), key="c", call=self.show_state)], back=self.show_state)

    def save_and_quit(self) -> None:
        path = os.path.abspath(self.save_path)
        if self.query_engine("write_continue_save", path=path):
            self.saved_to = path
            self.exit()

    def ask_abandon(self) -> None:
        question = "  ".join(term("main_menu_ui", f"ABANDON_RUN_CONFIRMATION.{part}") for part in ("header", "body"))
        self.ask(question, [Choice(t("Keep playing", "继续游戏"), key="c", call=self.show_state),
                            Choice(term("main_menu_ui", "ABANDON_RUN"), key="y", call=self.abandon)],
                 back=self.show_state)

    def abandon(self) -> None:
        self.delete_save()
        self.exit()


def main() -> None:
    parser = argparse.ArgumentParser(description="Play Slay the Spire 2 in the terminal")
    parser.add_argument("--character", choices=CHARACTERS, help="start a run without the menu")
    parser.add_argument("--ascension", type=int, default=0, choices=range(MAX_ASCENSION + 1), metavar="0-10")
    parser.add_argument("--seed", help="fixed seed, to replay the same run")
    parser.add_argument("--continue", dest="save_path", metavar="FILE",
                        help="continue a save; it is updated at every map and deleted when the run ends")
    parser.add_argument("--auto", action="store_true", help="let the simple agent play")
    parser.add_argument("--lang", choices=["zh", "en"], default="zh", help="display language")
    parser.add_argument("--no-log", action="store_true", help="do not write a log to logs/")
    args = parser.parse_args()

    set_lang(args.lang)
    if args.save_path and not os.path.isfile(args.save_path):
        parser.error(f"save not found: {args.save_path}")
    character = args.character
    if not character and not args.save_path and (args.auto or args.seed or args.ascension):
        character = CHARACTERS[0]

    ensure_setup()
    app = PlayApp(character, args.seed, args.ascension, args.save_path, args.auto, not args.no_log)
    app.run()
    if app.saved_to:
        print(t("Saved. Continue with:", "已存档。继续游戏："))
        print(f"  python3 python/play.py --continue {os.path.relpath(app.saved_to)}")


if __name__ == "__main__":
    main()
