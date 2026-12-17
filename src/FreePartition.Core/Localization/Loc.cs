using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FreePartition.Core.Localization;

/// <summary>A language file found on disk (<c>Languages\xx.json</c>).</summary>
public sealed record LanguageInfo(string Code, string Name, string Path);

/// <summary>
/// User-interface translation. The English text is the key: <c>Loc.T("Add to queue")</c> returns the English text itself
/// when no language is loaded or the key is missing from the language file, so English is always the fallback.
/// Language files are plain JSON (<c>{ "name": "Italiano", "strings": { "English text": "Translation" } }</c>) in a
/// <c>Languages</c> folder next to the executable (or in %LocalAppData%\FreePartition\Languages), so they can be added or
/// corrected without a new release. The operations log and the log file are never translated.
/// </summary>
public static class Loc
{
    private static readonly Regex Placeholder = new(@"\{(\d+)(?:[,:][^}]*)?\}", RegexOptions.Compiled);
    private static readonly AsyncLocal<bool> EnglishOnly = new();
    private static readonly ConcurrentDictionary<string, byte> Missing = new();
    private static readonly ConcurrentDictionary<string, bool> SafeCache = new();

    private static IReadOnlyDictionary<string, string> _strings = new Dictionary<string, string>();

    /// <summary>Code of the language in use (<c>en</c> when none is loaded).</summary>
    public static string Code { get; private set; } = "en";

    /// <summary>Raised after <see cref="Load"/> changes the language.</summary>
    public static event Action? LanguageChanged;

    /// <summary>Translates <paramref name="english"/>; returns it unchanged when there is no translation.</summary>
    public static string T(string english)
    {
        if (EnglishOnly.Value || _strings.Count == 0) return english;
        if (_strings.TryGetValue(english, out string? text) && !string.IsNullOrEmpty(text)) return text;
        if (!english.AsSpan().IsWhiteSpace()) Missing.TryAdd(english, 0);
        return english;
    }

    /// <summary>
    /// Translates a composite-format template (<c>{0}</c>, <c>{1:N0}</c>…) and fills it in. A translation whose
    /// placeholders differ from the English ones, or that does not format, is ignored in favor of the English text.
    /// </summary>
    public static string T(string english, params object?[] args)
    {
        string text = T(english);
        if (!ReferenceEquals(text, english) && !IsSafe(english, text)) text = english;
        try { return string.Format(CultureInfo.CurrentCulture, text, args); }
        catch (FormatException) { return string.Format(CultureInfo.CurrentCulture, english, args); }
    }

    /// <summary>
    /// Runs code with translation switched off on this thread/async flow. The operations log uses it so that what is
    /// written to the log and to the log file is always English.
    /// </summary>
    public static IDisposable English() => new EnglishScope();

    /// <summary>English texts that were asked for but are not in the language file (for translators).</summary>
    public static IReadOnlyCollection<string> MissingKeys => Missing.Keys.ToArray();

    /// <summary>Language files in the language folders, sorted by name.</summary>
    public static IReadOnlyList<LanguageInfo> Available()
    {
        var found = new Dictionary<string, LanguageInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (string dir in Folders())
        {
            if (!Directory.Exists(dir)) continue;
            foreach (string file in Directory.EnumerateFiles(dir, "*.json"))
            {
                string code = Path.GetFileNameWithoutExtension(file);
                string? name = ReadName(file);
                if (name is not null) found[code] = new LanguageInfo(code, name, file);
            }
        }
        return found.Values.OrderBy(l => l.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>
    /// Loads the language: <c>null</c> or <c>"auto"</c> follows the Windows display language, <c>"en"</c> (or an unknown
    /// code) means English. Returns the code actually loaded.
    /// </summary>
    public static string Load(string? setting)
    {
        LanguageInfo? chosen = null;
        string wanted = string.IsNullOrWhiteSpace(setting) || setting.Equals("auto", StringComparison.OrdinalIgnoreCase)
            ? CultureInfo.CurrentUICulture.Name
            : setting;

        if (!wanted.Equals("en", StringComparison.OrdinalIgnoreCase) && !wanted.StartsWith("en-", StringComparison.OrdinalIgnoreCase))
        {
            var all = Available();
            chosen = all.FirstOrDefault(l => l.Code.Equals(wanted, StringComparison.OrdinalIgnoreCase))
                  ?? all.FirstOrDefault(l => l.Code.Equals(wanted.Split('-')[0], StringComparison.OrdinalIgnoreCase));
        }

        var strings = chosen is null ? null : ReadStrings(chosen.Path);
        _strings = strings ?? new Dictionary<string, string>();
        Code = strings is null ? "en" : chosen!.Code;
        Missing.Clear();
        SafeCache.Clear();
        LanguageChanged?.Invoke();
        return Code;
    }

    private static IEnumerable<string> Folders()
    {
        yield return Path.Combine(AppContext.BaseDirectory, "Languages");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FreePartition", "Languages");
    }

    private static string? ReadName(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String && n.GetString() is { Length: > 0 } s
                ? s : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>Reads the <c>strings</c> table of a language file; a missing or damaged file gives <c>null</c> (English).</summary>
    public static Dictionary<string, string>? ReadStrings(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("strings", out var table) || table.ValueKind != JsonValueKind.Object) return null;
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var p in table.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() is { Length: > 0 } v) map[p.Name] = v;
            return map;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static bool IsSafe(string english, string translated) =>
        SafeCache.GetOrAdd(english, _ => Placeholders(english).SetEquals(Placeholders(translated)));

    /// <summary>Indexes used by a template, for checking that a translation kept every placeholder.</summary>
    public static HashSet<int> Placeholders(string template) =>
        Placeholder.Matches(template).Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToHashSet();

    private sealed class EnglishScope : IDisposable
    {
        private readonly bool _previous = EnglishOnly.Value;
        public EnglishScope() => EnglishOnly.Value = true;
        public void Dispose() => EnglishOnly.Value = _previous;
    }
}
