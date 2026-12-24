using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;
using MegaCrit.Sts2.Core.Entities.Ascension;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Random;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Test;
using MegaCrit.Sts2.Core.Unlocks;
using HarmonyLib;

namespace Sts2Headless;

/// <summary>
/// Full run simulator — manages the game lifecycle from character selection
/// through map navigation, combat, events, rest sites, shops, and act transitions.
/// Drives the engine forward until it hits a "decision point" requiring external input.
/// </summary>
public partial class RunSimulator
{
    private RunState? _runState;
    private static IDisposable? _selectorScope;
    private static bool _modelDbInitialized;
    private static readonly InlineSynchronizationContext _syncCtx = new();
    // Event, rest-site and shop choices run outside ActionExecutor and may pause for external
    // selections. Keep their task until the whole continuation finishes, not just the first prompt.
    private Task? _pendingRoomTask;
    private bool _combatTurnTimedOut;

    // Set once the current combat's rewards have been offered
    private bool _rewardsProcessed;
    private int _goldBeforeCombat;
    private readonly HeadlessCardSelector _cardSelector = new();
    // Pending bundle selection (Scroll Boxes: pick 1 of N packs)
    private IReadOnlyList<IReadOnlyList<CardModel>>? _pendingBundles;
    private TaskCompletionSource<IEnumerable<CardModel>>? _pendingBundleTcs;

    // A relic to take or skip, or a potion waiting for a free slot. The result is false if it is skipped.
    private RelicModel? _pendingRelic;
    private PotionModel? _pendingPotion;
    private TaskCompletionSource<bool>? _pendingRewardTcs;

    private RestSiteRoom? _usedRestSite;
    private TreasureRoom? _openedChest;

    // Save of the run as it was before the current room; saving inside a room writes this one.
    private string? _checkpoint;

    // Crystal Sphere minigame waiting for the player's next divination
    private CrystalSphereMinigame? _pendingMinigame;

    public Dictionary<string, object?> StartRun(string character, int ascension = 0, string? seed = null, string lang = "en")
    {
        try
        {
            if (ascension is < 0 or > AscensionManager.maxAscensionAllowed)
                return Error($"Ascension must be between 0 and {AscensionManager.maxAscensionAllowed}");
            EnsureModelDbInitialized();
            var model = ModelDb.AllCharacters.FirstOrDefault(c => c.Id.Entry.Equals(character, StringComparison.OrdinalIgnoreCase));
            if (model == null)
                return Error($"Unknown character: {character}");
            SetLanguage(lang);
            // One process can play any number of runs: tear down the previous one first.
            CleanUp();

            // The same steps as in the game's lobby and NGame.StartRun.
            seed = seed == null ? SeedHelper.GetRandomSeed() : SeedHelper.CanonicalizeSeed(seed);
            Log($"Starting a run with seed {seed}");
            var acts = ActModel.GetRandomList(
                new Rng(StringHelper.GetDeterministicHashCode(seed), "act_selection"), UnlockState.all, isMultiplayer: false);
            _runState = RunState.CreateForNewRun([Player.CreateForNewRun(model, UnlockState.all, NetSingleplayerGameService.defaultNetId)],
                acts.Select(act => act.ToMutable()).ToList(), [], GameMode.Standard, isCustom: false, ascension, seed);
            RunManager.Instance.SetUpNewSingleplayer(_runState, shouldSave: false);
            AttachToRun();
            RunManager.Instance.FinalizeStartingRelics().GetAwaiter().GetResult();
            RunManager.Instance.Launch();
            RunManager.Instance.EnterAct(0, doTransition: false).GetAwaiter().GetResult();

            // The first decision is Neow's, before any room has been visited.
            _checkpoint = SaveBeforeRoom();
            return DetectDecisionPoint();
        }
        catch (Exception ex)
        {
            return ErrorWithTrace("StartRun failed", ex);
        }
    }

    /// <summary>Hook this simulator into the engine. Safe to call once per run.</summary>
    private void AttachToRun()
    {
        _selectorScope?.Dispose();
        _selectorScope = MegaCrit.Sts2.Core.CardSelection.CardSelectorStack.SetTestSelector(_cardSelector);
        Sim = this;
    }

    /// <summary>Report the current decision without acting, e.g. after an error response.</summary>
    public Dictionary<string, object?> GetState()
    {
        try { return DetectDecisionPoint(); }
        catch (Exception ex) { return ErrorWithTrace("get_state failed", ex); }
    }

    public Dictionary<string, object?> ExecuteAction(string action, Dictionary<string, object?> args)
    {
        try
        {
            if (_runState == null)
                return Error("No run in progress");

            var player = _runState.Players[0];

            if (_combatTurnTimedOut)
            {
                if (!WaitForTurn(IsPlayPhase, timeout: 0))
                    return CombatTurnTimeoutState(player);

                // Surface recovery before accepting another action. In particular, a
                // retried end_turn must not end the newly resumed turn a second time.
                _combatTurnTimedOut = false;
                return DetectDecisionPoint();
            }

            // An unresolved prompt must be answered before anything else can happen. Surface it
            // unchanged instead of letting a stale action mutate the run underneath it (#61).
            if (HasPendingSelection && !AnswersPrompt(action))
                return Error($"'{action}' is not possible while the '{DetectDecisionPoint()["decision"]}' decision is open");

            return action switch
            {
                "select_map_node" => DoMapSelect(args),
                "play_card" => DoPlayCard(player, args),
                "end_turn" => DoEndTurn(player),
                "choose_option" => DoChooseOption(args),
                "select_card_reward" => DoSelectCardReward(args),
                "card_reward_alternative" => DoCardRewardAlternative(args),
                "skip_card_reward" => DoSkipCardReward(),
                "divine" => DoDivine(args),
                "buy_card" => DoBuy(args, "card_index", shop => shop.CharacterCardEntries.Concat(shop.ColorlessCardEntries)),
                "buy_relic" => DoBuy(args, "relic_index", shop => shop.RelicEntries),
                "buy_potion" => DoBuy(args, "potion_index", shop => shop.PotionEntries),
                "remove_card" => DoRemoveCard(),
                "select_bundle" => DoSelectBundle(args),
                "select_cards" => DoSelectCards(args),
                "skip_select" => DoSkipSelect(),
                "use_potion" => DoUsePotion(player, args),
                "discard_potion" => DoDiscardPotion(player, args),
                "skip_potion_reward" => DoAnswerReward(_pendingPotion, false),
                "take_relic_reward" => DoAnswerReward(_pendingRelic, true),
                "skip_relic_reward" => DoAnswerReward(_pendingRelic, false),
                "leave_room" => DoLeaveRoom(),
                _ => Error($"Unknown action: {action}"),
            };
        }
        catch (Exception ex)
        {
            return ErrorWithTrace($"Action '{action}' failed", ex);
        }
    }

    private bool HasPendingSelection => _cardSelector.HasPending || _cardSelector.HasPendingReward ||
        _pendingMinigame != null || _pendingPotion != null || _pendingRelic != null || _pendingBundles != null;

    private bool AnswersPrompt(string action) => action switch
    {
        "select_cards" or "skip_select" => _cardSelector.HasPending,
        "select_card_reward" or "skip_card_reward" or "card_reward_alternative" => _cardSelector.HasPendingReward,
        "select_bundle" => _pendingBundles != null,
        "divine" => _pendingMinigame != null,
        "skip_potion_reward" or "discard_potion" or "use_potion" => _pendingPotion != null,
        "take_relic_reward" or "skip_relic_reward" => _pendingRelic != null,
        _ => false,
    };

    private Dictionary<string, object?> CombatTurnTimeoutState(Player player)
    {
        _combatTurnTimedOut = true;
        var combat = CombatManager.Instance.DebugOnlyGetState();
        var response = Error("Combat turn timed out before reaching the next decision. " +
            "The run has not been marked as a defeat; see stderr for engine diagnostics.");
        response["error_code"] = "combat_turn_timeout";
        response["context"] = RunContext();
        response["player"] = PlayerSummary(player);
        response["round"] = combat?.RoundNumber;
        response["player_phase"] = player.PlayerCombatState?.Phase.ToString();
        response["combat_in_progress"] = CombatManager.Instance.IsInProgress;
        response["action_executor_running"] = RunManager.Instance.ActionExecutor.IsRunning;
        Log($"Combat turn timeout: hp={player.Creature.CurrentHp}, round={combat?.RoundNumber}, " +
            $"phase={player.PlayerCombatState?.Phase}, in_progress={CombatManager.Instance.IsInProgress}");
        return response;
    }

    private void WaitForRoomTask()
    {
        var task = _pendingRoomTask;
        if (task == null) return;

        var deadline = Environment.TickCount64 + 15000; // generous: a loaded machine is not a stall
        while (!task.IsCompleted)
        {
            _syncCtx.Pump();
            if (task.IsCompleted) break;
            if (HasPendingSelection)
                return;
            if (Environment.TickCount64 >= deadline)
                throw new TimeoutException("Room choice did not finish or reach a selection within 15 seconds");
            Thread.Sleep(1);
        }

        _pendingRoomTask = null;
        // Surface failed continuations instead of silently re-exporting old options.
        task.GetAwaiter().GetResult();
        _syncCtx.Pump();
    }

    /// <summary>Run the engine until its action queue is idle or a prompt needs the player.</summary>
    private void WaitForActionExecutor()
    {
        SynchronizationContext.SetSynchronizationContext(_syncCtx);
        var executor = RunManager.Instance.ActionExecutor;
        var deadline = Environment.TickCount64 + 15000;
        while (true)
        {
            _syncCtx.Pump();
            // The executor stays busy while an effect waits for a selection (e.g. Attack Potion).
            if (!executor.IsRunning || HasPendingSelection) return;
            if (Environment.TickCount64 >= deadline)
                throw new TimeoutException("The engine did not finish the current action within 15 seconds");
            Thread.Sleep(1);
        }
    }

    private static void Log(string message)
    {
        Console.Error.WriteLine($"[SIM] {message}");
    }

    internal static Dictionary<string, object?> Error(string message) =>
        new() { ["type"] = "error", ["message"] = message };

    internal static Dictionary<string, object?> ErrorWithTrace(string context, Exception ex)
    {
        var inner = ex;
        while (inner.InnerException != null) inner = inner.InnerException;
        return new Dictionary<string, object?>
        {
            ["type"] = "error",
            ["message"] = $"{context}: {inner.GetType().Name}: {inner.Message}",
            ["stack_trace"] = inner.StackTrace,
        };
    }

    public void CleanUp()
    {
        try
        {
            if (RunManager.Instance.IsInProgress)
                RunManager.Instance.CleanUp(graceful: true);
        }
        catch (Exception ex)
        {
            Log($"CleanUp exception: {ex.Message}");
        }

        // The engine's stand-in for the file system records every write with its content, for its own tests.
        if (_modelDbInitialized)
            (Traverse.Create(SaveManager.Instance).Field("_saveStore").GetValue() as MockGodotFileIo)?.Calls.Clear();

        Snapshot.DropAll();
        _runState = null;
        _combatTurnTimedOut = false;
        _pendingRoomTask = null;
        _rewardsProcessed = false;
        _pendingBundles = null;
        _pendingBundleTcs = null;
        _pendingMinigame = null;
        _pendingPotion = null;
        _pendingRelic = null;
        _pendingRewardTcs = null;
        _checkpoint = null;
        _cardSelector.Abandon();
    }
}
