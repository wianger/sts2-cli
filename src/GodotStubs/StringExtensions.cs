namespace Godot;

public static class StringExtensions
{
    // "FOO_BAR" -> "Foo Bar"
    public static string Capitalize(this string instance) =>
        System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(
            instance.ToSnakeCase().Replace('_', ' '));

    // "FooBar" -> "foo_bar"
    public static string ToSnakeCase(this string instance) =>
        System.Text.RegularExpressions.Regex.Replace(instance, "(?<=[a-z0-9])(?=[A-Z])", "_").ToLowerInvariant();

    // Preserve Godot resource/user prefixes rather than using OS path semantics.
    public static string PathJoin(this string instance, string file)
    {
        if (instance.Length == 0) return file;
        if (instance.EndsWith('/') || file.StartsWith('/')) return instance + file;
        return instance + "/" + file;
    }
}
