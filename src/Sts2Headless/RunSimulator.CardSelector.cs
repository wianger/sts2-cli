using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.TestSupport;

namespace Sts2Headless;

/// <summary>Bridges engine card prompts to the protocol.</summary>
public partial class RunSimulator
{
    /// <summary>
    /// Card selector that creates a pending selection decision point.
    /// When the game needs the player to choose cards (upgrade, remove, transform, bundle pick),
    /// this stores the options and waits for the main loop to provide the answer.
    /// </summary>
    internal class HeadlessCardSelector : MegaCrit.Sts2.Core.TestSupport.ICardSelector
    {
        // Pending card selection — set by game engine, read by main loop
        public List<CardModel>? PendingOptions { get; private set; }
        public int PendingMinSelect { get; private set; }
        public int PendingMaxSelect { get; private set; }
        public string? PendingPrompt { get; private set; }
        public bool PendingCanSkip { get; private set; }
        /// <summary>Preferences of the selection about to open; set by UiPatches.SelectionPrefix.</summary>
        public CardSelectorPrefs? NextPrefs { get; set; }
        private TaskCompletionSource<IEnumerable<CardModel>>? _pendingTcs;

        public bool HasPending => _pendingTcs != null && !_pendingTcs.Task.IsCompleted;

        public Task<IEnumerable<CardModel>> GetSelectedCards(
            IEnumerable<CardModel> options, int minSelect, int maxSelect)
        {
            var optList = options.ToList();
            if (optList.Count == 0)
                return Task.FromResult<IEnumerable<CardModel>>(Array.Empty<CardModel>());

            // If only one option and minSelect requires it, auto-select
            if (optList.Count == 1 && minSelect >= 1)
                return Task.FromResult<IEnumerable<CardModel>>(optList);

            // Store pending selection and wait
            PendingOptions = optList;
            PendingMinSelect = Math.Min(minSelect, optList.Count);
            PendingMaxSelect = maxSelect;
            PendingPrompt = NextPrefs is { } prefs ? Text(prefs.Prompt) : null;
            PendingCanSkip = minSelect == 0 || NextPrefs is { Cancelable: true };
            _pendingTcs = new TaskCompletionSource<IEnumerable<CardModel>>();

            Console.Error.WriteLine($"[SIM] Card selection pending: {optList.Count} options, select {minSelect}-{maxSelect}");

            // Return the task — the main loop will complete it
            return _pendingTcs.Task;
        }

        public void ResolvePending(IEnumerable<CardModel> selected)
        {
            var tcs = _pendingTcs;
            PendingOptions = null;
            _pendingTcs = null;
            // Completing the task can immediately open another selection. Clear the
            // old prompt first so we cannot erase that new prompt on return.
            tcs?.TrySetResult(selected);
        }

        // Pending card reward: GetSelectedCardReward blocks the engine task until it is resolved.
        public List<CardCreationResult>? PendingRewardCards { get; private set; }
        /// <summary>Extra choices granted by relics. Skip is reported separately.</summary>
        public IReadOnlyList<CardRewardAlternative> PendingAlternatives { get; private set; } = Array.Empty<CardRewardAlternative>();
        public CardRewardAlternative? PendingSkip { get; private set; }
        private ManualResetEventSlim? _rewardWait;
        private CardRewardSelection _rewardChoice;
        private IReadOnlyList<CardRewardAlternative>? _rerolled;

        public bool HasPendingReward => PendingRewardCards != null && _rewardWait is { IsSet: false };

        public CardRewardSelection GetSelectedCardReward(
            IReadOnlyList<CardCreationResult> options, IReadOnlyList<CardRewardAlternative> alternatives)
        {
            if (options.Count == 0) return default;  // Skip

            // One reward keeps passing the same list, so a used reroll would still be offered.
            // The game's reward screen drops it by regenerating the list; do the same here.
            var rerollUsed = ReferenceEquals(alternatives, _rerolled);
            PendingSkip = alternatives.FirstOrDefault(a => a.OptionId == "Skip");
            PendingAlternatives = alternatives
                .Where(a => a != PendingSkip && !(rerollUsed && a.OptionId == "REROLL")).ToList();
            var wait = new ManualResetEventSlim(false);
            _rewardWait = wait;
            PendingRewardCards = options.ToList();

            wait.Wait(); // However long the player takes; Abandon() releases it when the run ends.
            if (wait != _rewardWait)
                throw new OperationCanceledException("Run ended while a card reward was pending");

            PendingRewardCards = null;
            _rewardWait = null;
            if (_rewardChoice.alternative?.OptionId == "REROLL") _rerolled = alternatives;
            return _rewardChoice;
        }

        public void ResolveReward(CardRewardSelection choice)
        {
            _rewardChoice = choice;
            _rewardWait?.Set();
        }

        /// <summary>Drop every prompt of a run that is being torn down.</summary>
        public void Abandon()
        {
            PendingOptions = null;
            _pendingTcs = null;
            PendingRewardCards = null;
            var wait = _rewardWait;
            _rewardWait = null;
            wait?.Set();
        }
    }
}
