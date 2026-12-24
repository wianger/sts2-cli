using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;
using MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Models.Relics;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Audio.Debug;
using MegaCrit.Sts2.Core.Nodes.Audio;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.TestSupport;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Saves;

namespace Sts2Headless;

/// <summary>One-time engine start-up and the Harmony patches that replace the missing UI.</summary>
public partial class RunSimulator
{
    private static void EnsureModelDbInitialized()
    {
        if (_modelDbInitialized) return;
        _modelDbInitialized = true;

        TestMode.IsOn = true;

        // Required even without mods. TestMode skips the search for them.
        ModManager.Initialize(new ModManagerFileIo(), null, null).GetAwaiter().GetResult();
        AssemblyInfo.Init();

        // Install inline sync context on main thread
        SynchronizationContext.SetSynchronizationContext(_syncCtx);

        SaveManager.Instance.InitProfileId(0);
        SaveManager.Instance.InitPrefsDataForTest(); // gameplay code reads settings such as FastMode

        // Initialize localization system (needed for events, cards, etc.)
        InitLocManager();
        ApplyUiPatches();

        foreach (var type in AbstractModelSubtypes.All)
            ModelDb.Inject(type);

        // Progress now resolves character models, so register ModelDb first.
        SaveManager.Instance.InitProgressData();

        // The built-in test reward selector assumes every reward is taken.
        // Mirror leaving the reward screen after our explicit take/skip prompts
        // so skipped cards finish the set and its event continuation can resume.
        RewardsSet.testSelector = async set =>
        {
            var synchronizer = RunManager.Instance.RewardsSetSynchronizer;
            foreach (var reward in set.Rewards.ToList())
                if (set.DisallowSkipping && reward is RelicReward || await Sim!.WantsReward(reward))
                    await synchronizer.SelectLocalReward(reward);
            if (!synchronizer.IsRewardsSetCompleted(set))
                synchronizer.SkipLocalRewardsSet();
        };

        ModelIdSerializationCache.Init(); // needed for combat actions
    }

    /// <summary>
    /// Deliberately not wrapped in a try block: if a game update moves one of these methods, starting
    /// up should fail with its name instead of breaking some event or boss hours later.
    /// </summary>
    private static void ApplyUiPatches()
    {
        var harmony = new Harmony("sts2headless.ui");

        harmony.Patch(AccessTools.Method(typeof(Trial), "DoubleDown"),
            new HarmonyMethod(typeof(UiPatches), nameof(UiPatches.TrialDoubleDownPrefix)));
        harmony.Patch(AccessTools.Method(typeof(Trial), "AddVfxAnchoredToPortrait"),
            new HarmonyMethod(typeof(UiPatches), nameof(UiPatches.Skip)));

        // Gameplay methods that call UI singletons without checking for test mode. The singletons
        // are null here, so the call would throw and take the rest of the effect down with it.
        var dropUiCalls = new HarmonyMethod(typeof(UiPatches), nameof(UiPatches.DropUiCalls));
        foreach (var (type, name) in new[]
                 {
                     (typeof(Amalgamator), "CombineStrikes"), (typeof(Amalgamator), "CombineDefends"),
                     (typeof(PunchOff), "Nab"), (typeof(JungleMazeAdventure), "DontNeedHelp"),
                     (typeof(JungleMazeAdventure), "SafetyInNumbers"), (typeof(DenseVegetation), "Rest"),
                     (typeof(DenseVegetation), "TrudgeOn"), (typeof(WaterfallOfObviousSecrets), "EnterWaterfall"),
                     (typeof(Trial), "Accept"), (typeof(SoulNexus), "AfterDeath"), (typeof(Crusher), "BeforeDeath"), (typeof(Rocket), "BeforeDeath"),
                 })
        {
            var method = AccessTools.GetDeclaredMethods(type).Single(m => m.Name == name);
            harmony.Patch(AccessTools.AsyncMoveNext(method) ?? method, transpiler: dropUiCalls);
        }

        // The only places where test mode changes the rules: fixed potion prices and fixed rewards.
        foreach (var (type, name) in new[]
                 {
                     (typeof(MerchantPotionEntry), "CalcCost"), (typeof(Cauldron), "GenerateRewards"), (typeof(CallingBell), "GenerateRewards"),
                 })
            harmony.Patch(AccessTools.Method(type, name),
                transpiler: new HarmonyMethod(typeof(UiPatches), nameof(UiPatches.WithoutTestMode)));

        foreach (var method in AccessTools.GetDeclaredMethods(typeof(CardSelectCmd))
                     .Where(m => m.Name.StartsWith("From") && m.Name != "FromChooseABundleScreen"))
            harmony.Patch(method, new HarmonyMethod(typeof(UiPatches), nameof(UiPatches.SelectionPrefix)));

        // These UI entry points have no headless hook of their own.
        harmony.Patch(typeof(CardSelectCmd).GetMethod("FromChooseABundleScreen"),
            new HarmonyMethod(typeof(UiPatches), nameof(UiPatches.BundleScreenPrefix)));
        harmony.Patch(typeof(NCrystalSphereScreen).GetMethod("ShowScreen"),
            new HarmonyMethod(typeof(UiPatches), nameof(UiPatches.CrystalSpherePrefix)));

        // Without a card reward screen the engine would ask its selector, which has to answer at once.
        var replaceScreen = new HarmonyMethod(typeof(UiPatches), nameof(UiPatches.ReplaceRewardScreen));
        harmony.Patch(AccessTools.Method(typeof(CardReward), "Populate"), transpiler: replaceScreen);
        harmony.Patch(AccessTools.AsyncMoveNext(AccessTools.Method(typeof(CardReward), "OnSelect")), transpiler: replaceScreen);
    }

    /// <summary>The running simulator, for engine callbacks and patches, which are static.</summary>
    private static RunSimulator? Sim;

    /// <summary>Takes the place of the game's card reward screen and hands the choice to the main loop.</summary>
    internal static class RewardScreen
    {
        // Only compared with null.
        private static readonly NCardRewardSelectionScreen Shown =
            (NCardRewardSelectionScreen)RuntimeHelpers.GetUninitializedObject(typeof(NCardRewardSelectionScreen));

        public static NCardRewardSelectionScreen ShowScreen(IReadOnlyList<CardCreationResult> cards,
            IReadOnlyList<CardRewardAlternative> alternatives)
        {
            RefreshOptions(Shown, cards, alternatives);
            return Shown;
        }

        public static void RefreshOptions(NCardRewardSelectionScreen _, IReadOnlyList<CardCreationResult> cards,
            IReadOnlyList<CardRewardAlternative> alternatives) => Sim!._cardSelector.ShowReward(cards, alternatives);

        public static Task<int?> OptionSelected(NCardRewardSelectionScreen _) => Sim!._cardSelector.WaitForReward();

        public static NCardHolder? GetCardHolder(NCardRewardSelectionScreen _, CardModel card) => null;
    }

    internal static class UiPatches
    {
        /// <summary>The engine tells its test selector only the counts; keep the prompt and whether it can be cancelled.</summary>
        public static void SelectionPrefix(object[] __args) =>
            Sim!._cardSelector.NextPrefs = __args.OfType<CardSelectorPrefs>().Cast<CardSelectorPrefs?>().FirstOrDefault();

        public static bool Skip() => false;

        /// <summary>Doubling down forfeits the run; the game only asks for confirmation first.</summary>
        public static bool TrialDoubleDownPrefix(ref Task __result)
        {
            RunManager.Instance.Abandon();
            __result = Task.CompletedTask;
            return false;
        }

        private static readonly HashSet<Type> UiSingletons = new()
        {
            typeof(NGame), typeof(NCombatRoom), typeof(NEventRoom), typeof(NEventLayout),
            typeof(NAudioManager), typeof(NDebugAudioManager),
        };

        public static IEnumerable<CodeInstruction> WithoutTestMode(IEnumerable<CodeInstruction> code) => code
            .MethodReplacer(AccessTools.PropertyGetter(typeof(TestMode), nameof(TestMode.IsOn)), AccessTools.Method(typeof(UiPatches), nameof(Skip)))
            .MethodReplacer(AccessTools.PropertyGetter(typeof(TestMode), nameof(TestMode.IsOff)), AccessTools.Method(typeof(UiPatches), nameof(Always)));

        private static bool Always() => true;

        /// <summary>Replace instance calls on UI singletons with popping their arguments.</summary>
        public static IEnumerable<CodeInstruction> DropUiCalls(IEnumerable<CodeInstruction> code)
        {
            foreach (var instruction in code)
            {
                if (instruction.operand is not MethodInfo { IsStatic: false } call || !UiSingletons.Contains(call.DeclaringType!))
                {
                    yield return instruction;
                    continue;
                }
                // The first pop inherits the labels of the call it replaces.
                yield return new CodeInstruction(OpCodes.Pop) { labels = instruction.labels, blocks = instruction.blocks };
                for (var i = 0; i < call.GetParameters().Length; i++)
                    yield return new CodeInstruction(OpCodes.Pop);
                if (call.ReturnType != typeof(void))
                    yield return new CodeInstruction(call.ReturnType.IsValueType ? OpCodes.Ldc_I4_0 : OpCodes.Ldnull);
            }
        }

        /// <summary>Redirect calls on the card reward screen to the method of the same name in RewardScreen.</summary>
        public static IEnumerable<CodeInstruction> ReplaceRewardScreen(IEnumerable<CodeInstruction> code)
        {
            foreach (var instruction in code)
            {
                if (instruction.operand is MethodInfo call && call.DeclaringType == typeof(NCardRewardSelectionScreen))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = AccessTools.Method(typeof(RewardScreen), call.Name)
                        ?? throw new MissingMethodException(nameof(RewardScreen), call.Name);
                }
                yield return instruction;
            }
        }

        /// <summary>Hand the Crystal Sphere board to the main loop instead of opening its screen.</summary>
        public static bool CrystalSpherePrefix(CrystalSphereMinigame grid)
        {
            Sim!._pendingMinigame = grid;
            return false;
        }

        /// <summary>
        /// Intercept bundle selection — store bundles and wait for player to pick a pack index.
        /// </summary>
        public static bool BundleScreenPrefix(
            MegaCrit.Sts2.Core.Entities.Players.Player player,
            IReadOnlyList<IReadOnlyList<CardModel>> bundles,
            ref Task<IEnumerable<CardModel>> __result)
        {
            if (bundles.Count == 0)
            {
                __result = Task.FromResult<IEnumerable<CardModel>>(Array.Empty<CardModel>());
                return false;
            }

            var tcs = new TaskCompletionSource<IEnumerable<CardModel>>();
            __result = tcs.Task;
            Sim!._pendingBundleTcs = tcs;
            Sim._pendingBundles = bundles; // last, because it opens the prompt
            return false;
        }

    }
}
