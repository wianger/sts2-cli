using System.Text.Json;
using System.Text.RegularExpressions;
using MegaCrit.Sts2.Core.Localization;
using HarmonyLib;

namespace Sts2Headless;

/// <summary>Player-facing text. The engine formats it; this only loads its tables and strips markup.</summary>
public partial class RunSimulator
{
    private static readonly Dictionary<string, Dictionary<string, LocTable>> LocTables = new();

    /// <summary>
    /// LocManager reads its tables from the game's resource pack, which does not exist here, so fill in
    /// an uninitialized instance with the extracted tables instead.
    /// </summary>
    private static void InitLocManager()
    {
        var instance = (LocManager)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(LocManager));
        Traverse.Create(typeof(LocManager)).Property("Instance").SetValue(instance);
        Traverse.Create(instance).Field("_localeChangeCallbacks").SetValue(new List<LocManager.LocaleChangeCallback>());

        var root = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..");
        LocTables["eng"] = LoadTables(Path.Combine(root, "localization_eng"), null);
        LocTables["zhs"] = LoadTables(Path.Combine(root, "localization_zhs"), LocTables["eng"]);
        Traverse.Create(instance).Field("_engTables").SetValue(LocTables["eng"]);

        // The game builds its own SmartFormatter, including the custom formatters.
        AccessTools.Method(typeof(LocManager), "LoadLocFormatters").Invoke(instance, null);
        SetLanguage("en");
    }

    private static Dictionary<string, LocTable> LoadTables(string dir, Dictionary<string, LocTable>? fallback) =>
        Directory.GetFiles(dir, "*.json").ToDictionary(file => Path.GetFileNameWithoutExtension(file), file =>
        {
            var name = Path.GetFileNameWithoutExtension(file);
            var entries = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(file))!;
            return new LocTable(name, entries, fallback?.GetValueOrDefault(name));
        });

    private static void SetLanguage(string lang)
    {
        var language = lang switch
        {
            "en" => "eng",
            "zh" => "zhs",
            _ => throw new ArgumentException($"Unknown language '{lang}', expected 'en' or 'zh'"),
        };
        AccessTools.Method(typeof(LocManager), "SetLanguageInternal").Invoke(LocManager.Instance,
            new object[] { language, LocTables[language], false, new List<LocValidationError>() });
    }

    /// <summary>Formatted text, or "" where the game has none (ancients have no description).</summary>
    private static string Text(LocString text)
    {
        if (!text.Exists()) return "";
        try { return Plain(text.GetFormattedText()); }
        catch (Exception ex)
        {
            Log($"Cannot format {text.LocTable}:{text.LocEntryKey}: {ex.Message}");
            return Plain(text.GetRawText());
        }
    }

    private static readonly Regex Markup = new(@"\[img\]([^\[]*)\[/img\]|\[/?[a-zA-Z_][^\]]*\]", RegexOptions.Compiled);

    /// <summary>Drop BBCode tags; the inline icons become [energy] and [star].</summary>
    private static string Plain(string text) => Markup.Replace(text, tag =>
        tag.Value is "[lb]" ? "[" : tag.Value is "[rb]" ? "]"
        : tag.Groups[1].Value.Contains("energy_icon") ? "[energy]"
        : tag.Groups[1].Value.Contains("star_icon") ? "[star]" : "").Trim();
}
