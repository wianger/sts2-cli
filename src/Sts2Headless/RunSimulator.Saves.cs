using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace Sts2Headless;

/// <summary>Loading and saving runs, and snapshots in memory.</summary>
public partial class RunSimulator
{
    public Dictionary<string, object?> LoadSave(string path, string lang)
    {
        try
        {
            EnsureModelDbInitialized();
            var saveJson = File.ReadAllText(path);

            // Only the current format is supported; do not let the engine migrate older saves.
            var version = (int?)System.Text.Json.Nodes.JsonNode.Parse(saveJson)?["schema_version"];
            var expected = SaveManager.Instance.GetLatestSchemaVersion<SerializableRun>();
            if (version != expected)
                return Error($"Save schema mismatch: expected v{expected}, got v{version?.ToString() ?? "?"}");

            var readResult = SaveManager.FromJson<SerializableRun>(saveJson);
            if (!readResult.Success || readResult.SaveData == null)
                return Error($"Failed to parse save file: {readResult.Status} {readResult.ErrorMessage}");

            var save = readResult.SaveData;
            var loaded = RunState.FromSerializable(save);
            SetLanguage(lang); // may reject the language, so before anything changes
            CleanUp();
            _runState = loaded;
            RunManager.Instance.SetUpSavedSingleplayer(_runState, save).GetAwaiter().GetResult();
            AttachToRun();
            RunManager.Instance.Launch();

            // Not EnterAct: that starts the act over and resets the path and the odds of unknown rooms.
            RunManager.Instance.GenerateMap().GetAwaiter().GetResult();
            _runState.ActFloor = save.VisitedMapCoords.Count;
            if (save.VisitedMapCoords.Count == 0 && save.CurrentActIndex == 0) // the Ancient's blessing was still open
                RunManager.Instance.EnterMapCoord(_runState.Map.StartingMapPoint.coord).GetAwaiter().GetResult();
            else
                RunManager.Instance.EnterRoom(new MapRoom()).GetAwaiter().GetResult();

            _checkpoint = saveJson;
            return DetectDecisionPoint();
        }
        catch (Exception ex)
        {
            return ErrorWithTrace("LoadSave failed", ex);
        }
    }

    /// <summary>Serialize the run as if the current room had not been entered yet.</summary>
    private static string SaveBeforeRoom()
    {
        var save = RunManager.Instance.ToSave(new MapRoom());
        if (save.VisitedMapCoords.Count > 0) save.VisitedMapCoords.RemoveAt(save.VisitedMapCoords.Count - 1);
        save.PreFinishedRoom = null;
        return SaveManager.ToJson(save);
    }

    public Dictionary<string, object?> SaveCheckpoint(string path)
    {
        try
        {
            if (_runState == null)
                return Error("No active run to save");

            // Inside a room, save the state from before entering it. Combining the current gold and deck with
            // the previous map position would let a finished fight be replayed for its rewards.
            var currentRoom = _runState.CurrentRoom;
            var saveJson = currentRoom is null or MapRoom
                ? SaveManager.ToJson(RunManager.Instance.ToSave(currentRoom))
                : _checkpoint;
            if (saveJson == null)
                return Error("Cannot save: there is no state from before this room");

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.WriteAllText(path, saveJson);
            return new Dictionary<string, object?>
            {
                ["type"] = "save_result",
                ["success"] = true,
                ["path"] = path,
            };
        }
        catch (Exception ex)
        {
            return ErrorWithTrace("SaveCheckpoint failed", ex);
        }
    }

    /// <summary>
    /// Keep the current moment in memory, to return to it any number of times. Snapshots belong to the run.
    /// </summary>
    public Dictionary<string, object?> TakeSnapshot()
    {
        if (_runState == null) return Error("No run in progress");
        if (_combatTurnTimedOut) return Error("No snapshot is possible while the combat turn is stalled");
        return WhenEngineIsIdle(() => new() { ["type"] = "snapshot", ["id"] = Snapshot.Take() });
    }

    public Dictionary<string, object?> RestoreSnapshot(int id) =>
        WhenEngineIsIdle(() => Snapshot.Restore(id) ? GetState() : NoSnapshot(id));

    public Dictionary<string, object?> DropSnapshot(int id) =>
        Snapshot.Drop(id) ? new() { ["type"] = "ok" } : NoSnapshot(id);

    private static Dictionary<string, object?> NoSnapshot(int id) => Error($"There is no snapshot {id} in this run");

    /// <summary>
    /// A prompt can be answered while the pool thread that opened it is still on its way to waiting for the
    /// answer. A snapshot must not catch it halfway.
    /// </summary>
    private static Dictionary<string, object?> WhenEngineIsIdle(Func<Dictionary<string, object?>> action)
    {
        var deadline = Environment.TickCount64 + 5000;
        while (true)
        {
            ThreadPool.GetMaxThreads(out var all, out _);
            ThreadPool.GetAvailableThreads(out var idle, out _);
            if (idle == all && ThreadPool.PendingWorkItemCount == 0) return action();
            if (Environment.TickCount64 >= deadline) return Error("The engine is still busy");
            Thread.Yield();
        }
    }
}
