using AirBridge.Desktop.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace AirBridge.Desktop.Views;

/// <summary>Shows one of the bundled documents (about, privacy, terms, cookies, licenses).</summary>
public sealed partial class LegalPage : Page
{
    static readonly string[] Allowed = ["about", "privacy", "terms", "cookies", "licenses"];

    public LegalPage() => InitializeComponent();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        var doc = e.Parameter as string;
        var settings = App.Services.GetRequiredService<SettingsService>();
        var loc = App.Services.GetRequiredService<Localizer>();
        string text;
        if (doc is null || !Allowed.Contains(doc)) text = "# —";
        else
        {
            var path = Path.Combine(settings.LegalRoot, doc + ".md");
            text = File.Exists(path) ? File.ReadAllText(path) : $"# {loc["Legal." + doc]}\n\n{loc["Legal.Missing"]}";
        }
        var body = Markdown.Render(text);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(body, "LegalDocument");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(body, doc is null ? "" : loc["Legal." + doc]);
        Host.Child = body;
    }
}
