using System.Diagnostics;
using System.Text;

namespace AirBridge.Server.Networking;

public enum FirewallState { Unknown, Present, Missing }

public sealed record DiagnosticsInfo(
    DateTimeOffset? CheckedAt,
    FirewallState Firewall,
    string NetworkCategory,
    bool? SelfReachable)
{
    public static readonly DiagnosticsInfo Empty = new(null, FirewallState.Unknown, "Unknown", null);
}

/// <summary>Windows-specific checks for things that stop a phone reaching the laptop.</summary>
public static class NetworkDiagnostics
{
    public const string RuleName = "AirBridge";

    static async Task<string> PowerShellAsync(string command, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo("powershell.exe")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", command })
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        using var cts = new CancellationTokenSource(timeout);
        var output = await p.StandardOutput.ReadToEndAsync(cts.Token).ConfigureAwait(false);
        await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        return output.Trim();
    }

    static string Q(string s) => "'" + s.Replace("'", "''") + "'";

    /// <summary>Public / Private / DomainAuthenticated, or "Unknown".</summary>
    public static async Task<string> ReadNetworkCategoryAsync(string? interfaceAlias)
    {
        if (interfaceAlias is null) return "Unknown";
        try
        {
            var o = await PowerShellAsync(
                $"(Get-NetConnectionProfile -InterfaceAlias {Q(interfaceAlias)} -ErrorAction Stop | Select-Object -First 1).NetworkCategory.ToString()",
                TimeSpan.FromSeconds(15));
            return o is "Public" or "Private" or "DomainAuthenticated" ? o : "Unknown";
        }
        catch { return "Unknown"; }
    }

    /// <summary>Enabled inbound allow rule for this executable covering the current network profile.</summary>
    public static async Task<FirewallState> ReadFirewallAsync(string exePath, string category)
    {
        try
        {
            var o = await PowerShellAsync(
                $"$r = Get-NetFirewallApplicationFilter -Program {Q(exePath)} -ErrorAction SilentlyContinue | Get-NetFirewallRule -ErrorAction SilentlyContinue | " +
                "Where-Object { $_.Enabled -eq 'True' -and $_.Direction -eq 'Inbound' }; " +
                "$b = $r | Where-Object { $_.Action -eq 'Block' } | ForEach-Object { $_.Profile.ToString() }; " +
                "$a = $r | Where-Object { $_.Action -eq 'Allow' } | ForEach-Object { $_.Profile.ToString() }; " +
                "'ALLOW=' + ($a -join ',') + ';BLOCK=' + ($b -join ',')",
                TimeSpan.FromSeconds(20));
            var allow = o.Split(';')[0].Replace("ALLOW=", "");
            var block = o.Contains(";BLOCK=") ? o[(o.IndexOf(";BLOCK=") + 7)..] : "";
            var profile = category == "DomainAuthenticated" ? "Domain" : category;
            bool Covers(string list) => list.Contains("Any") || (profile != "Unknown" && list.Contains(profile));
            if (block.Length > 0 && Covers(block)) return FirewallState.Missing;
            if (allow.Length > 0 && (Covers(allow) || category == "Unknown")) return FirewallState.Present;
            return FirewallState.Missing;
        }
        catch { return FirewallState.Unknown; }
    }

    public static async Task<bool?> CheckSelfReachableAsync(string? url)
    {
        if (url is null) return null;
        try
        {
            // Reachability probe of our own server only (no data is sent); our certificate is self-signed.
            using var handler = new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(3) };
            var r = await http.GetAsync(url + "/api/health").ConfigureAwait(false);
            return r.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    /// <summary>Adds an inbound allow rule via an elevated PowerShell (shows one UAC prompt).</summary>
    /// <summary>
    /// Adds (or replaces – never duplicates) the inbound rule: this program only, TCP, Private
    /// network profile only, and only from the local subnet. A Public network is never opened;
    /// the user is asked to mark their home network as Private instead.
    /// </summary>
    public static async Task AddFirewallRuleAsync(string exePath)
    {
        var inner =
            $"Get-NetFirewallRule -DisplayName {Q(RuleName)} -ErrorAction SilentlyContinue | Remove-NetFirewallRule; " +
            $"New-NetFirewallRule -DisplayName {Q(RuleName)} -Description 'AirBridge local file sharing (private networks, local subnet only)' " +
            $"-Direction Inbound -Action Allow -Protocol TCP -Program {Q(exePath)} -Profile Private -RemoteAddress LocalSubnet | Out-Null";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(inner));
        var psi = new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand {encoded}")
        {
            UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
        };
        try
        {
            using var p = Process.Start(psi)!;
            await p.WaitForExitAsync().ConfigureAwait(false);
            if (p.ExitCode != 0) throw new InvalidOperationException("The firewall rule could not be added.");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new InvalidOperationException("Windows did not grant administrator permission.");
        }
    }
}
