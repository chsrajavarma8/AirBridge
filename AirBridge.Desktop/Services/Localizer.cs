using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AirBridge.Desktop.Services;

public sealed record LanguageOption(string Code, string NativeName, string EnglishName)
{
    public override string ToString() => NativeName == EnglishName ? NativeName : $"{NativeName} ({EnglishName})";
}

/// <summary>
/// UI strings from Resources/Strings/{code}.json. XAML binds to <c>Loc.S['Key']</c> (OneWay);
/// switching language swaps the dictionary and raises PropertyChanged, so every bound text
/// updates instantly without a restart. Missing keys fall back to English.
/// </summary>
public sealed partial class Localizer : ObservableObject
{
    public static readonly IReadOnlyList<LanguageOption> Languages =
    [
        new("en", "English", "English"),
        new("te", "తెలుగు", "Telugu"),
        new("hi", "हिन्दी", "Hindi"),
    ];

    readonly Dictionary<string, string> _english;

    [ObservableProperty] public partial Dictionary<string, string> S { get; private set; }
    [ObservableProperty] public partial string Code { get; private set; } = "en";

    public Localizer()
    {
        _english = Load("en");
        S = _english;
    }

    static string Dir => Path.Combine(AppContext.BaseDirectory, "Resources", "Strings");

    static Dictionary<string, string> Load(string code)
    {
        var p = Path.Combine(Dir, code + ".json");
        if (!File.Exists(p)) return [];
        return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(p)) ?? [];
    }

    public void SetLanguage(string code)
    {
        if (Languages.All(l => l.Code != code)) code = "en";
        var dict = new Dictionary<string, string>(_english);
        if (code != "en") foreach (var (k, v) in Load(code)) dict[k] = v;
        Code = code;
        S = dict;
    }

    public string this[string key] => S.TryGetValue(key, out var v) ? v : key;

    public string F(string key, params object?[] args)
    {
        try { return string.Format(this[key], args); }
        catch (FormatException) { return this[key]; }
    }
}
