"""Turn engine states into Rich text. Nothing here talks to the engine or handles input."""

import re

import rich._wrap
from engine import t, term
from rich.text import Text

# Rich, and Textual through it, breaks lines only at spaces. Chinese has none, so a whole sentence would move to the
# next line. Allow a break after every Chinese character, but not before closing or after opening punctuation.
_WIDE = r"\u2e80-\u9fff\uf900-\ufaff\uff00-\uffef"
rich._wrap.re_word = re.compile(
    rf"\s*(?:[（“‘《「『【]*(?:[{_WIDE}]|[^\s{_WIDE}]+)[，。！？；：、）”’》」』】…]*|\S)\s*")

TYPE_COLOR = {"Attack": "red", "Skill": "dodger_blue1", "Power": "magenta"}
RARITY_COLOR = {"Rare": "yellow", "Uncommon": "cyan", "Ancient": "magenta"}
INTENT_ICON = {"Attack": "⚔", "DeathBlow": "💀", "Defend": "🛡", "Buff": "⬆", "Heal": "✚", "Debuff": "⬇",
               "DebuffStrong": "⬇", "CardDebuff": "⬇", "StatusCard": "⬇", "Summon": "📢", "Sleep": "💤",
               "Stun": "💫", "Escape": "🏃"}
ORB_ICON = {"LightningOrb": "⚡", "FrostOrb": "❄", "DarkOrb": "🌑", "PlasmaOrb": "🔆", "GlassOrb": "💠"}
MAP_ICON = {"Monster": "M", "Elite": "E", "Boss": "B", "RestSite": "R", "Shop": "$", "Treasure": "T",
            "Unknown": "?", "Ancient": "A"}
MAP_TERM = {"Monster": "ENEMY", "Elite": "ELITE", "Boss": "BOSS", "RestSite": "REST", "Shop": "MERCHANT",
            "Treasure": "TREASURE", "Unknown": "UNKNOWN", "Ancient": "ANCIENT"}
SPHERE_SYMBOL = {"hidden": "??", "empty": "·", "relic": "RR", "curse": "!!", "gold": "g", "big_gold": "G",
                 "common_potion": "p", "rare_potion": "P", "common_card": "c1", "uncommon_card": "c2",
                 "rare_card": "c3"}


def rich(*parts) -> Text:
    """Join strings and (text, style) pairs."""
    return Text.assemble(*(part for part in parts if part))


def icons(text: str) -> str:
    return text.replace("[energy]", "⚡").replace("[star]", "⭐")


def lines(items) -> Text:
    return Text("\n").join(items)


def marks(node: dict) -> str:
    """The names of the relics or cards that marked a map node."""
    return "".join(f"  ★ {mark['name']}" for mark in node.get("marks") or [])


def node_name(kind: str) -> str:
    return term("map", f"LEGEND_{MAP_TERM.get(kind, 'UNKNOWN')}.title")


def character_name(character_id: str) -> str:
    return term("characters", f"{character_id.split('.')[-1].upper()}.title", character_id)


def act_name(number: int) -> str:
    return term("gameplay_ui", "ACT_NUMBER").replace("{actNumber}", str(number))


def ascension_name(level: int) -> str:
    title = term("ascension", f"LEVEL_{level:02}.title")
    if level == 0:
        return title
    return term("gameplay_ui", "ASCENSION_LEVEL").replace("{ascension}", str(level)) + f" · {title}"


def bar(current: int, maximum: int, width: int = 16) -> Text:
    filled = min(width, round(current / max(maximum, 1) * width))
    return rich(("█" * filled, "red"), ("░" * (width - filled), "dim"))


def card(info: dict, price: Text | None = None, note: Text | None = None) -> Text:
    """A card as a title line followed by its description and upgrade preview."""
    cost = info.get("card_cost", info["cost"])  # in the shop "cost" is the price
    title = rich((info["name"], f"bold {TYPE_COLOR.get(info['type'], '')}"),
                 (f"  {'X' if cost < 0 else cost}⚡", "cyan"))
    if info.get("star_cost"):
        title.append(f" {info['star_cost']}⭐", "yellow")
    kind = term("gameplay_ui", f"CARD_TYPE.{info['type'].upper()}", info["type"])
    rarity = term("gameplay_ui", f"CARD_RARITY.{info['rarity'].upper()}", info["rarity"])
    title.append(f"  {kind}", "dim").append(f" {rarity}", RARITY_COLOR.get(info["rarity"], "dim"))
    for key, style in (("enchantment", "magenta"), ("affliction", "red")):
        if info.get(key):
            amount = info.get(f"{key}_amount", "")
            title.append(f"  {info[key]}{f' {amount}' if amount else ''}", style)
    if note:
        title.append("  ").append_text(note)
    if price:
        title.append("  ").append_text(price)
    parts = [title, Text(f"  {icons(info['description'])}".replace("\n", "\n  "), "dim")]
    if upgrade := info.get("after_upgrade"):
        cost_change = f"{upgrade['cost']}⚡ " if upgrade["cost"] != cost else ""
        text = icons(upgrade["description"]).replace("\n", " ")
        parts.append(rich((f"  {t('Upgraded', '升级后')}: {cost_change}{text}", "green dim")))
    return lines(parts)


def item(info: dict, price: Text | None = None) -> Text:
    """A relic or potion."""
    counter = info.get("counter")
    title = rich((info["name"], "bold"), (f" ({counter})", "yellow") if counter is not None else None,
                 {"UsedUp": (f"  {t('Used up', '已用完')}", "red"),
                  "Melted": (f"  {t('Melted', '已融化')}", "red"),
                  "Disabled": (f"  {t('Inactive', '未生效')}", "dim")}.get(info.get("status")))
    if price:
        title.append("  ").append_text(price)
    return lines([title, Text(f"  {icons(info['description'])}", "dim")])


def tips(items: list[dict]) -> Text:
    """What the game explains when the mouse is over an item."""
    return lines(rich("  ", (tip["title"], "bold"), (f" {tip['cost']}⚡", "cyan") if tip.get("cost", -1) >= 0 else None,
                      (f"  {icons(tip['description'])}".replace("\n", " "), "dim")) for tip in items)


def option(info: dict) -> Text:
    """An option of an event."""
    parts = [rich((info["title"], "bold"),
                  (f"  💀 {t('This will kill you', '选择后你会死亡')}", "bold red") if info["will_kill"] else None),
             Text(f"  {icons(info['description'])}", "dim")]
    if info.get("tips"):
        parts.append(tips(info["tips"]))
    return lines(parts)


def all_tips(state: dict) -> list[dict]:
    """The explanations of everything on the screen, each one once."""
    found = {}

    def visit(value) -> None:
        if isinstance(value, list):
            for entry in value:
                visit(entry)
        elif isinstance(value, dict):
            for tip in value.get("tips") or []:
                found[tip["title"], tip["description"]] = tip
            for key, entry in value.items():
                if key != "tips":
                    visit(entry)

    visit(state)
    return list(found.values())


def power(info: dict, detail: bool) -> Text:
    amount = info["amount"]
    text = rich((info["name"], "red" if amount < 0 else "green"), f" {amount}" if amount else "")
    if detail:
        text.append(f" {icons(info['description'])}".replace("\n", " "), "dim")
    return text


def block(amount: int) -> tuple[str, str] | None:
    return (f"  🛡{amount}", "dodger_blue1") if amount else None


def status(state: dict) -> Text:
    """The one-line summary of the player and the position in the run."""
    player, context = state["player"], state.get("context") or {}
    text = rich((player["name"], "bold"), "  HP ", bar(player["hp"], player["max_hp"]),
                (f" {player['hp']}/{player['max_hp']}", "red"), block(player.get("block") or 0),
                (f"  {player['gold']} {term('static_hover_tips', 'MONEY_POUCH.title')}", "yellow"),
                f"  {t('Deck', '牌组')} {player['deck_size']}")
    if context.get("act"):
        text.append(f"  {act_name(context['act'])} {context['act_name']}"
                    f" · {term('static_hover_tips', 'FLOOR.title')} {context['floor']}", "dim")
    if bosses := [context[key]["name"] for key in ("boss", "second_boss") if context.get(key)]:
        text.append(f" · Boss {' + '.join(bosses)}", "dim")
    return text


def side(state: dict) -> Text:
    """Relics and potions."""
    player = state["player"]
    parts = [rich((t("Potions", "药水"), "bold underline"), f" {len(player['potions'])}/{player['potion_slots']}")]
    parts += [item(p) for p in player["potions"]] or [Text(t("None", "无"), "dim")]
    parts += [Text(), rich((t("Relics", "遗物"), "bold underline"))]
    parts += [item(r) for r in player["relics"]]
    return lines(parts)


def intent(info: dict) -> Text:
    text = Text(INTENT_ICON.get(info["type"], "❔"))
    if info.get("damage") is not None:
        text.append(f"{info['damage']}" + (f"×{info['hits']}" if info.get("hits") else ""), "bold red")
    else:
        text.append(f" {info.get('description', '')}", "dim")
    return text


def enemy(info: dict) -> Text:
    label = f"[{info['index']}] " if "index" in info else f"{t('Defeated', '已倒下')} "
    text = rich((label, "dim"), (info["name"], "bold"), "  ", bar(info["hp"], info["max_hp"]),
                f" {info['hp']}/{info['max_hp']}", block(info["block"]))
    for part in info["intents"] or []:
        text.append("  ").append_text(intent(part))
    return lines([text, *(rich("      ", power(p, detail=True)) for p in info["powers"] or [])])


def combat(state: dict) -> Text:
    stars = state.get("stars")
    parts = [rich((t(f"Round {state['round']}", f"第{state['round']}回合"), "bold"),
                  (f"  {state['energy']}/{state['max_energy']}⚡", "cyan"),
                  (f"  {stars}⭐", "yellow") if stars is not None else None,
                  f"  {term('gameplay_ui', 'DRAW_PILE')} {state['draw_pile_count']}"
                  f"  {term('gameplay_ui', 'DISCARD_PILE')} {state['discard_pile_count']}"
                  f"  {t('Exhaust Pile', '消耗牌堆')} {state['exhaust_pile_count']}")]
    parts += [rich("  ", power(p, detail=True)) for p in state["player_powers"] or []]
    if osty := state.get("osty"):
        parts.append(rich(f"  🦴 {osty['name']}  ", bar(osty["hp"], osty["max_hp"]),
                          f" {osty['hp']}/{osty['max_hp']}", block(osty.get("block") or 0)))
    if arrows := state.get("arrows"):
        parts.append(Text(f"  🏹 {term('static_hover_tips', 'ARROW.title')} {arrows['available']}/{arrows['total']}"))
    if melodies := state.get("melodies"):
        names = "  ".join(term("static_hover_tips", f"{melody.upper()}_MELODY.title") for melody in melodies)
        parts.append(Text(f"  🎵 {names}"))
    if orbs := state.get("orbs"):
        shown = "  ".join(f"{ORB_ICON.get(o['type'], '○')}{o['name']} {o['passive']}/{o['evoke']}" for o in orbs)
        parts.append(Text(f"  {shown}  ({len(orbs)}/{state.get('orb_slots', len(orbs))})"))
    parts += [Text(), *(enemy(e) for e in state["enemies"] + (state["reviving"] or []))]
    return lines(parts)


def crystal_sphere(state: dict) -> Text:
    left = state["divinations_left"]
    found = {cell for row in state["grid"] for cell in row} - {"hidden", "empty"}
    names = {"relic": t("Relic", "遗物"), "curse": t("Curse", "诅咒"),
             "gold": t("Gold", "金币"), "big_gold": t("Gold (large)", "金币（大）"),
             "common_potion": t("Common potion", "普通药水"), "rare_potion": t("Rare potion", "稀有药水"),
             "common_card": t("Common card", "普通卡牌"), "uncommon_card": t("Uncommon card", "罕见卡牌"),
             "rare_card": t("Rare card", "稀有卡牌")}
    return lines([
        rich((t(f"{left} divinations left", f"还剩下{left}次占卜"), "bold")),
        Text(t("An item is yours once all of its cells are uncovered.", "物品的所有格子都揭开后才会获得。"), "dim"),
        *(Text(f"{SPHERE_SYMBOL[cell]} = {names[cell]}") for cell in SPHERE_SYMBOL if cell in found)])


def game_over(state: dict) -> Text:
    won = state["victory"]
    return lines([rich((t("VICTORY", "胜利") if won else t("DEFEAT", "战败"), "bold green" if won else "bold red")),
                  Text(f"{term('main_menu_ui', 'LEADERBOARDS.scoreHeader')} {state['score']}"), Text(), status(state)])


def scene(state: dict) -> Text:
    """What the player sees above the list of choices."""
    decision = state["decision"]
    if decision == "combat_play":
        return combat(state)
    if decision == "crystal_sphere":
        return crystal_sphere(state)
    if decision == "game_over":
        return game_over(state)
    if decision == "event_choice":
        return lines([rich((state["event_name"], "bold")), Text(icons(state["description"] or ""))])
    if decision == "card_reward" and state.get("gold_earned"):
        gold = term("gameplay_ui", "COMBAT_REWARD_GOLD").replace("{gold}", str(state["gold_earned"]))
        return rich((f"+ {gold}", "yellow"))
    if decision == "relic_reward":
        return item(state["relic"])
    if decision == "potion_reward":
        return item(state["potion"])
    return Text()


def deck(cards: list[dict]) -> Text:
    return lines(card(c) for c in cards) if cards else Text(t("Empty", "空"), "dim")


CELL = 4  # characters per map column


def game_map(data: dict, choices: dict[tuple[int, int], int]) -> Text:
    """The act map, bottom to top. `choices` maps (col, row) to the number shown at that node."""
    nodes = {(n["col"], n["row"]): n for row in data["rows"] for n in row}
    boss, second = data["boss"], data.get("second_boss")
    nodes[boss["col"], boss["row"]] = {**boss, "children": [second] if second else []}
    if second:
        nodes[second["col"], second["row"]] = second
    width = CELL * (max(col for col, _ in nodes) + 1) + 1
    rows = sorted({row for _, row in nodes}, reverse=True)
    current = data.get("current_coord")
    here = (current["col"], current["row"]) if current else None

    parts, marked = [], set()
    for i, row in enumerate(rows):
        line = Text(" " * width)
        icons_here = []
        for col in range(width // CELL):
            node = nodes.get((col, row))
            if not node:
                continue
            icon, style, at = MAP_ICON.get(node["type"], "?"), "", col * CELL + CELL // 2
            if (col, row) == here:
                icon, style = f"[{icon}]", "bold green"
            elif (col, row) in choices:
                icon, style = f"{choices[col, row]}:{icon}", "bold yellow"
            elif node.get("visited"):
                style = "dim"
            start = at - len(icon) // 2
            if node.get("marks"):
                icon += "★"
                marked.add(marks(node).strip())
            icons_here.append((start, icon, style))
        for at, icon, style in reversed(icons_here):
            line = rich(line[:at], (icon, style), line[at + len(icon):])
        parts.append(rich((f"{row:>3} ", "dim"), line))
        if i + 1 < len(rows):
            edges = [" "] * width
            for (col, node_row), node in nodes.items():
                if node_row != rows[i + 1]:
                    continue
                for child in node.get("children") or []:
                    if child["row"] == row:
                        at = (col + child["col"]) * CELL // 2 + CELL // 2
                        edges[at] = "|" if child["col"] == col else "/" if child["col"] > col else "\\"
            parts.append(Text("    " + "".join(edges), "dim"))
    legend = "  ".join(f"{icon}={node_name(kind)}" for kind, icon in MAP_ICON.items())
    return lines([*parts, Text(), Text("  ".join([legend, *sorted(marked)]), "dim")])
