using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sts2Headless;

class Program
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    /// <summary>
    /// Locate the directory containing sts2.dll: walk up from BaseDirectory, then BaseDirectory/lib.
    /// </summary>
    private static string ResolveLibDirectory()
    {
        var dir = AppContext.BaseDirectory;
        for (var depth = 0; depth < 16 && !string.IsNullOrEmpty(dir); depth++)
        {
            var candidate = Path.Combine(dir, "lib");
            if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "sts2.dll")))
                return Path.GetFullPath(candidate);
            dir = Directory.GetParent(dir)?.FullName ?? "";
        }

        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "lib"));
    }

    static void Main(string[] args)
    {
        // Prevent unhandled exceptions from crashing the process
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Console.Error.WriteLine($"[FATAL] Unhandled: {e.ExceptionObject}");
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Console.Error.WriteLine($"[WARN] Unobserved task exception: {e.Exception}");
            e.SetObserved();
        };

        var libDir = ResolveLibDirectory();

        AssemblyLoadContext.Default.Resolving += (ctx, name) =>
        {
            var path = Path.Combine(libDir, name.Name + ".dll");
            return File.Exists(path) ? ctx.LoadFromAssemblyPath(path) : null;
        };

        Run();
    }

    /// <summary>Apart from Main, because compiling this method already loads sts2.dll.</summary>
    static void Run()
    {
        var sim = new RunSimulator();
        WriteLine(new Dictionary<string, object?> { ["type"] = "ready", ["version"] = "0.2.0" });

        string? line;
        while ((line = Console.ReadLine()) != null)
        {
            line = line.Trim();
            if (string.IsNullOrEmpty(line)) continue;

            Dictionary<string, object?> result;
            try
            {
                var cmd = JsonSerializer.Deserialize<JsonElement>(line);
                result = HandleCommand(sim, cmd);
            }
            catch (Exception ex)
            {
                result = RunSimulator.ErrorWithTrace("Invalid command", ex);
            }

            WriteLine(result);
            if ((string)result["type"]! == "quit_result") break;
        }
    }

    static Dictionary<string, object?> HandleCommand(RunSimulator sim, JsonElement cmd)
    {
        string? Field(string name) => cmd.TryGetProperty(name, out var value) ? value.GetString() : null;

        switch (Field("cmd"))
        {
            case "start_run":
                return sim.StartRun(Field("character") ?? "Ironclad",
                    cmd.TryGetProperty("ascension", out var ascension) ? ascension.GetInt32() : 0,
                    Field("seed"), Field("lang") ?? "en");
            case "action":
                var args = cmd.TryGetProperty("args", out var given)
                    ? given.EnumerateObject().ToDictionary(arg => arg.Name, arg => (object?)arg.Value)
                    : new();
                return sim.ExecuteAction(Field("action") ?? "", args);
            case "load_save":
                return sim.LoadSave(Field("path") ?? "", Field("lang") ?? "en");
            case "write_continue_save":
                return sim.SaveCheckpoint(Field("path") ?? "");
            case "snapshot":
                return sim.TakeSnapshot();
            case "restore":
                return sim.RestoreSnapshot(cmd.GetProperty("id").GetInt32());
            case "drop_snapshot":
                return sim.DropSnapshot(cmd.GetProperty("id").GetInt32());
            case "get_state":
                return sim.GetState();
            case "get_deck":
                return sim.GetDeck();
            case "get_piles":
                return sim.GetPiles();
            case "get_map":
                return sim.GetFullMap();
            case "set_player":
                return sim.SetPlayer(cmd);
            case "enter_room":
                return sim.EnterRoom(Field("type") ?? "", Field("encounter"), Field("event"));
            case "quit":
                sim.CleanUp();
                return new() { ["type"] = "quit_result", ["success"] = true };
            case var unknown:
                return RunSimulator.Error($"Unknown command: {unknown}");
        }
    }

    static void WriteLine(Dictionary<string, object?> data)
    {
        Console.Out.WriteLine(JsonSerializer.Serialize(data, JsonOpts));
        Console.Out.Flush();
    }
}
