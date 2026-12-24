# CLAUDE.md

## Testing Requirements

Any code change MUST pass a full regression test before claiming completion:

```bash
# Run 5 games per character, ALL must complete (0 crashes/stuck)
for char in Ironclad Silent Defect Regent Necrobinder Fool; do
    STS2_GAME_DIR="$HOME/Library/Application Support/Steam/steamapps/common/Slay the Spire 2/SlayTheSpire2.app/Contents/Resources/data_sts2_macos_arm64" python3 python/play_full_run.py 5 "$char" 2>&1 | grep -E "Wins|Completed"
done
```

Expected: `Completed: 5/5` for every character.

Unit tests and lint, with `pytest`, `pytest-xdist`, `textual` and `ruff` installed (see `pyproject.toml`):

```bash
python3 -m pytest -n 8
ruff check python tests scripts
```

## Localization

- Always use the game's official Chinese translations (from `localization_zhs/`, not in the repo, created by setup.sh)
- Never invent translations — look them up
- All user-facing strings must go through `t(en, zh)` for bilingual support
- Names and descriptions are formatted by the engine (`Text(...)`, `Description(card)`); never export raw templates or
  resolve them in Python. Icons are exported as `[energy]` and `[star]`

## Build

```bash
~/.dotnet-arm64/dotnet build src/Sts2Headless/Sts2Headless.csproj
```

## Key Architecture

- `src/Sts2Headless/RunSimulator*.cs` — one partial class, split by concern:
  - `RunSimulator.cs` — run lifecycle, action dispatch, waiting on the engine
  - `.Actions.cs` — player actions (`Do…`); `.State.cs` — decision point detection and serialization
  - `.Engine.cs` — engine start-up and Harmony patches; `.CardSelector.cs` — card prompts; `.Text.cs` — exported text
  - `.Saves.cs` — save/load and snapshots; `.Debug.cs` — `set_player`, `enter_room`
- `src/Sts2Headless/Snapshot.cs` — copies and restores the mutable object graph of the engine in place
- `src/Sts2Headless/Program.cs` — JSON command router
- `src/GodotStubs/` — replacement GodotSharp.dll (no-op Godot types)
- `python/engine.py` — starts the engine and speaks the protocol; setup check, `t()`, `term()` (official terms)
- `python/play.py` — Textual UI (input, workers); `python/render.py` — states to Rich text
- `python/agent.py` — simple agent for `play.py --auto` and `python/play_full_run.py` (batch testing, stdlib only)
- `lib/` — game DLLs (not in repo, copied by setup.sh)
- `localization_eng/`, `localization_zhs/` — bilingual loc data (not in repo, extracted from the game by setup.sh)

## Runtime

Targets .NET 10 with `Lib.Harmony` from NuGet. The Harmony shipped with the game refuses the .NET 10 runtime, and
2.x releases do not support .NET 11, so do not add `RollForward` or reference `lib/0Harmony.dll`.

## Conventions

- **Event completion**: trust `localEvent.IsFinished`. Never gate on "option count unchanged after a choice" — events legitimately loop on the same page (Slippery Bridge Hold On) and post-selection continuations (heal/enchant/add-card) often run on the same options page; force-finishing kills them silently.
- **Same run as the game**: `StartRun` and `LoadSave` follow the steps of the game's lobby and `NGame`, not the `…ForTest`
  helpers. `TestMode` is on because of the missing UI, but it also changes a few rules; `ApplyUiPatches` undoes those. Check
  new `TestMode.IsOn`/`IsOff` branches after a game update.
- **Async selection continuations**: any path whose effect can open a card_select / card_reward / bundle (event option, shop relic pickup, etc.) must run on `Task.Run(...)` and yield as soon as `_cardSelector.HasPending` / `HasPendingReward` / `_pendingBundles != null` appears. Set the field that opens a prompt last: the main thread may answer at once. The Task completes naturally once the external `select_cards` feeds the selector's TCS. Reference shape: `DoChooseOption`, `Purchase`.
- **Never block a thread while waiting for the player**: wait with a `TaskCompletionSource`. A snapshot can restore a waiting
  task, but not the stack of a blocked thread; `WhenEngineIsIdle` then reports that the engine is busy. State that a snapshot
  must cover has to be reachable from a static field that `Snapshot` does not ignore; the IDs of the snapshots themselves
  are kept outside. Random numbers are restored too and never reshuffled, because the game's saves store their exact state.
- **DynamicVar preview during serialization**: `UpdateDynamicVarPreview` mutates the live card. Read through `WithPreview`, which clears it **before and after** — leaving the card in preview state corrupts subsequent play actions (Momentum Strike `PlayCardAction` failure).

## Protocol notes

- `card_select` decision uses key `cards` (not `options`) and action `select_cards` with comma-separated `indices`.
- `AnyEnemy` cards/potions require `target_index` when ≥2 enemies are alive; with a single alive enemy the adapter auto-targets.
- `snapshot`, `restore` and `drop_snapshot` work at every decision; `start_run` and `load_save` drop all snapshots.
- Potions have `can_use`: the engine leaves this check to its UI, and a combat potion used outside of combat breaks the next fight.
- `get_state` returns the current decision without acting; use it to recover after an `error` response.
- `select_map_node` only accepts nodes listed in the current `map_select` choices.
- Several `card_reward` decisions can follow one combat; every other action is rejected until each is taken or skipped.
- `relic_reward` asks for each relic from a chest, fight, event or relic: `take_relic_reward` or `skip_relic_reward`.
  Relics that the game does not let you skip (Neow's Bones) are taken without asking.
- `potion_reward` appears when the belt is full: `discard_potion` or `use_potion` makes room, `skip_potion_reward` declines.
- Rejected input returns an error and must not change anything. `leave_room` works only in shops and used rest sites.
- Saving inside a room writes `_checkpoint`, the run as it was before entering it.
- Decisions only have `deck_size`; `get_deck` returns the cards.
- `get_piles` returns the combat piles; the draw pile is sorted so that its order stays hidden.
- `card_reward.alternatives` lists relic-granted choices (`REROLL`, `SACRIFICE`); take one with `card_reward_alternative` and its `id`.
- `crystal_sphere` shows an 11x11 `grid` (`grid[y][x]`); act with `divine` (`x`, `y`, `tool`: `big` or `small`).
- Combat rewards run through the engine's own `Reward` flow (`CollectCombatRewards`); do not add cards or gold by hand.
