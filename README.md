# sts2-cli

<details open>
<summary><b>English</b></summary>

A CLI for Slay the Spire 2.

Runs the real game engine headless in your terminal — all damage, card effects, enemy AI, relics, and RNG are identical to the actual game. Everything is unlocked from the start: all characters, cards, relics, potions, and ascension levels — no timeline progression required.

![demo](docs/demo_en.png)

## Setup

Requirements:
- [Slay the Spire 2](https://store.steampowered.com/app/2868840/Slay_the_Spire_2/) on Steam
- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- Python 3.11+ with [Textual](https://textual.textualize.io) for the terminal UI

```bash
git clone https://github.com/wuhao21/sts2-cli.git
cd sts2-cli
./setup.sh      # copies the DLLs and texts from Steam → builds
python3 -m pip install "textual>=8,<9"
```

Or just run `python3 python/play.py` — it auto-detects and sets up on first run. If the game is not found, name its
folder: `./setup.sh "/path/to/Slay the Spire 2"`, or set `STS2_GAME_DIR`.

Tested with **v0.115.0 (commit 5b7e59a8)**. After updating the
installed game in Steam, rerun `./setup.sh` to refresh the engine DLLs and the
official English/Chinese localization, and to rebuild. Other game versions
may require adapter changes.

For a compatibility check, run `python3 python/play_full_run.py 5 Ironclad`
(repeat for Silent, Defect, Regent, Necrobinder, and Fool). A completed run reaches
victory or defeat; crashes, stalls, and timeouts return a nonzero exit code.

## Play

```bash
python3 python/play.py                        # start menu: new run or saved run (Chinese)
python3 python/play.py --lang en              # the same in English
python3 python/play.py --character Silent --ascension 10
python3 python/play.py --continue saves/x.save
python3 python/play.py --auto                 # watch a simple agent play
```

With [uv](https://docs.astral.sh/uv/), `uv run python/play.py` installs Textual by itself.

Choose with the number keys, with the arrow keys and Enter, or with the mouse. The bottom line lists the
other keys that work at the moment:

| Key | |
|---|---|
| `d` `m` `p` `i` | deck, map, combat piles, relics and potions |
| `h` | explain the powers in play and the keywords and cards that the current texts mention |
| `o` | use or discard a potion |
| `e` | end the turn |
| `s` / `l` / `c` | skip or cancel / leave or proceed / confirm several cards |
| `t` | Crystal Sphere: change the divination size |
| `PgUp` / `PgDn` | scroll the upper part when it does not fit |
| `Esc` / `q` | back / quit: save, or abandon the run |

The run is saved to `saves/` at every map, and the save is deleted when the run ends. Leaving inside a room returns to
the moment before entering it.

## JSON Protocol

For programmatic control (AI agents, RL, etc.), communicate via stdin/stdout JSON:

```bash
dotnet run --project src/Sts2Headless/Sts2Headless.csproj
```

```json
{"cmd": "start_run", "character": "Ironclad", "seed": "test", "ascension": 0}
{"cmd": "action", "action": "play_card", "args": {"card_index": 0, "target_index": 0}}
{"cmd": "action", "action": "end_turn"}
{"cmd": "action", "action": "select_map_node", "args": {"col": 3, "row": 1}}
{"cmd": "action", "action": "skip_card_reward"}
{"cmd": "action", "action": "card_reward_alternative", "args": {"id": "REROLL"}}
{"cmd": "action", "action": "divine", "args": {"x": 5, "y": 5, "tool": "big"}}
{"cmd": "get_state"}
{"cmd": "snapshot"}
{"cmd": "restore", "id": 1}
{"cmd": "quit"}
```

Each command returns one JSON object. `type` is `decision`, `error`, or the result of a query. A decision lists
what can be chosen:

| Decision | Actions |
|---|---|
| `map_select` | `select_map_node` (`col`, `row`) |
| `combat_play` | `play_card` (`card_index`, `target_index`), `end_turn`, `use_potion` / `discard_potion` (`potion_index`) |
| `card_select` | `select_cards` (`indices`: `"0,2"`), `skip_select` if `can_skip` |
| `card_reward` | `select_card_reward` (`card_index`), `skip_card_reward`, `card_reward_alternative` (`id`) |
| `relic_reward` | `take_relic_reward`, `skip_relic_reward` |
| `potion_reward` | the belt is full: `discard_potion`, `use_potion`, `skip_potion_reward` |
| `bundle_select` | `select_bundle` (`bundle_index`) |
| `event_choice` | `choose_option` (`option_index`) |
| `rest_site` | `choose_option` (`option_index`), `leave_room` if `can_leave` |
| `shop` | `buy_card` (`card_index`), `buy_relic` (`relic_index`), `buy_potion` (`potion_index`), `remove_card`, `leave_room` |
| `crystal_sphere` | `divine` (`x`, `y`, `tool`) |
| `game_over` | — |

Names and descriptions come from the engine with all values filled in, in the language given to `start_run`
(`"lang": "en"` or `"zh"`). `[energy]` and `[star]` stand for the game's icons. Use `id`, which does not depend
on the language, to recognize cards, relics, potions, powers, and enemies.
`game_over` has `victory`, the game's `score`, `ascension`, and `seed`.
`tips` on cards, relics, potions, orbs, and event options is what the game explains on hover: keywords, powers, and the
cards or potions that a text mentions. `will_kill` marks an event option that ends the run. `reviving` lists defeated
enemies that will come back; they cannot be targeted. `marks` names the relics or cards that marked a map node (Fur
Coat, Spoils Map). A relic's `status` is `Normal`, `Active`, `Disabled`, `UsedUp`, or `Melted`. `melodies` lists the Fool's
melodies (`Wah`, `Cho`, `Ki`) that are active this turn.
`last_turn` has the damage the player took and blocked (`damage_taken`, `damage_blocked`) since ending the previous turn.
`debuff` on a power tells whether it is harmful to its owner.
`can_play` (cards) and `can_use` (potions) say what is possible right now.

Invalid input returns `type: "error"` and changes nothing; `get_state` returns the current decision again.
Other commands: `get_map`, `get_deck` (the cards of the deck), `get_piles` (contents of the combat piles), `write_continue_save` and `load_save` (`path`).

For search, `snapshot` keeps the current moment in memory and returns its `id`, at any decision. `restore` (`id`)
goes back to it, as often as needed, and returns the decision; `drop_snapshot` (`id`) frees the memory. Snapshots
end with the run. Like the game's own saves, a snapshot includes the state of the random numbers: after a restore, the
same actions have the same results.

For tests: `set_player`, `enter_room`.

If a combat turn stalls beyond the adapter's bounded wait, the response has
`type: "error"` and `error_code: "combat_turn_timeout"`, with the current player HP,
round, and phase. This is an engine error; it does not mark the run as a defeat.
Stop automatic actions and retain the JSONL and engine stderr logs. While the
turn is stalled, further actions return the same error. If the engine recovers,
the first subsequent action returns the recovered decision without executing that action.

## Game Logs

Every run is automatically logged to `logs/` as a JSONL file (one JSON per line), recording each game state and action with timestamps. Logs older than 7 days are cleaned up automatically.

```bash
python3 python/play.py --no-log    # disable logging
```

**When filing a bug report, please attach the relevant log file from `logs/`** — it contains the full step-by-step game state needed to reproduce the issue.

## Architecture

```
Your code (Python / JS / LLM)
    │  JSON stdin/stdout
    ▼
src/Sts2Headless (C#)
    │  RunSimulator*.cs
    ▼
sts2.dll (game engine, unmodified)
  + src/GodotStubs (replaces GodotSharp.dll)
  + Harmony patches (replace the missing UI)
```

</details>

<details>
<summary><b>中文</b></summary>

杀戮尖塔2的命令行版本。

在终端里运行真实游戏引擎 — 所有伤害计算、卡牌效果、敌人AI、遗物触发、随机数都和真实游戏一致。所有内容从一开始就全部解锁：全角色、全卡牌、全遗物、全药水、全进阶等级，无需时间线进度。

![demo](docs/demo_zh.png)

## 安装

需要：
- [Slay the Spire 2](https://store.steampowered.com/app/2868840/Slay_the_Spire_2/) (Steam)
- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- Python 3.11+，以及终端界面使用的 [Textual](https://textual.textualize.io)

```bash
git clone https://github.com/wuhao21/sts2-cli.git
cd sts2-cli
./setup.sh      # 从 Steam 复制 DLL 和文本 → 编译
python3 -m pip install "textual>=8,<9"
```

或者直接运行 `python3 python/play.py`，首次会自动完成 setup。如果没有找到游戏，请指定游戏目录：
`./setup.sh "/path/to/Slay the Spire 2"`，或设置环境变量 `STS2_GAME_DIR`。

已验证 **v0.115.0（commit 5b7e59a8）**。通过 Steam 更新游戏后，
请重新运行 `./setup.sh`，同步游戏 DLL 和官方中英文文本并重新编译。
其他游戏版本可能需要修改适配代码。

可运行 `python3 python/play_full_run.py 5 Ironclad` 检查兼容性，并依次替换为
Silent、Defect、Regent、Necrobinder、Fool。“完成”指正常胜利或死亡；崩溃、卡住和超时
会返回非零退出码。

## 玩

```bash
python3 python/play.py                        # 开始菜单：新游戏或继续存档
python3 python/play.py --lang en              # English
python3 python/play.py --character Silent --ascension 10   # 静默猎手，进阶10
python3 python/play.py --continue saves/x.save
python3 python/play.py --auto                 # 观看简单 agent 自动游玩
```

使用 [uv](https://docs.astral.sh/uv/) 时，`uv run python/play.py` 会自动安装 Textual。

可以按数字键、用方向键加回车，或用鼠标选择。底部一行会列出当前可用的其他按键：

| 按键 | |
|---|---|
| `d` `m` `p` `i` | 牌组、地图、战斗牌堆、遗物和药水 |
| `h` | 说明场上的能力，以及当前文字中提到的关键词和卡牌 |
| `o` | 使用或丢弃药水 |
| `e` | 结束回合 |
| `s` / `l` / `c` | 跳过或取消 / 离开或前进 / 确认多张牌 |
| `t` | 水晶球：切换占卜大小 |
| `PgUp` / `PgDn` | 上方内容显示不全时翻页 |
| `Esc` / `q` | 返回 / 退出（存档，或放弃当前游戏） |

每次回到地图时自动存档到 `saves/`，一局结束后存档会被删除。在房间内退出时，进度会回到进入该房间之前。

## JSON 协议

除了交互模式，也可以通过 stdin/stdout JSON 协议编程控制（写 AI agent、RL 训练等）：

```bash
dotnet run --project src/Sts2Headless/Sts2Headless.csproj
```

```json
{"cmd": "start_run", "character": "Ironclad", "seed": "test", "ascension": 0}
{"cmd": "action", "action": "play_card", "args": {"card_index": 0, "target_index": 0}}
{"cmd": "action", "action": "end_turn"}
{"cmd": "action", "action": "select_map_node", "args": {"col": 3, "row": 1}}
{"cmd": "action", "action": "skip_card_reward"}
{"cmd": "action", "action": "card_reward_alternative", "args": {"id": "REROLL"}}
{"cmd": "action", "action": "divine", "args": {"x": 5, "y": 5, "tool": "big"}}
{"cmd": "get_state"}
{"cmd": "snapshot"}
{"cmd": "restore", "id": 1}
{"cmd": "quit"}
```

每个命令返回一个 JSON 对象。`type` 为 `decision`、`error` 或查询结果。决策状态会列出可选内容：

| 决策 | 可用操作 |
|---|---|
| `map_select` | `select_map_node` (`col`, `row`) |
| `combat_play` | `play_card` (`card_index`, `target_index`), `end_turn`, `use_potion` / `discard_potion` (`potion_index`) |
| `card_select` | `select_cards` (`indices`: `"0,2"`), `skip_select` （`can_skip` 为真时） |
| `card_reward` | `select_card_reward` (`card_index`), `skip_card_reward`, `card_reward_alternative` (`id`) |
| `relic_reward` | `take_relic_reward`, `skip_relic_reward` |
| `potion_reward` | 药水栏位已满：`discard_potion`, `use_potion`, `skip_potion_reward` |
| `bundle_select` | `select_bundle` (`bundle_index`) |
| `event_choice` | `choose_option` (`option_index`) |
| `rest_site` | `choose_option` (`option_index`), `leave_room` （`can_leave` 为真时） |
| `shop` | `buy_card` (`card_index`), `buy_relic` (`relic_index`), `buy_potion` (`potion_index`), `remove_card`, `leave_room` |
| `crystal_sphere` | `divine` (`x`, `y`, `tool`) |
| `game_over` | — |

名称和描述由引擎生成，数值已全部代入，语言由 `start_run` 的 `"lang"`（`"en"` 或 `"zh"`）决定。
`[energy]` 和 `[star]` 代表游戏中的图标。识别卡牌、遗物、药水、能力和敌人时请使用与语言无关的 `id`。
`game_over` 包含 `victory`、游戏的得分 `score`、进阶等级 `ascension` 和种子 `seed`。
卡牌、遗物、药水、充能球和事件选项的 `tips` 是游戏的悬停说明：关键词、能力，以及文字中提到的卡牌或药水。
`will_kill` 表示选择该事件选项后会死亡。`reviving` 列出已倒下但会复活的敌人，不能作为目标。
`marks` 是标记了该地图节点的遗物或卡牌（皮草大衣、藏宝图）。遗物的 `status` 为 `Normal`、`Active`、`Disabled`、
`UsedUp`（已用完）或 `Melted`（已融化）。`melodies` 列出愚者本回合已激活的旋律（`Wah`、`Cho`、`Ki`）。
`last_turn` 是结束上回合后玩家受到和格挡的伤害（`damage_taken`、`damage_blocked`）；能力的 `debuff` 表示它是否为负面效果。
`can_play`（卡牌）和 `can_use`（药水）表示当前能否使用。

非法输入返回 `type: "error"`，不会改变任何状态；`get_state` 可重新获取当前决策。
其他命令：`get_map`、`get_deck`（牌组内容）、`get_piles`（战斗牌堆内容）、`write_continue_save` 和 `load_save`（`path`）。

用于搜索：`snapshot` 在任意决策点把当前时刻保存在内存中并返回 `id`；`restore`（`id`）可以反复回到该时刻，并返回
当时的决策；`drop_snapshot`（`id`）释放内存。快照在本局结束后失效。与游戏自己的存档一样，快照包含随机数状态：恢复后，
相同的操作得到相同的结果。

测试用命令：`set_player`、`enter_room`。

战斗回合结算超时时，接口返回 `type: "error"`、
`error_code: "combat_turn_timeout"`，并保留当前血量、回合数和阶段。
这表示引擎异常，不会判定本局死亡。请停止自动操作并保留 JSONL 和引擎 stderr 日志。
卡住期间，后续操作会继续返回该错误；引擎恢复后，第一次提交的操作只返回恢复后的决策状态，不会执行该操作。

## 游戏日志

每局游戏会自动记录到 `logs/` 目录下的 JSONL 文件中，包含每一步的游戏状态和操作，附带时间戳。超过 7 天的旧日志会自动清理。

```bash
python3 python/play.py --no-log    # 关闭日志
```

**提交 bug 报告时，请附上 `logs/` 中对应的日志文件** — 它包含了复现问题所需的完整游戏步骤。

## 架构

```
你的代码 (Python / JS / LLM)
    │  JSON stdin/stdout
    ▼
src/Sts2Headless (C#)
    │  RunSimulator*.cs
    ▼
sts2.dll (游戏引擎, 未修改)
  + src/GodotStubs (替代 GodotSharp.dll)
  + Harmony patches (代替缺失的界面)
```

</details>
