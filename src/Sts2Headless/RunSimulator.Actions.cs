using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.TestSupport;

namespace Sts2Headless;

/// <summary>Player actions: one Do… method per protocol action.</summary>
public partial class RunSimulator
{
    private Dictionary<string, object?> DoMapSelect(Player player, Dictionary<string, object?>? args)
    {
        if (args == null || !args.ContainsKey("col") || !args.ContainsKey("row"))
            return Error("select_map_node requires 'col' and 'row'");

        if (_runState?.CurrentRoom is not (null or MapRoom))
            return Error($"Cannot travel from {_runState.CurrentRoom.GetType().Name}; finish or leave the room first");

        var col = Convert.ToInt32(args["col"]);
        var row = Convert.ToInt32(args["row"]);
        if (!TravelablePoints().Any(p => p.coord.col == col && p.coord.row == row))
            return Error($"Map node ({col},{row}) is not reachable from the current position");
        var coord = new MapCoord((byte)col, (byte)row);

        // Reset tracking for new room
        _rewardsProcessed = false;
        _lastKnownHp = player.Creature?.CurrentHp ?? 0;

        Log($"Moving to map coord ({col},{row})");

        // BUG-013: Wait for any pending actions (relic sessions, etc.) to complete before entering new room
        WaitForActionExecutor();
        _syncCtx.Pump();

        _checkpoint = SaveManager.ToJson(RunManager.Instance.ToSave(_runState!.CurrentRoom));

        // Call EnterMapCoord directly (same as what MoveToMapCoordAction does in TestMode)
        // This avoids the action executor which can swallow errors silently.
        RunManager.Instance.EnterMapCoord(coord).GetAwaiter().GetResult();
        _syncCtx.Pump();
        WaitForActionExecutor();

        return DetectDecisionPoint();
    }

    private Dictionary<string, object?> DoPlayCard(Player player, Dictionary<string, object?>? args)
    {
        if (args == null || !args.ContainsKey("card_index"))
            return Error("play_card requires 'card_index'");

        var cardIndex = Convert.ToInt32(args["card_index"]);
        var pcs = player.PlayerCombatState;
        if (pcs == null || !CombatManager.Instance.IsInProgress)
            return Error("Not in combat");

        var hand = pcs.Hand.Cards;
        if (cardIndex < 0 || cardIndex >= hand.Count)
            return Error($"Invalid card index {cardIndex}, hand has {hand.Count} cards");

        var card = hand[cardIndex];

        // Cards that do not pick an enemy resolve their own targets inside the engine.
        Creature? target = null;
        if (card.TargetType == TargetType.AnyEnemy && !TryPickEnemy(args, $"Card {card.Id.Entry}", out target, out var error))
            return error!;

        // Check if card can be played
        if (!card.CanPlay(out var reason, out var _))
        {
            return Error($"Cannot play card {card.GetType().Name}: {reason}");
        }

        Log($"Playing card {card.GetType().Name} (index {cardIndex}) targeting {(target != null ? target.Monster?.GetType().Name ?? "creature" : "none")}");

        var handCountBefore = hand.Count;
        var playsBefore = CombatManager.Instance.History.CardPlaysStarted.Count();

        var playAction = new PlayCardAction(card, target);
        RunManager.Instance.ActionQueueSet.EnqueueWithoutSynchronizing(playAction);
        WaitForActionExecutor();

        // Check if card play had no effect: hand unchanged and the engine recorded no play.
        // The hand alone is not enough, some cards return to it when played (Particle Wall).
        var handAfter = pcs.Hand.Cards;
        if (handAfter.Count == handCountBefore && cardIndex < handAfter.Count && handAfter[cardIndex] == card
            && CombatManager.Instance.History.CardPlaysStarted.Count() == playsBefore)
        {
            return Error($"Card could not be played (still in hand after action): {card.GetType().Name} [{card.Id}]");
        }

        return DetectDecisionPoint();
    }

    /// <summary>
    /// The enemy named by target_index, or the only one alive. With several enemies the choice is a
    /// real decision, so a missing index is an error instead of silently hitting enemy 0 (#79).
    /// </summary>
    private static bool TryPickEnemy(Dictionary<string, object?> args, string what,
        out Creature? target, out Dictionary<string, object?>? error)
    {
        var alive = CombatManager.Instance.DebugOnlyGetState()?.Enemies.Where(e => e.IsAlive).ToList() ?? new();
        if (args.GetValueOrDefault("target_index") is { } index)
        {
            target = alive.ElementAtOrDefault(Convert.ToInt32(index));
            error = target == null ? Error($"Invalid target_index {index}, {alive.Count} enemies are alive") : null;
        }
        else
        {
            target = alive.Count == 1 ? alive[0] : null;
            error = alive.Count > 1
                ? Error($"{what} targets a single enemy (AnyEnemy); " +
                        $"'target_index' is required when multiple enemies are alive ({alive.Count}).")
                : null;
        }
        return error == null;
    }

    private bool IsPlayPhase() =>
        _runState?.Players[0].PlayerCombatState?.Phase == MegaCrit.Sts2.Core.Combat.PlayerTurnPhase.Play;

    private Dictionary<string, object?> DoEndTurn(Player player)
    {
        if (!CombatManager.Instance.IsInProgress)
            return Error("Not in combat");

        if (!IsPlayPhase())
        {
            // Might be between phases — pump and check
            _syncCtx.Pump();
            if (!IsPlayPhase())
            {
                if (!CombatManager.Instance.IsInProgress || player.Creature.IsDead)
                    return DetectDecisionPoint();
                // Brief wait for ThreadPool if sync context didn't catch it
                Thread.Sleep(100);
                _syncCtx.Pump();
                if (!IsPlayPhase())
                {
                    if (!CombatManager.Instance.IsInProgress || player.Creature.IsDead || HasPendingSelection)
                        return DetectDecisionPoint();
                    _combatTurnTimedOut = true;
                    return CombatTurnTimeoutState(player);
                }
            }
        }

        // Ensure no actions are still running before ending turn
        WaitForActionExecutor();

        Log($"Ending turn (round={CombatManager.Instance.DebugOnlyGetState()?.RoundNumber ?? 0})");
        _turnStarted.Reset();
        _combatEnded.Reset();

        // Submit exactly once. Cancelling and resubmitting can leave queued EndTurn
        // actions that skip an extra turn when the original continuation eventually resumes.
        // Keep yield suppression on through multi-hit attacks and the bounded wait.
        YieldPatches.SuppressYield = true;
        try
        {
            PlayerCmd.EndTurn(player, canBackOut: false);
            var deadline = Environment.TickCount64 + 5000;
            while (true)
            {
                _syncCtx.Pump();
                if (!CombatManager.Instance.IsInProgress || player.Creature.IsDead || HasPendingSelection)
                    break;
                if (_turnStarted.IsSet && IsPlayPhase()) break;
                if (Environment.TickCount64 >= deadline) break;
                Thread.Sleep(5);
            }
        }
        finally
        {
            YieldPatches.SuppressYield = false;
        }

        // A stalled phase transition is an engine error, not evidence of player death.
        // Completion/death and external selections still use their normal decision paths.
        if (CombatManager.Instance.IsInProgress && !IsPlayPhase() &&
            !player.Creature.IsDead && !HasPendingSelection)
        {
            _combatTurnTimedOut = true;
            return CombatTurnTimeoutState(player);
        }

        return DetectDecisionPoint();
    }

    private Dictionary<string, object?> DoSelectCardReward(Dictionary<string, object?>? args)
    {
        if (!_cardSelector.HasPendingReward)
            return Error("No pending card reward");
        if (args == null || !args.ContainsKey("card_index"))
            return Error("select_card_reward requires 'card_index'");

        var idx = Convert.ToInt32(args["card_index"]);
        var cards = _cardSelector.PendingRewardCards!;
        if (idx < 0 || idx >= cards.Count)
            return Error($"Invalid card index {idx}, {cards.Count} cards available");
        return ResolveCardReward(new CardRewardSelection { card = cards[idx].Card });
    }

    private Dictionary<string, object?> DoSkipCardReward()
    {
        if (!_cardSelector.HasPendingReward)
            return Error("No pending card reward");
        var skip = _cardSelector.PendingSkip;
        return skip == null
            ? Error("This card reward cannot be skipped")
            : ResolveCardReward(new CardRewardSelection { alternative = skip });
    }

    /// <summary>Take a relic-granted alternative: REROLL (Driftwood) or SACRIFICE (Pael's Wing).</summary>
    private Dictionary<string, object?> DoCardRewardAlternative(Dictionary<string, object?>? args)
    {
        if (!_cardSelector.HasPendingReward)
            return Error("No pending card reward");
        var id = args?.GetValueOrDefault("id")?.ToString();
        var choice = _cardSelector.PendingAlternatives.FirstOrDefault(a => a.OptionId == id);
        return choice == null
            ? Error($"Card reward alternative '{id}' is not available")
            : ResolveCardReward(new CardRewardSelection { alternative = choice });
    }

    private Dictionary<string, object?> ResolveCardReward(CardRewardSelection selection)
    {
        _cardSelector.ResolveReward(selection);
        return DetectDecisionPoint();
    }

    /// <summary>Uncover cells of the Crystal Sphere with a big (3x3) or small (1x1) divination.</summary>
    private Dictionary<string, object?> DoDivine(Dictionary<string, object?>? args)
    {
        if (_pendingMinigame is not { } game)
            return Error("No Crystal Sphere minigame in progress");
        if (args == null || !args.ContainsKey("x") || !args.ContainsKey("y"))
            return Error("divine requires 'x' and 'y'");

        var x = Convert.ToInt32(args["x"]);
        var y = Convert.ToInt32(args["y"]);
        var tool = args.GetValueOrDefault("tool")?.ToString() ?? "big";
        if (x < 0 || y < 0 || x >= game.GridSize.X || y >= game.GridSize.Y)
            return Error($"Cell ({x},{y}) is outside the {game.GridSize.X}x{game.GridSize.Y} grid");
        if (tool is not ("big" or "small"))
            return Error($"Unknown tool '{tool}', expected 'big' or 'small'");

        game.SetTool(tool == "big"
            ? CrystalSphereMinigame.CrystalSphereToolType.Big
            : CrystalSphereMinigame.CrystalSphereToolType.Small);
        // The last divination resumes the event, which may block on a card reward prompt. Run it off
        // this thread; from then on the event's own room task tracks the progress.
        var last = game.DivinationCount == 1;
        if (last) _pendingMinigame = null;
        var click = Task.Run(() => game.CellClicked(game.cells[x, y]));
        if (!last) click.GetAwaiter().GetResult();
        return DetectDecisionPoint();
    }

    private Dictionary<string, object?> CrystalSphereState(CrystalSphereMinigame game, Player player)
    {
        // Only uncovered cells are described, exactly what the player sees on the board.
        var grid = Enumerable.Range(0, game.GridSize.Y).Select(y =>
            Enumerable.Range(0, game.GridSize.X).Select(x =>
            {
                var cell = game.cells[x, y];
                return cell.IsHidden ? "hidden" : cell.Item == null ? "empty" : CrystalSphereItemName(cell.Item);
            }).ToList()).ToList();

        return new Dictionary<string, object?>
        {
            ["type"] = "decision",
            ["decision"] = "crystal_sphere",
            ["context"] = RunContext(),
            ["divinations_left"] = game.DivinationCount,
            ["grid"] = grid,
            ["player"] = PlayerSummary(player),
        };
    }

    private static string CrystalSphereItemName(CrystalSphereItem item)
    {
        var data = item.ToSerializable();
        return data.type switch
        {
            CrystalSphereItemType.CardReward => $"{data.cardRarity}_card".ToLowerInvariant(),
            CrystalSphereItemType.Potion => $"{data.potionRarity}_potion".ToLowerInvariant(),
            CrystalSphereItemType.Gold => data.isBigGold ? "big_gold" : "gold",
            _ => data.type.ToString().ToLowerInvariant(),
        };
    }

    private Dictionary<string, object?> DoBuyCard(Dictionary<string, object?>? args) =>
        BuyFromShop(args, "buy_card", "card_index", inv => inv.CharacterCardEntries.Concat(inv.ColorlessCardEntries));

    private Dictionary<string, object?> DoBuyRelic(Dictionary<string, object?>? args) =>
        BuyFromShop(args, "buy_relic", "relic_index", inv => inv.RelicEntries);

    private Dictionary<string, object?> DoBuyPotion(Dictionary<string, object?>? args) =>
        BuyFromShop(args, "buy_potion", "potion_index", inv => inv.PotionEntries);

    private Dictionary<string, object?> DoRemoveCard()
    {
        if (_runState?.CurrentRoom is not MerchantRoom)
            return Error("Not in a shop");
        var removal = RunManager.Instance.MerchantSynchronizer.GetLocalInventory().CardRemovalEntry;
        return removal == null ? Error("No card removal available") : Purchase(removal, "card removal");
    }

    private Dictionary<string, object?> BuyFromShop(Dictionary<string, object?>? args, string action,
        string indexKey, Func<MerchantInventory, IEnumerable<MerchantEntry>> select)
    {
        if (_runState?.CurrentRoom is not MerchantRoom)
            return Error("Not in a shop");
        if (args == null || !args.ContainsKey(indexKey))
            return Error($"{action} requires '{indexKey}'");

        var idx = Convert.ToInt32(args[indexKey]);
        var entries = select(RunManager.Instance.MerchantSynchronizer.GetLocalInventory()).ToList();
        if (idx < 0 || idx >= entries.Count) return Error($"Invalid {indexKey} {idx}");
        return Purchase(entries[idx], $"{action} {idx}");
    }

    private Dictionary<string, object?> Purchase(MerchantEntry entry, string label)
    {
        if (!entry.IsStocked) return Error("Already purchased");
        if (!entry.EnoughGold) return Error("Not enough gold");

        PurchaseStatus? failure = null;
        void OnFailed(PurchaseStatus status) => failure = status;
        entry.PurchaseFailed += OnFailed;
        try
        {
            // Purchases can open a selection (card removal; relic pickups such as Kifuda, #80),
            // so run as a room task and yield at the first prompt.
            _pendingRoomTask = Task.Run(() => RunManager.Instance.MerchantSynchronizer.PurchaseLocalEntry(entry));
            var state = DetectDecisionPoint();
            Log($"Purchase {label}: {failure?.ToString() ?? "ok"}");
            return failure switch
            {
                null => state,
                PurchaseStatus.FailureSpace => Error("Purchase failed: no free potion slot"),
                PurchaseStatus.FailureForbidden => Error("Purchase failed: forbidden by an active effect"),
                _ => Error($"Purchase failed: {failure}"),
            };
        }
        finally { entry.PurchaseFailed -= OnFailed; }
    }

    private Dictionary<string, object?> DoSelectBundle(Dictionary<string, object?>? args)
    {
        if (_pendingBundleTcs == null || _pendingBundles == null)
            return Error("No pending bundle selection");
        if (args == null || !args.ContainsKey("bundle_index"))
            return Error("select_bundle requires 'bundle_index'");

        var idx = Convert.ToInt32(args["bundle_index"]);
        if (idx < 0 || idx >= _pendingBundles.Count)
            return Error($"Invalid bundle_index {idx}, {_pendingBundles.Count} packs available");
        Log($"Bundle selection: pack {idx}");
        var bundles = _pendingBundles;
        var tcs = _pendingBundleTcs;
        _pendingBundles = null;
        _pendingBundleTcs = null;

        tcs.TrySetResult(bundles[idx]);

        _syncCtx.Pump();
        WaitForActionExecutor();
        return DetectDecisionPoint();
    }

    private Dictionary<string, object?> DoSelectCards(Dictionary<string, object?>? args)
    {
        if (!_cardSelector.HasPending)
            return Error("No pending card selection");
        if (args == null || !args.ContainsKey("indices"))
            return Error("select_cards requires 'indices' (comma-separated card indices)");

        var options = _cardSelector.PendingOptions!;
        var indices = new List<int>();
        foreach (var part in $"{args["indices"]}".Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(part, out var index) || index < 0 || index >= options.Count)
                return Error($"Invalid card index '{part}', {options.Count} cards available");
            if (indices.Contains(index))
                return Error($"Card index {index} is selected twice");
            indices.Add(index);
        }
        var (min, max) = (_cardSelector.PendingMinSelect, _cardSelector.PendingMaxSelect);
        if (indices.Count < min || indices.Count > max)
            return Error($"Select {(min == max ? $"{min}" : $"{min} to {max}")} cards, got {indices.Count}");

        Log($"Card selection: indices [{string.Join(",", indices)}]");
        _cardSelector.ResolvePending(indices.Select(i => options[i]).ToList());
        _syncCtx.Pump();
        WaitForActionExecutor();

        return DetectDecisionPoint();
    }

    private Dictionary<string, object?> DoSkipSelect()
    {
        if (!_cardSelector.HasPending)
            return Error("No pending card selection");
        if (!_cardSelector.PendingCanSkip)
            return Error("This card selection cannot be skipped");
        Log("Skipping card selection");
        _cardSelector.ResolvePending([]);
        _syncCtx.Pump();
        WaitForActionExecutor();
        return DetectDecisionPoint();
    }

    private Dictionary<string, object?> DoUsePotion(Player player, Dictionary<string, object?>? args)
    {
        if (args == null || !args.ContainsKey("potion_index"))
            return Error("use_potion requires 'potion_index'");

        var idx = Convert.ToInt32(args["potion_index"]);
        var potionsList = player.Potions.ToList();
        if (idx < 0 || idx >= potionsList.Count) return Error($"Invalid potion index {idx}");
        var potion = potionsList[idx];

        // Self-targeting potions ignore any target_index the caller provides.
        Creature? target = null;
        if (potion.TargetType is TargetType.Self or TargetType.TargetedNoCreature)
            target = player.Creature;
        else if (potion.TargetType == TargetType.AnyEnemy && !TryPickEnemy(args, $"Potion {potion.Id.Entry}", out target, out var error))
            return error!;

        Log($"Using potion: {potion.GetType().Name} at slot {idx} target={target?.GetType().Name ?? "none"}");
        try
        {
            var action = new MegaCrit.Sts2.Core.GameActions.UsePotionAction(potion, target, CombatManager.Instance.IsInProgress);
            RunManager.Instance.ActionQueueSet.EnqueueWithoutSynchronizing(action);
            WaitForActionExecutor();
            _syncCtx.Pump();

            // The engine takes the potion off the belt before its effect starts, so a potion that
            // is still there was refused. Keep it and say so.
            if (player.Potions.Contains(potion))
                return Error($"Potion {potion.Id.Entry} could not be used; it was not consumed");
            RetryPotionReward();
        }
        catch (Exception ex)
        {
            return ErrorWithTrace($"Use potion {potion.Id.Entry} failed", ex);
        }

        return DetectDecisionPoint();
    }

    private Dictionary<string, object?> DoDiscardPotion(Player player, Dictionary<string, object?>? args)
    {
        if (args == null || !args.ContainsKey("potion_index"))
            return Error("discard_potion requires 'potion_index'");

        var idx = Convert.ToInt32(args["potion_index"]);
        var potionsList = player.Potions.ToList();
        if (idx < 0 || idx >= potionsList.Count) return Error($"Invalid potion index {idx}");
        var potion = potionsList[idx];

        PotionCmd.Discard(potion).GetAwaiter().GetResult();
        _syncCtx.Pump();
        RetryPotionReward();
        return DetectDecisionPoint();
    }

    /// <summary>
    /// A potion reward needs a free slot. With a full belt, wait until the player makes room or skips it.
    /// </summary>
    private async Task<bool> CanTakeReward(Reward reward)
    {
        if (reward is not PotionReward potion) return true;
        while (!potion.Player.HasOpenPotionSlots)
        {
            var tcs = _pendingPotionTcs = new TaskCompletionSource<bool>();
            _pendingPotion = potion.Potion;
            if (!await tcs.Task) return false;
        }
        return true;
    }

    private void RetryPotionReward() => AnswerPotionReward(true);

    private void AnswerPotionReward(bool retry)
    {
        var tcs = _pendingPotionTcs;
        _pendingPotion = null;
        _pendingPotionTcs = null;
        tcs?.SetResult(retry);
    }

    private Dictionary<string, object?> DoSkipPotionReward()
    {
        if (_pendingPotion == null)
            return Error("No pending potion reward");
        AnswerPotionReward(false);
        return DetectDecisionPoint();
    }

    private Dictionary<string, object?> DoChooseOption(Dictionary<string, object?>? args)
    {
        if (args == null || !args.ContainsKey("option_index"))
            return Error("choose_option requires 'option_index'");

        var optionIndex = Convert.ToInt32(args["option_index"]);
        Log($"Choosing option {optionIndex}");

        // Dispatch based on ROOM TYPE (not event state) to avoid cross-contamination
        if (_runState?.CurrentRoom is RestSiteRoom restSiteRoom)
        {
            var restOptions = restSiteRoom.Options;
            if (optionIndex < 0 || optionIndex >= restOptions.Count)
                return Error($"Invalid option index {optionIndex}, rest site has {restOptions.Count} options");
            if (!restOptions[optionIndex].IsEnabled)
                return Error($"Rest site option {restOptions[optionIndex].OptionId} is disabled");

            // The engine clears the options once the visit is used up; Miniature Tent keeps the
            // rest available. RestSiteState moves on to the map only when none are left.
            _pendingRoomTask = Task.Run(async () =>
            {
                if (await RunManager.Instance.RestSiteSynchronizer.ChooseLocalOption(optionIndex))
                    _usedRestSite = restSiteRoom;
            });
        }
        else if (_runState?.CurrentRoom is EventRoom)
        {
            var options = RunManager.Instance.EventSynchronizer.GetLocalEvent().CurrentOptions;
            if (optionIndex < 0 || optionIndex >= options.Count)
                return Error($"Invalid option index {optionIndex}, the event has {options.Count} options");
            if (options[optionIndex].IsLocked)
                return Error($"Event option {optionIndex} is locked");

            // DetectDecisionPoint waits for completion or the next external prompt; the task stays tracked
            // across select_cards / rewards / bundles. Do not finish the event by hand: some options
            // legitimately stay on the same page (Slippery Bridge Hold On, #59).
            _pendingRoomTask = Task.Run(() => options[optionIndex].Chosen());
        }
        else
            return Error("There are no options to choose here");

        WaitForActionExecutor();
        return DetectDecisionPoint();
    }

    /// <summary>Like in the game, a rest site must be used before leaving, unless nothing is available.</summary>
    private bool CanLeave(RestSiteRoom room) => _usedRestSite == room || !room.Options.Any(o => o.IsEnabled);

    private Dictionary<string, object?> DoLeaveRoom()
    {
        switch (_runState?.CurrentRoom)
        {
            case MerchantRoom:
            case RestSiteRoom rest when CanLeave(rest):
                Log("Leaving room");
                ForceToMap();
                WaitForActionExecutor();
                return DetectDecisionPoint();
            case RestSiteRoom:
                return Error("Choose a rest site option first");
            case EventRoom:
                return Error("An event is left through its own options");
            default:
                return Error("There is no room to leave");
        }
    }
}
