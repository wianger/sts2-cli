using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace Sts2Headless;

/// <summary>Loading and saving runs.</summary>
public partial class RunSimulator
{
    public Dictionary<string, object?> LoadSave(string saveJson, string lang = "en")
    {
        try
        {
            EnsureModelDbInitialized();
            SetLanguage(lang);

            Log("Loading save file...");

            // Only the current format is supported; do not let the engine migrate older saves.
            var version = (int?)System.Text.Json.Nodes.JsonNode.Parse(saveJson)?["schema_version"];
            var expected = SaveManager.Instance.GetLatestSchemaVersion<SerializableRun>();
            if (version != expected)
                return Error($"Save schema mismatch: expected v{expected}, got v{version?.ToString() ?? "?"}");

            var readResult = SaveManager.FromJson<SerializableRun>(saveJson);
            if (!readResult.Success || readResult.SaveData == null)
                return Error($"Failed to parse save file: {readResult.Status} {readResult.ErrorMessage}");

            var save = readResult.SaveData;
            Log($"Save loaded: seed={save.SerializableRng?.Seed}, act={save.CurrentActIndex}, ascension={save.Ascension}");

            var loadedState = RunState.FromSerializable(save);
            if (loadedState == null)
                return Error("Failed to create RunState from save");
            CleanUp();
            _runState = loadedState;

            Log($"RunState created, players={_runState.Players?.Count}");

            var netService = new NetSingleplayerGameService();
            RunManager.Instance.SetUpSavedSingleplayer(_runState, save).GetAwaiter().GetResult();
            LocalContext.NetId = netService.NetId;

            AttachToRun();

            var savedRoom = _runState.CurrentRoom;

            // Save visited coords before Launch (EnterAct will clear them)
            var savedVisitedCoords = _runState.VisitedMapCoords?.ToList() ?? new List<MapCoord>();
            var shouldResumeInitialNeow = save.CurrentActIndex == 0 && save.VisitedMapCoords.Count == 0
                && save.ExtraFields.StartedWithNeow;
            Log($"Save has {savedVisitedCoords.Count} visited coords");

            RunManager.Instance.Launch();
            Log("Run launched");

            if (savedRoom is MapRoom || savedRoom == null)
            {
                // Preserve Neow for saves created before the first blessing choice.
                // Once the run has visited at least one map node, re-entering Act 1
                // should not send the player back through the Ancient start node.
                if (_runState.CurrentActIndex == 0 && savedVisitedCoords.Count > 0)
                    _runState.ExtraFields.StartedWithNeow = false;
                RunManager.Instance.EnterAct(_runState.CurrentActIndex, doTransition: false).GetAwaiter().GetResult();
                _syncCtx.Pump();
                Log($"Entered Act {_runState.CurrentActIndex}");

                if (shouldResumeInitialNeow && _runState.Map?.StartingMapPoint != null)
                {
                    Log("Restoring initial Neow event");
                    RunManager.Instance.EnterMapCoord(_runState.Map.StartingMapPoint.coord).GetAwaiter().GetResult();
                    _syncCtx.Pump();
                }

                // EnterAct clears visited coords and ActFloor — restore them from save
                if (savedVisitedCoords.Count > 0)
                {
                    if (_runState.VisitedMapCoords == null || _runState.VisitedMapCoords.Count == 0)
                    {
                        foreach (var coord in savedVisitedCoords)
                            _runState.AddVisitedMapCoord(coord);
                    }
                    _runState.ActFloor = savedVisitedCoords.Count;
                    var last = savedVisitedCoords[^1];
                    Log($"Restored map position: floor={_runState.ActFloor}, coord=({last.col},{last.row})");
                }
            }
            else
            {
                Log($"Preserving saved room: {savedRoom.GetType().Name}");
            }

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

    public Dictionary<string, object?> SaveCheckpoint(string? outputPath)
    {
        try
        {
            if (_runState == null)
                return Error("No active run to save");

            if (string.IsNullOrEmpty(outputPath))
                return Error("No output path specified for quit save");

            // Inside a room, save the state from before entering it. Combining the current gold and deck with
            // the previous map position would let a finished fight be replayed for its rewards.
            var currentRoom = _runState.CurrentRoom;
            var saveJson = currentRoom is null or MapRoom
                ? SaveManager.ToJson(RunManager.Instance.ToSave(currentRoom))
                : _checkpoint;
            if (saveJson == null)
                return Error("Cannot save: there is no state from before this room");
            Log($"Serialized save: {saveJson.Length} chars");

            var dir = System.IO.Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir))
                System.IO.Directory.CreateDirectory(dir);
            System.IO.File.WriteAllText(outputPath, saveJson);
            Log($"Save written to: {outputPath}");

            return new Dictionary<string, object?>
            {
                ["type"] = "save_result",
                ["success"] = true,
                ["path"] = outputPath,
                ["size"] = saveJson.Length,
                ["room_type"] = currentRoom?.GetType().Name,
            };
        }
        catch (Exception ex)
        {
            return ErrorWithTrace("SaveCheckpoint failed", ex);
        }
    }
}
