using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.TestSupport;

namespace Sts2Headless;

/// <summary>Player actions: one Do… method per protocol action.</summary>
public partial class RunSimulator
{
    private Dictionary<string, object?> DoMapSelect(Dictionary<string, object?> args)
    {
        if (_runState?.CurrentRoom is not (null or MapRoom))
            return Error($"Cannot travel from {_runState.CurrentRoom.GetType().Name}; finish or leave the room first");

        if (IntArg(args, "col") is not { } col || IntArg(args, "row") is not { } row)
            return Error("select_map_node requires 'col' and 'row'");
        if (!TravelablePoints().Any(p => p.coord.col == col && p.coord.row == row))
            return Error($"Map node ({col},{row}) is not reachable from the current position");
        var coord = new MapCoord(col, row);

        _rewardsProcessed = false;
        Log($"Moving to map coord ({col},{row})");

        _checkpoint = SaveManager.ToJson(RunManager.Instance.ToSave(_runState!.CurrentRoom));

        // Not through MoveToMapCoordAction: the action executor swallows errors.
        RunManager.Instance.EnterMapCoord(coord).GetAwaiter().GetResult();
        WaitForActionExecutor();

        return DetectDecisionPoint();
    }

    private Dictionary<string, object?> DoPlayCard(Player player, Dictionary<string, object?> args)
    {
        var pcs = player.PlayerCombatState;
        if (pcs == null || !CombatManager.Instance.IsInProgress)
            return Error("Not in combat");

        var hand = pcs.Hand.Cards;
        if (!TryPick(args, "card_index", hand, out var card, out var error)) return error!;

        // Cards that do not pick an enemy resolve their own targets inside the engine.
        Creature? target = null;
        if (card.TargetType == TargetType.AnyEnemy && !TryPickEnemy(args, $"Card {card.Id.Entry}", out target, out error))
            return error!;

        // Check if card can be played
        if (!card.CanPlay(out var reason, out var _))
        {
            return Error($"Cannot play card {card.GetType().Name}: {reason}");
        }

        Log($"Playing {card.Id.Entry} targeting {target?.Monster?.Id.Entry ?? "nothing"}");
        var (index, count) = (hand.ToList().IndexOf(card), hand.Count);
        var playsBefore = CombatManager.Instance.History.CardPlaysStarted.Count();

        RunManager.Instance.ActionQueueSet.EnqueueWithoutSynchronizing(new PlayCardAction(card, target));
        WaitForActionExecutor();

        // Check if card play had no effect: hand unchanged and the engine recorded no play.
        // The hand alone is not enough, some cards return to it when played (Particle Wall).
        if (hand.Count == count && hand[index] == card
            && CombatManager.Instance.History.CardPlaysStarted.Count() == playsBefore)
        {
            return Error($"Card could not be played (still in hand after action): {card.GetType().Name} [{card.Id}]");
        }

        return DetectDecisionPoint();
    }

    private static int? IntArg(Dictionary<string, object?> args, string name) =>
        int.TryParse($"{args.GetValueOrDefault(name)}", out var value) ? value : null;

    /// <summary>The item named by an index argument, or false with the error to return.</summary>
    private static bool TryPick<T>(Dictionary<string, object?> args, string name, IReadOnlyList<T> items,
        out T item, out Dictionary<string, object?>? error)
    {
        var index = IntArg(args, name);
        var valid = index >= 0 && index < items.Count;
        item = valid ? items[index!.Value] : default!;
        error = valid ? null : Error(index == null ? $"'{name}' is required" : $"Invalid {name} {index}, {items.Count} available");
        return valid;
    }

    /// <summary>
    /// The enemy named by target_index, or the only one alive. With several enemies the choice is a
    /// real decision, so a missing index is an error instead of silently hitting enemy 0 (#79).
    /// </summary>
    private static bool TryPickEnemy(Dictionary<string, object?> args, string what,
        out Creature? target, out Dictionary<string, object?>? error)
    {
        var alive = CombatManager.Instance.DebugOnlyGetState()?.Enemies.Where(e => e.IsAlive).ToList() ?? new();
        if (IntArg(args, "target_index") is { } index)
        {
            target = alive.ElementAtOrDefault(index);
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
        _runState?.Players[0].PlayerCombatState?.Phase == PlayerTurnPhase.Play;

    /// <summary>
    /// Run the engine until <paramref name="ready"/>, or until the fight is over or an effect needs the player.
    /// False means that the turn is stalled.
    /// </summary>
    private bool WaitForTurn(Func<bool> ready, int timeout = 5000)
    {
        var deadline = Environment.TickCount64 + timeout;
        while (true)
        {
            _syncCtx.Pump();
            // A fight that has not started yet is not over.
            var over = CombatManager.Instance is { IsInProgress: false, IsStarting: false };
            if (over || _runState!.Players[0].Creature.IsDead || HasPendingSelection || ready())
                return true;
            if (Environment.TickCount64 >= deadline) return false;
            Thread.Sleep(1);
        }
    }

    private Dictionary<string, object?> DoEndTurn(Player player)
    {
        if (!CombatManager.Instance.IsInProgress)
            return Error("Not in combat");

        // Submit exactly once. Cancelling and resubmitting can leave queued EndTurn
        // actions that skip an extra turn when the original continuation eventually resumes.
        var combat = player.PlayerCombatState!;
        var turn = combat.TurnNumber;
        PlayerCmd.EndTurn(player, canBackOut: false);

        // A stalled phase transition is an engine error, not evidence of player death.
        return WaitForTurn(() => combat.TurnNumber != turn && IsPlayPhase())
            ? DetectDecisionPoint()
            : CombatTurnTimeoutState(player);
    }

    private Dictionary<string, object?> DoSelectCardReward(Dictionary<string, object?> args)
    {
        if (!_cardSelector.HasPendingReward)
            return Error("No pending card reward");
        var cards = _cardSelector.RewardCards;
        return TryPick(args, "card_index", cards, out var card, out var error)
            ? ResolveCardReward(cards.ToList().IndexOf(card))
            : error!;
    }

    private Dictionary<string, object?> DoSkipCardReward() => ChooseAlternative("Skip", "This card reward cannot be skipped");

    /// <summary>Take a relic-granted alternative: REROLL (Driftwood) or SACRIFICE (Pael's Wing).</summary>
    private Dictionary<string, object?> DoCardRewardAlternative(Dictionary<string, object?> args)
    {
        var id = args.GetValueOrDefault("id")?.ToString();
        return ChooseAlternative(id, $"Card reward alternative '{id}' is not available");
    }

    private Dictionary<string, object?> ChooseAlternative(string? id, string unavailable)
    {
        if (!_cardSelector.HasPendingReward)
            return Error("No pending card reward");
        var index = _cardSelector.RewardAlternatives.ToList().FindIndex(a => a.OptionId == id);
        return index < 0 ? Error(unavailable) : ResolveCardReward(_cardSelector.RewardCards.Count + index);
    }

    private Dictionary<string, object?> ResolveCardReward(int index)
    {
        _cardSelector.ResolveReward(index);
        return DetectDecisionPoint();
    }

    /// <summary>Uncover cells of the Crystal Sphere with a big (3x3) or small (1x1) divination.</summary>
    private Dictionary<string, object?> DoDivine(Dictionary<string, object?> args)
    {
        if (_pendingMinigame is not { } game)
            return Error("No Crystal Sphere minigame in progress");
        if (IntArg(args, "x") is not { } x || IntArg(args, "y") is not { } y)
            return Error("divine requires 'x' and 'y'");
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

    private Dictionary<string, object?> CrystalSphereState(CrystalSphereMinigame game)
    {
        // Only uncovered cells are described, exactly what the player sees on the board.
        var grid = Enumerable.Range(0, game.GridSize.Y).Select(y =>
            Enumerable.Range(0, game.GridSize.X).Select(x =>
            {
                var cell = game.cells[x, y];
                return cell.IsHidden ? "hidden" : cell.Item == null ? "empty" : CrystalSphereItemName(cell.Item);
            }).ToList()).ToList();

        return Decision("crystal_sphere", new() { ["divinations_left"] = game.DivinationCount, ["grid"] = grid });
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

    private Dictionary<string, object?> DoRemoveCard()
    {
        if (_runState?.CurrentRoom is not MerchantRoom)
            return Error("Not in a shop");
        var removal = RunManager.Instance.MerchantSynchronizer.GetLocalInventory().CardRemovalEntry;
        return removal == null ? Error("No card removal available") : Purchase(removal);
    }

    private Dictionary<string, object?> DoBuy(Dictionary<string, object?> args, string indexKey,
        Func<MerchantInventory, IEnumerable<MerchantEntry>> select)
    {
        if (_runState?.CurrentRoom is not MerchantRoom)
            return Error("Not in a shop");
        var entries = select(RunManager.Instance.MerchantSynchronizer.GetLocalInventory()).ToList();
        return TryPick(args, indexKey, entries, out var entry, out var error) ? Purchase(entry) : error!;
    }

    private Dictionary<string, object?> Purchase(MerchantEntry entry)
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

    private Dictionary<string, object?> DoSelectBundle(Dictionary<string, object?> args)
    {
        if (_pendingBundles == null)
            return Error("No pending bundle selection");
        if (!TryPick(args, "bundle_index", _pendingBundles, out var bundle, out var error)) return error!;
        var tcs = _pendingBundleTcs;
        _pendingBundles = null;
        _pendingBundleTcs = null;

        tcs!.SetResult(bundle);

        WaitForActionExecutor();
        return DetectDecisionPoint();
    }

    private Dictionary<string, object?> DoSelectCards(Dictionary<string, object?> args)
    {
        if (!_cardSelector.HasPending)
            return Error("No pending card selection");
        var options = _cardSelector.PendingOptions!;
        var indices = new List<int>();
        foreach (var part in $"{args.GetValueOrDefault("indices")}".Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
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

        _cardSelector.ResolvePending(indices.Select(i => options[i]).ToList());
        WaitForActionExecutor();

        return DetectDecisionPoint();
    }

    private Dictionary<string, object?> DoSkipSelect()
    {
        if (!_cardSelector.HasPending)
            return Error("No pending card selection");
        if (!_cardSelector.PendingCanSkip)
            return Error("This card selection cannot be skipped");
        _cardSelector.ResolvePending([]);
        WaitForActionExecutor();
        return DetectDecisionPoint();
    }

    private Dictionary<string, object?> DoUsePotion(Player player, Dictionary<string, object?> args)
    {
        if (!TryPick(args, "potion_index", player.Potions.ToList(), out var potion, out var error)) return error!;

        // The engine leaves this check to its UI. An effect without its combat fails and blocks later fights.
        if (!CanUse(potion)) return Error($"Potion {potion.Id.Entry} cannot be used now");

        // Self-targeting potions ignore any target_index the caller provides.
        Creature? target = null;
        if (potion.TargetType is TargetType.Self or TargetType.TargetedNoCreature)
            target = player.Creature;
        else if (potion.TargetType == TargetType.AnyEnemy && !TryPickEnemy(args, $"Potion {potion.Id.Entry}", out target, out error))
            return error!;

        Log($"Using {potion.Id.Entry} targeting {target?.Monster?.Id.Entry ?? "nothing"}");
        RunManager.Instance.ActionQueueSet.EnqueueWithoutSynchronizing(
            new UsePotionAction(potion, target, CombatManager.Instance.IsInProgress));
        WaitForActionExecutor();

        // The engine takes the potion off the belt before its effect starts, so a potion that
        // is still there was refused. Keep it and say so.
        if (player.Potions.Contains(potion))
            return Error($"Potion {potion.Id.Entry} could not be used; it was not consumed");
        RetryPotionReward();
        return DetectDecisionPoint();
    }

    /// <summary>In some fights every enemy is down for a moment before it comes back (Test Subject).</summary>
    private static bool HasTarget(TargetType type) => type != TargetType.AnyEnemy
        || CombatManager.Instance.DebugOnlyGetState()?.Enemies.Any(enemy => enemy.IsAlive) != false;

    /// <summary>The rule of the game's potion popup.</summary>
    private static bool CanUse(PotionModel potion) => potion.PassesCustomUsabilityCheck && HasTarget(potion.TargetType)
        && (potion.Usage == PotionUsage.AnyTime || potion.Usage == PotionUsage.CombatOnly && CombatManager.Instance.IsInProgress);

    private Dictionary<string, object?> DoDiscardPotion(Player player, Dictionary<string, object?> args)
    {
        if (!TryPick(args, "potion_index", player.Potions.ToList(), out var potion, out var error)) return error!;

        PotionCmd.Discard(potion).GetAwaiter().GetResult();
        _syncCtx.Pump();
        RetryPotionReward();
        return DetectDecisionPoint();
    }

    /// <summary>
    /// Whether the player takes the reward. Relics can be declined. A potion needs a free slot: with a full
    /// belt, wait until the player makes room or skips it. Card rewards have their own prompt.
    /// </summary>
    private async Task<bool> WantsReward(Reward reward)
    {
        if (reward is RelicReward relic) return await WantsRelic(relic.Relic!);
        if (reward is not PotionReward potion) return true;
        while (!potion.Player.HasOpenPotionSlots)
        {
            var tcs = _pendingRewardTcs = new TaskCompletionSource<bool>();
            _pendingPotion = potion.Potion;
            if (!await tcs.Task) return false;
        }
        return true;
    }

    private Task<bool> WantsRelic(RelicModel relic)
    {
        var tcs = _pendingRewardTcs = new TaskCompletionSource<bool>();
        _pendingRelic = relic;
        return tcs.Task;
    }

    private void RetryPotionReward() => AnswerReward(true);

    private void AnswerReward(bool take)
    {
        var tcs = _pendingRewardTcs;
        _pendingPotion = null;
        _pendingRelic = null;
        _pendingRewardTcs = null;
        tcs?.SetResult(take);
    }

    private Dictionary<string, object?> DoAnswerReward(AbstractModel? pending, bool take)
    {
        if (pending == null)
            return Error("There is no such reward to take or skip");
        AnswerReward(take);
        return DetectDecisionPoint();
    }

    private Dictionary<string, object?> DoChooseOption(Dictionary<string, object?> args)
    {
        // DetectDecisionPoint waits for completion or the next prompt; the task stays tracked across
        // select_cards / rewards / bundles.
        if (_runState!.CurrentRoom is RestSiteRoom restSite)
        {
            if (!TryPick(args, "option_index", restSite.Options, out var option, out var error)) return error!;
            if (!option.IsEnabled) return Error($"Rest site option {option.OptionId} is disabled");
            var index = restSite.Options.ToList().IndexOf(option);
            _pendingRoomTask = Task.Run(async () =>
            {
                if (await RunManager.Instance.RestSiteSynchronizer.ChooseLocalOption(index))
                    _usedRestSite = restSite;
            });
        }
        else if (_runState.CurrentRoom is EventRoom)
        {
            var options = RunManager.Instance.EventSynchronizer.GetLocalEvent().CurrentOptions;
            if (!TryPick(args, "option_index", options, out var option, out var error)) return error!;
            if (option.IsLocked) return Error($"Event option {option.TextKey} is locked");
            // Do not finish the event by hand: some options stay on the same page (Slippery Bridge Hold On, #59).
            _pendingRoomTask = Task.Run(option.Chosen);
        }
        else
            return Error("There are no options to choose here");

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
                return LeaveRoom();
            case RestSiteRoom:
                return Error("Choose a rest site option first");
            case EventRoom:
                return Error("An event is left through its own options");
            default:
                return Error("There is no room to leave");
        }
    }
}
