using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using AirBridge.Server;
using AirBridge.Server.Networking;
using AirBridge.Server.Security;
using AirBridge.Server.Services;
using AirBridge.Server.Transfers;
using Microsoft.Extensions.Logging.Abstractions;

namespace AirBridge.Tests;

public sealed class TestConfig : IServerConfig
{
    public string DownloadDir { get; set; } = "";
    public bool SenderFolders { get; set; }
    public DuplicateMode Duplicates { get; set; } = DuplicateMode.Rename;
    public bool QuickSave { get; set; }
    public int BufferSize { get; set; } = 256 * 1024;
    public string DeviceName { get; set; } = "Test Laptop";
    public string ServerName { get; set; } = "AirBridge";
    public long InPageDownloadLimit { get; set; } = 512L * 1024 * 1024;
    public string Language { get; set; } = "en";
    public string WebRoot { get; set; } = "";
    public string LegalRoot { get; set; } = "";
    public string AppVersion => "test";
    public bool PairingEnabled { get; set; } = true;
    public bool RequireEncryption { get; set; }
    public bool ConfirmEveryConnection { get; set; }
    public bool BindToPairedAddress { get; set; } = true;
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromMinutes(30);
    public double TrustDays { get; set; } = 30;
}

/// <summary>A real AirBridge server on 127.0.0.1 with temp folders – no mocks on the HTTP path.</summary>
public sealed class Harness : IAsyncDisposable
{
    public string Root { get; } = Directory.CreateTempSubdirectory("airbridge-test-").FullName;
    public TestConfig Config { get; } = new();
    public long? FreeSpaceOverride { get; set; }
    public AirBridgeServer Server { get; private set; } = null!;
    public PairingManager Pairing { get; private set; } = null!;
    public SessionStore Sessions { get; private set; } = null!;
    public TransferManager Transfers { get; private set; } = null!;
    public NetworkMonitor Network { get; } = new(TimeSpan.FromMinutes(5));
    public HttpClient Http { get; private set; } = null!;
    public int Port { get; private set; }
    public string Base => $"http://127.0.0.1:{Port}";
    public string Src { get; }

    public Harness() => Src = Directory.CreateDirectory(Path.Combine(Root, "src")).FullName;

    public static async Task<Harness> StartAsync(PairingOptions? pairing = null)
    {
        var h = new Harness();
        h.Config.DownloadDir = Directory.CreateDirectory(Path.Combine(h.Root, "downloads")).FullName;
        h.Config.WebRoot = Directory.CreateDirectory(Path.Combine(h.Root, "web")).FullName;
        h.Config.LegalRoot = Directory.CreateDirectory(Path.Combine(h.Root, "legal")).FullName;
        File.WriteAllText(Path.Combine(h.Config.WebRoot, "index.html"), "<!doctype html><title>AirBridge</title>");
        File.WriteAllText(Path.Combine(h.Config.LegalRoot, "privacy.md"), "# Privacy");
        h.Sessions = new SessionStore(Path.Combine(h.Root, "sessions.json"), () => h.Config.TrustDays, new PlatformDataProtection(h.Root));
        h.Pairing = new PairingManager(pairing);
        h.Transfers = new TransferManager(h.Config, NullLogger.Instance, d => h.FreeSpaceOverride ?? new DriveInfo(Path.GetPathRoot(d)!).AvailableFreeSpace)
        {
            FinishedRetention = TimeSpan.FromMinutes(5),
        };
        h.Server = new AirBridgeServer(h.Config, h.Sessions, h.Pairing, h.Transfers, h.Network, NullLoggerFactory.Instance, [IPAddress.Loopback]);
        h.Port = await h.Server.StartAsync(40000 + Random.Shared.Next(5000));
        h.Http = new HttpClient { BaseAddress = new Uri(h.Base), Timeout = TimeSpan.FromMinutes(5) };
        return h;
    }

    /// <summary>Paired test phones; the "token" the tests pass around is a handle into this map.</summary>
    public Dictionary<string, PhoneClient> Phones { get; } = new();

    /// <summary>Pairs a phone over the real protocol (key exchange, commit/reveal, codes confirmed on both sides) and opens a secure connection.</summary>
    public async Task<(string Token, string DeviceId)> PairAsync(string name = "Test iPhone")
    {
        var phone = await PhoneClient.PairAsync(this, name);
        await phone.OpenAsync();
        var handle = "phone:" + Guid.NewGuid().ToString("N");
        Phones[handle] = phone;
        return (handle, phone.DeviceId);
    }

    public PhoneClient Phone(string token) => Phones[token];

    /// <summary>Plain (unauthenticated) request; with a phone handle, use <see cref="ApiAsync"/>.</summary>
    public HttpRequestMessage Req(HttpMethod m, string url, string? token, object? body = null)
    {
        var r = new HttpRequestMessage(m, url);
        if (token is not null && !Phones.ContainsKey(token)) r.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        if (body is not null) r.Content = JsonContent.Create(body);
        return r;
    }

    public async Task<(HttpStatusCode Status, JsonElement Body)> ApiAsync(HttpMethod m, string url, string? token = null, object? body = null,
        Action<HttpRequestMessage>? tweak = null)
    {
        if (token is not null && Phones.TryGetValue(token, out var phone)) return await phone.ApiAsync(m, url, body, tweak);
        var req = Req(m, url, token, body);
        tweak?.Invoke(req);
        var res = await Http.SendAsync(req);
        var text = await res.Content.ReadAsStringAsync();
        var json = text.Length > 0 && text.TrimStart().StartsWith('{') ? JsonDocument.Parse(text).RootElement.Clone() : default;
        return (res.StatusCode, json);
    }

    public (string Path, string Sha) MakeFile(string name, long size)
    {
        var p = Path.Combine(Src, name);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using (var fs = File.Create(p))
        {
            var buf = new byte[4 * 1024 * 1024];
            for (var left = size; left > 0;)
            {
                var n = (int)Math.Min(left, buf.Length);
                RandomNumberGenerator.Fill(buf.AsSpan(0, n));
                fs.Write(buf, 0, n);
                sha.AppendData(buf, 0, n);
                left -= n;
            }
        }
        return (p, Convert.ToHexStringLower(sha.GetHashAndReset()));
    }

    public static string Sha256Of(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(fs));
    }

    /// <summary>
    /// Uploads a file the way the phone does: encrypted chunks for encrypted transfers, a raw
    /// multipart stream otherwise. Streamed from disk – never buffered whole.
    /// </summary>
    public async Task<(HttpStatusCode Status, JsonElement Body)> UploadAsync(string token, string id, string path, long offset = 0, string name = "f")
    {
        var phone = Phone(token);
        if (Transfers.Get(id) is { Encrypted: true } t) return await phone.UploadEncryptedAsync(id, path, t.Size, offset / E2E.ChunkSize);
        var fs = File.OpenRead(path);
        fs.Position = offset;
        using var form = new MultipartFormDataContent();
        var file = new StreamContent(fs, 256 * 1024);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "file", name);
        return await phone.SendStreamingAsync(HttpMethod.Post, $"/api/transfers/{id}/upload?offset={offset}", form);
    }

    /// <summary>Unencrypted multipart upload, even for an encrypted transfer (to prove it is refused).</summary>
    public async Task<(HttpStatusCode Status, JsonElement Body)> UploadAsyncPlain(string token, string id, string path)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StreamContent(File.OpenRead(path)), "file", "f");
        return await Phone(token).SendStreamingAsync(HttpMethod.Post, $"/api/transfers/{id}/upload?offset=0", form);
    }

    public static async Task WaitForAsync(Func<bool> cond, int timeoutMs = 10_000)
    {
        var start = Environment.TickCount64;
        while (!cond())
        {
            if (Environment.TickCount64 - start > timeoutMs) throw new TimeoutException("WaitFor timed out");
            await Task.Delay(50);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Http?.Dispose();
        await Server.DisposeAsync();
        Pairing.Dispose();
        Transfers.Dispose();
        Network.Dispose();
        for (var i = 0; i < 10; i++)
        {
            try { Directory.Delete(Root, true); break; } catch { await Task.Delay(200); }
        }
    }
}
