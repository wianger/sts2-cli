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
            // Publish it last: the main thread may answer, and clear the field, right away.
            var tcs = new TaskCompletionSource<IEnumerable<CardModel>>();
            _pendingTcs = tcs;
            return tcs.Task;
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

        // The card reward screen: the cards still on offer, and extra choices such as Skip or REROLL.
        // The engine keeps the list of cards up to date.
        public IReadOnlyList<CardCreationResult> RewardCards { get; private set; } = [];
        public IReadOnlyList<CardRewardAlternative> RewardAlternatives { get; private set; } = [];
        private TaskCompletionSource<int?>? _rewardTcs;

        public bool HasPendingReward => _rewardTcs != null;

        public void ShowReward(IReadOnlyList<CardCreationResult> cards, IReadOnlyList<CardRewardAlternative> alternatives)
        {
            RewardCards = cards;
            RewardAlternatives = alternatives;
        }

        /// <summary>The index of the chosen card; alternatives are counted after the cards.</summary>
        public Task<int?> WaitForReward()
        {
            if (RewardCards.Count == 0) return Task.FromResult<int?>(null);
            var tcs = new TaskCompletionSource<int?>();
            _rewardTcs = tcs;
            return tcs.Task;
        }

        public void ResolveReward(int index)
        {
            var tcs = _rewardTcs;
            _rewardTcs = null;
            tcs?.SetResult(index);
        }

        /// <summary>Unused: the engine asks this only without a reward screen, and UiPatches provide one.</summary>
        public CardRewardSelection GetSelectedCardReward(
            IReadOnlyList<CardCreationResult> options, IReadOnlyList<CardRewardAlternative> alternatives) =>
            throw new NotSupportedException();

        /// <summary>
        /// Cancel every prompt of a run that is being torn down. The next fight waits for the turn loop of the
        /// last one, which would hang if one of its effects still waited for an answer.
        /// </summary>
        public void Abandon()
        {
            var (selection, reward) = (_pendingTcs, _rewardTcs);
            PendingOptions = null;
            _pendingTcs = null;
            _rewardTcs = null;
            selection?.TrySetCanceled();
            reward?.TrySetCanceled();
        }
    }
}
