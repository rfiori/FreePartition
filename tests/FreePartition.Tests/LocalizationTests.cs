using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FreePartition.Core.Localization;

namespace FreePartition.Tests;

public class LocalizationTests
{
    private static readonly Regex CallPattern = new(@"Loc\.T\(\s*""((?:[^""\\]|\\.)*)""", RegexOptions.Compiled);
    private static readonly XNamespace Wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    private static string RepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "FreePartition.slnx"))) dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("Repository root not found.");
    }

    /// <summary>Every English text the app asks to translate: Loc.T calls in code and fixed texts in XAML.</summary>
    public static SortedSet<string> SourceKeys()
    {
        string src = Path.Combine(RepoRoot(), "src");
        var keys = new SortedSet<string>(StringComparer.Ordinal);

        foreach (string file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains(Path.Combine("FreePartition.Core", "Localization")) || file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")) continue;
            foreach (Match m in CallPattern.Matches(File.ReadAllText(file)))
                keys.Add(Unescape(m.Groups[1].Value));
        }

        foreach (string file in Directory.EnumerateFiles(src, "*.xaml", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")) continue;
            AddXamlKeys(XDocument.Load(file).Root!, keys);
        }
        return keys;
    }

    private static void AddXamlKeys(XElement element, SortedSet<string> keys)
    {
        if (element.Attribute("Tag")?.Value == "noloc") return;
        string name = element.Name.LocalName;

        foreach (var attribute in element.Attributes())
        {
            string attr = attribute.Name.LocalName;
            string value = attribute.Value;
            bool candidate = attr switch
            {
                "Header" or "ToolTip" or "Title" => true,
                "Content" => name is not ("Setter" or "ContentPresenter"),
                "Text" => name is "TextBlock" or "Run",
                _ => false,
            };
            if (candidate && attribute.Name.Namespace == XNamespace.None) AddKey(value, keys);
        }

        if (name is "TextBlock" or "Run" or "Span" or "Bold" or "Italic" or "Hyperlink")
            foreach (var text in element.Nodes().OfType<XText>())
                AddKey(Regex.Replace(text.Value, @"\s+", " ").Trim(), keys);

        foreach (var child in element.Elements()) AddXamlKeys(child, keys);
    }

    private static void AddKey(string value, SortedSet<string> keys)
    {
        if (value.StartsWith('{') || !value.Any(char.IsLetter)) return;   // markup extension or icon glyph
        keys.Add(value);
    }

    private static string Unescape(string s) => Regex.Unescape(s);

    private static IEnumerable<string> BundledLanguageFiles() =>
        Directory.Exists(Path.Combine(RepoRoot(), "Languages"))
            ? Directory.EnumerateFiles(Path.Combine(RepoRoot(), "Languages"), "*.json")
            : [];

    [Fact]
    public void Source_has_translatable_texts() => Assert.True(SourceKeys().Count > 100);

    [Fact]
    public void Missing_or_unknown_key_returns_english_and_formats()
    {
        Assert.Equal("Hello", Loc.T("Hello"));
        Assert.Equal("Delete 3 files?", Loc.T("Delete {0} files?", 3));
    }

    [Fact]
    public void Bundled_languages_are_valid_and_complete()
    {
        var source = SourceKeys();
        var problems = new List<string>();
        foreach (string file in BundledLanguageFiles())
        {
            var strings = Loc.ReadStrings(file);
            string lang = Path.GetFileName(file);
            if (strings is null) { problems.Add($"{lang}: not valid (needs \"name\" and \"strings\")"); continue; }

            foreach (string key in source.Where(k => !strings.ContainsKey(k)))
                problems.Add($"{lang}: missing \"{key}\"");
            foreach (string key in strings.Keys.Where(k => !source.Contains(k)))
                problems.Add($"{lang}: unused \"{key}\"");
            foreach (var (key, text) in strings.Where(p => source.Contains(p.Key)))
                if (!Loc.Placeholders(key).SetEquals(Loc.Placeholders(text)))
                    problems.Add($"{lang}: placeholders differ in \"{key}\"");
        }
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems.Take(40)) + (problems.Count > 40 ? $"{Environment.NewLine}… and {problems.Count - 40} more" : ""));
    }

    /// <summary>Set FP_LOC_WRITE_KEYS to a file path to write a language-file template with the current English keys (the starting point of a new translation).</summary>
    [Fact]
    public void Dump_keys_when_requested()
    {
        string? path = Environment.GetEnvironmentVariable("FP_LOC_WRITE_KEYS");
        if (string.IsNullOrEmpty(path)) return;
        var template = new Dictionary<string, object>
        {
            ["name"] = "",
            ["strings"] = SourceKeys().ToDictionary(k => k, _ => ""),
        };
        var options = new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(template, options), new UTF8Encoding(false));
    }
}
