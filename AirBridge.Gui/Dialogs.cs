using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace AirBridge.Gui;

/// <summary>Small modal dialogs: confirmation, choices, PIN entry and a document reader.</summary>
public static class Dialogs
{
    static Window Frame(string title, Control body, double width = 460) => new()
    {
        Title = title,
        Width = width,
        SizeToContent = SizeToContent.Height,
        CanResize = false,
        WindowStartupLocation = WindowStartupLocation.CenterOwner,
        ShowInTaskbar = false,
        Content = new Border { Padding = new Thickness(24), Child = body },
    };

    static TextBlock Text(string s, double size = 14, FontWeight weight = FontWeight.Normal) =>
        new() { Text = s, FontSize = size, FontWeight = weight, TextWrapping = TextWrapping.Wrap };

    /// <summary>Shows a message with buttons; returns the index of the button pressed, or -1 if closed.</summary>
    public static async Task<int> Choose(Window owner, string title, string message, params string[] buttons)
    {
        var result = -1;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        var body = new StackPanel { Spacing = 16, Children = { Text(title, 18, FontWeight.SemiBold), Text(message), row } };
        var win = Frame(title, body);
        for (var i = 0; i < buttons.Length; i++)
        {
            var index = i;
            var b = new Button { Content = buttons[i], MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center };
            if (i == 0) b.Classes.Add("accent");
            b.Click += (_, _) => { result = index; win.Close(); };
            row.Children.Add(b);
        }
        await win.ShowDialog(owner);
        return result;
    }

    public static async Task<bool> Confirm(Window owner, string title, string message, string ok, string cancel = "Cancel") =>
        await Choose(owner, title, message, ok, cancel) == 0;

    public static Task Info(Window owner, string title, string message) => Choose(owner, title, message, "OK");

    /// <summary>Asks for a PIN (digits only, hidden). Returns null when cancelled.</summary>
    public static async Task<string?> AskPin(Window owner, string title, string message)
    {
        string? result = null;
        var box = new TextBox { PasswordChar = '•', MaxLength = 8, PlaceholderText = "4 to 8 digits" };
        var ok = new Button { Content = "OK", MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center };
        ok.Classes.Add("accent");
        var cancel = new Button { Content = "Cancel", MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center };
        var body = new StackPanel
        {
            Spacing = 14,
            Children =
            {
                Text(title, 18, FontWeight.SemiBold), Text(message), box,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { ok, cancel } },
            },
        };
        var win = Frame(title, body, 380);
        ok.Click += (_, _) => { result = box.Text ?? ""; win.Close(); };
        cancel.Click += (_, _) => win.Close();
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { result = box.Text ?? ""; win.Close(); } };
        win.Opened += (_, _) => box.Focus();
        await win.ShowDialog(owner);
        return result;
    }

    /// <summary>Shows a Markdown document (legal pages) as formatted text.</summary>
    public static void ShowDocument(Window owner, string title, string markdown)
    {
        var panel = new StackPanel { Spacing = 8, Margin = new Thickness(28, 20) };
        foreach (var raw in markdown.Replace("\r", "").Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.Length == 0) continue;
            if (line.StartsWith("# ")) panel.Children.Add(Text(Clean(line[2..]), 24, FontWeight.Bold));
            else if (line.StartsWith("## ")) panel.Children.Add(Text(Clean(line[3..]), 18, FontWeight.SemiBold));
            else if (line.StartsWith("### ")) panel.Children.Add(Text(Clean(line[4..]), 15, FontWeight.SemiBold));
            else if (line.StartsWith("- ") || line.StartsWith("* ")) panel.Children.Add(Text("•  " + Clean(line[2..])));
            else if (line.StartsWith("|") && line.Replace("|", "").Replace("-", "").Replace(":", "").Trim().Length == 0) continue;
            else if (line.StartsWith("|")) panel.Children.Add(Text(Clean(string.Join("   ", line.Trim('|').Split('|').Select(c => c.Trim())))));
            else panel.Children.Add(Text(Clean(line)));
        }
        new Window
        {
            Title = title,
            Width = 720,
            Height = 640,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new ScrollViewer { Content = panel },
        }.Show(owner);
    }

    /// <summary>Removes Markdown emphasis and turns [text](link) into "text (link)".</summary>
    static string Clean(string s)
    {
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\[([^\]]+)\]\(([^)]+)\)", m =>
            m.Groups[2].Value.StartsWith("http") || m.Groups[2].Value.StartsWith("mailto:")
                ? $"{m.Groups[1].Value} ({m.Groups[2].Value.Replace("mailto:", "")})"
                : m.Groups[1].Value);
        return s.Replace("**", "").Replace("`", "");
    }
}
