using System.Reflection;
using System.Reflection.Emit;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;
using MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Models.Monsters;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Audio.Debug;
using MegaCrit.Sts2.Core.Nodes.Audio;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.TestSupport;
using HarmonyLib;
using MegaCrit.Sts2.Core.Multiplayer.Serialization;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Unlocks;

namespace Sts2Headless;

/// <summary>One-time engine start-up and the Harmony patches that replace the missing UI.</summary>
public partial class RunSimulator
{
    private static void EnsureModelDbInitialized()
    {
        if (_modelDbInitialized) return;
        _modelDbInitialized = true;

        TestMode.IsOn = true;

        // The current engine requires mod discovery and assembly metadata even
        // for unmodded runs. TestMode skips filesystem/workshop mod loading.
        MegaCrit.Sts2.Core.Modding.ModManager.Initialize(
            new MegaCrit.Sts2.Core.Modding.ModManagerFileIo(), null, null).GetAwaiter().GetResult();
        MegaCrit.Sts2.Core.Modding.AssemblyInfo.Init();

        // Install inline sync context on main thread
        SynchronizationContext.SetSynchronizationContext(_syncCtx);

        // Initialize PlatformServices before anything touches PlatformUtil
        try
        {
            // Try to access PlatformUtil to trigger its static init
            // If it fails, it won't be available but most code checks SteamInitializer.Initialized
            var _ = MegaCrit.Sts2.Core.Platform.PlatformUtil.PrimaryPlatform;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[WARN] PlatformUtil init: {ex.Message}");
        }

        // Initialize SaveManager with a dummy profile for save/load support
        try { SaveManager.Instance.InitProfileId(0); }
        catch (Exception ex) { Console.Error.WriteLine($"[WARN] SaveManager.InitProfileId: {ex.Message}"); }

        // Initialize PrefsSave (FastMode etc.). build 23372702 reads PrefsSave.FastMode
        // from many gameplay paths (e.g. Slice.OnPlay anim delay); without this the
        // PrefsSave getter returns null and those paths NRE.
        try { SaveManager.Instance.InitPrefsDataForTest(); }
        catch (Exception ex) { Console.Error.WriteLine($"[WARN] SaveManager.InitPrefsDataForTest: {ex.Message}"); }

        // Install the Task.Yield patch but keep SuppressYield=false by default.
        // SuppressYield is toggled to true only during EndTurn to prevent boss fight deadlocks.
        PatchTaskYield();

        // Initialize localization system (needed for events, cards, etc.)
        InitLocManager();
        ApplyUiPatches();

        var subtypes = MegaCrit.Sts2.Core.Models.AbstractModelSubtypes.All;
        int registered = 0, failed = 0;
        for (int i = 0; i < subtypes.Count; i++)
        {
            try
            {
                ModelDb.Inject(subtypes[i]);
                registered++;
            }
            catch (Exception ex)
            {
                failed++;
                // Only log first few failures to reduce noise
                if (failed <= 5)
                    Console.Error.WriteLine($"[WARN] Failed to register {subtypes[i].Name}: {ex.GetType().Name}: {ex.Message}");
            }
        }
        Console.Error.WriteLine($"[INFO] ModelDb: {registered} registered, {failed} failed out of {subtypes.Count}");

        // Progress now resolves character models, so register ModelDb first.
        SaveManager.Instance.InitProgressData();

        // The built-in test reward selector assumes every reward is taken.
        // Mirror leaving the reward screen after our explicit take/skip prompts
        // so skipped cards finish the set and its event continuation can resume.
        RewardsSet.testSelector = async set =>
        {
            var synchronizer = RunManager.Instance.RewardsSetSynchronizer;
            foreach (var reward in set.Rewards.ToList())
                if (await Sim!.CanTakeReward(reward))
                    await synchronizer.SelectLocalReward(reward);
            if (!synchronizer.IsRewardsSetCompleted(set))
                synchronizer.SkipLocalRewardsSet();
        };

        // Initialize net ID serialization cache (needed for combat actions)
        try
        {
            ModelIdSerializationCache.Init();
            Console.Error.WriteLine("[INFO] ModelIdSerializationCache initialized");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[WARN] ModelIdSerializationCache.Init: {ex.Message}");
        }
    }

    private Player? CreatePlayer(string characterName)
    {
        return characterName.ToLowerInvariant() switch
        {
            "fool" => Player.CreateForNewRun<Fool>(UnlockState.all, 1uL),
            "ironclad" => Player.CreateForNewRun<Ironclad>(UnlockState.all, 1uL),
            "silent" => Player.CreateForNewRun<Silent>(UnlockState.all, 1uL),
            "defect" => Player.CreateForNewRun<Defect>(UnlockState.all, 1uL),
            "regent" => Player.CreateForNewRun<Regent>(UnlockState.all, 1uL),
            "necrobinder" => Player.CreateForNewRun<Necrobinder>(UnlockState.all, 1uL),
            _ => null
        };
    }

    private static void PatchTaskYield()
    {
        // `await Task.Yield()` then runs its continuation inline while SuppressYield is set.
        var isCompleted = AccessTools.PropertyGetter(
            typeof(System.Runtime.CompilerServices.YieldAwaitable.YieldAwaiter), "IsCompleted");
        new Harmony("sts2headless.yieldpatch").Patch(isCompleted,
            new HarmonyMethod(typeof(YieldPatches), nameof(YieldPatches.IsCompletedPrefix)));
    }

    internal static class YieldPatches
    {
        // Only suppress Task.Yield() when this flag is set (during end_turn processing)
        public static volatile bool SuppressYield;

        public static bool IsCompletedPrefix(ref bool __result)
        {
            if (SuppressYield)
            {
                __result = true;
                return false;
            }
            return true; // Let normal Yield behavior run
        }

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

        foreach (var method in AccessTools.GetDeclaredMethods(typeof(CardSelectCmd))
                     .Where(m => m.Name.StartsWith("From") && m.Name != "FromChooseABundleScreen"))
            harmony.Patch(method, new HarmonyMethod(typeof(UiPatches), nameof(UiPatches.SelectionPrefix)));

        // These two UI entry points have no headless hook of their own.
        harmony.Patch(typeof(CardSelectCmd).GetMethod("FromChooseABundleScreen"),
            new HarmonyMethod(typeof(UiPatches), nameof(UiPatches.BundleScreenPrefix)));
        harmony.Patch(typeof(NCrystalSphereScreen).GetMethod("ShowScreen"),
            new HarmonyMethod(typeof(UiPatches), nameof(UiPatches.CrystalSpherePrefix)));
    }

    /// <summary>The running simulator, for engine callbacks and patches, which are static.</summary>
    private static RunSimulator? Sim;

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

            // Store pending bundles for the main loop to present
            Sim!._pendingBundles = bundles;
            Sim._pendingBundleTcs = new TaskCompletionSource<IEnumerable<CardModel>>();
            __result = Sim._pendingBundleTcs.Task;
            return false;
        }

    }
}
