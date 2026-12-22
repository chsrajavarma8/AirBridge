using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AirBridge.Server;
using AirBridge.Server.Security;
using AirBridge.Server.Transfers;

namespace AirBridge.Tests;

public sealed class TransferTests : IAsyncLifetime
{
    Harness h = null!;
    string token = "";
    string deviceId = "";

    public async ValueTask InitializeAsync()
    {
        h = await Harness.StartAsync();
        (token, deviceId) = await h.PairAsync();
    }

    public async ValueTask DisposeAsync() => await h.DisposeAsync();

    /// <summary>Encrypted unless <see cref="plainOffers"/> is set (the phone's Encrypt switch).</summary>
    bool plainOffers;

    async Task<List<string>> OfferAsync(params (string Name, long Size, string? Rel)[] files)
    {
        var (status, body) = await h.ApiAsync(HttpMethod.Post, "/api/transfers/offer", token, new
        {
            files = files.Select((f, i) => new { clientId = $"c{i}", name = f.Name, size = f.Size, relativePath = f.Rel, encrypted = !plainOffers }).ToArray(),
        });
        Assert.Equal(HttpStatusCode.Created, status);
        return body.GetProperty("transfers").EnumerateArray().Select(t => t.GetProperty("id").GetString()!).ToList();
    }

    async Task<(string Src, string Sha, TransferInfo Info)> SendToLaptopAsync(string name, long size, string? rel = null, bool accept = true)
    {
        var (src, sha) = h.MakeFile(Guid.NewGuid().ToString("N"), size);
        var id = (await OfferAsync((name, size, rel)))[0];
        if (accept) h.Transfers.AcceptIncoming(id);
        var up = await h.UploadAsync(token, id, src, name: name);
        Assert.Equal(HttpStatusCode.OK, up.Status);
        if (up.Body.TryGetProperty("sha256", out var echoed)) Assert.Equal(sha, echoed.GetString());
        var v = await h.ApiAsync(HttpMethod.Post, $"/api/transfers/{id}/verify", token, new { sha256 = sha });
        Assert.Equal("completed", v.Body.GetProperty("transfer").GetProperty("status").GetString());
        return (src, sha, h.Transfers.Get(id)!);
    }

    // ------------------------------------------------------------ iPhone -> Windows

    [Fact]
    public async Task SmallImage_ArrivesByteIdentical_WithMatchingSha256()
    {
        var (_, sha, info) = await SendToLaptopAsync("IMG_0001.HEIC", 48_123);
        Assert.Equal(Path.Combine(h.Config.DownloadDir, "IMG_0001.HEIC"), info.LocalPath);
        Assert.Equal(48_123, new FileInfo(info.LocalPath!).Length);
        Assert.Equal(sha, Harness.Sha256Of(info.LocalPath!));
        Assert.Equal(VerifiedBy.Device, info.VerifiedBy);
    }

    [Fact]
    public async Task LargeFile_StreamsWithBoundedMemory()
    {
        GC.Collect();
        var before = GC.GetTotalMemory(true);
        var (_, sha, info) = await SendToLaptopAsync("holiday video.MOV", 400L * 1024 * 1024);
        Assert.Equal(sha, Harness.Sha256Of(info.LocalPath!));
        var growth = GC.GetTotalMemory(true) - before;
        Assert.True(growth < 64 * 1024 * 1024, $"Managed heap grew by {growth / 1024 / 1024} MB");
    }

    [Fact]
    public async Task MultipleSimultaneousTransfers()
    {
        var files = Enumerable.Range(0, 5).Select(i => h.MakeFile($"m{i}", 3_000_000 + i * 777)).ToList();
        var ids = await OfferAsync(files.Select((f, i) => ($"doc {i}.pdf", new FileInfo(f.Path).Length, (string?)null)).ToArray());
        foreach (var id in ids) h.Transfers.AcceptIncoming(id);
        var ups = await Task.WhenAll(ids.Select((id, i) => h.UploadAsync(token, id, files[i].Path)));
        Assert.All(ups, u => Assert.Equal(HttpStatusCode.OK, u.Status));
        await Task.WhenAll(ids.Select((id, i) => h.ApiAsync(HttpMethod.Post, $"/api/transfers/{id}/verify", token, new { sha256 = files[i].Sha })));
        for (var i = 0; i < 5; i++) Assert.Equal(files[i].Sha, Harness.Sha256Of(Path.Combine(h.Config.DownloadDir, $"doc {i}.pdf")));
    }

    [Theory]
    [InlineData("Résumé final (v2).pdf")]
    [InlineData("写真 2024 – 東京.jpg")]
    [InlineData("emoji 🎉 party.mp4")]
    [InlineData("తెలుగు ఫైల్.txt")]
    [InlineData("हिंदी दस्तावेज़.docx")]
    public async Task UnicodeAndSpaceNames_ArePreserved(string name)
    {
        var (_, _, info) = await SendToLaptopAsync(name, 1234);
        Assert.Equal(name.Normalize(NormalizationForm.FormC), Path.GetFileName(info.LocalPath));
    }

    [Fact]
    public async Task DuplicateNames_GetNumberedSuffix_NeverOverwrite()
    {
        var a = await SendToLaptopAsync("report.pdf", 100);
        var b = await SendToLaptopAsync("report.pdf", 200);
        var c = await SendToLaptopAsync("report.pdf", 300);
        Assert.Equal("report.pdf", Path.GetFileName(a.Info.LocalPath));
        Assert.Equal("report (1).pdf", Path.GetFileName(b.Info.LocalPath));
        Assert.Equal("report (2).pdf", Path.GetFileName(c.Info.LocalPath));
        Assert.Equal(100, new FileInfo(a.Info.LocalPath!).Length);
    }

    [Fact]
    public async Task AskBeforeOverwrite_Replace_Skip_And_KeepBoth()
    {
        h.Config.Duplicates = DuplicateMode.Ask;
        var first = await SendToLaptopAsync("notes.txt", 100);

        h.Transfers.ConflictResolver = _ => Task.FromResult(ConflictChoice.Replace);
        var replaced = await SendToLaptopAsync("notes.txt", 222);
        Assert.Equal(first.Info.LocalPath, replaced.Info.LocalPath);
        Assert.Equal(222, new FileInfo(first.Info.LocalPath!).Length);

        h.Transfers.ConflictResolver = _ => Task.FromResult(ConflictChoice.KeepBoth);
        var both = await SendToLaptopAsync("notes.txt", 333);
        Assert.Equal("notes (1).txt", Path.GetFileName(both.Info.LocalPath));

        h.Transfers.ConflictResolver = _ => Task.FromResult(ConflictChoice.Skip);
        var (src, sha) = h.MakeFile("skip", 444);
        var id = (await OfferAsync(("notes.txt", 444, null)))[0];
        h.Transfers.AcceptIncoming(id);
        await h.UploadAsync(token, id, src);
        var v = await h.ApiAsync(HttpMethod.Post, $"/api/transfers/{id}/verify", token, new { sha256 = sha });
        Assert.Equal("cancelled", v.Body.GetProperty("transfer").GetProperty("status").GetString());
        Assert.Equal(222, new FileInfo(first.Info.LocalPath!).Length); // untouched
    }

    [Fact]
    public async Task QuickSave_AutoAccepts_IntoSenderFolder()
    {
        h.Config.QuickSave = true;
        h.Config.SenderFolders = true;
        var (src, sha) = h.MakeFile("qs", 5000);
        var id = (await OfferAsync(("quick.jpg", 5000, null)))[0];
        Assert.Equal(TransferStatus.Connecting, h.Transfers.Get(id)!.Status); // no manual accept
        await h.UploadAsync(token, id, src);
        await h.ApiAsync(HttpMethod.Post, $"/api/transfers/{id}/verify", token, new { sha256 = sha });
        var saved = Path.Combine(h.Config.DownloadDir, "Test iPhone", "quick.jpg");
        Assert.Equal(saved, h.Transfers.Get(id)!.LocalPath);
        Assert.Equal(sha, Harness.Sha256Of(saved));
    }

    [Fact]
    public async Task QuickSave_RespectsPerDeviceTrust()
    {
        h.Config.QuickSave = true;
        h.Sessions.SetQuickSaveAllowed(deviceId, false);
        var id = (await OfferAsync(("x.bin", 10, null)))[0];
        Assert.Equal(TransferStatus.Waiting, h.Transfers.Get(id)!.Status);
    }

    [Fact]
    public async Task ShaMismatch_FailsAndDiscardsFile()
    {
        var (src, _) = h.MakeFile("x", 50_000);
        var id = (await OfferAsync(("tampered.bin", 50_000, null)))[0];
        h.Transfers.AcceptIncoming(id);
        await h.UploadAsync(token, id, src);
        var v = await h.ApiAsync(HttpMethod.Post, $"/api/transfers/{id}/verify", token, new { sha256 = new string('f', 64) });
        Assert.Equal("failed", v.Body.GetProperty("transfer").GetProperty("status").GetString());
        Assert.Contains("SHA-256 mismatch", v.Body.GetProperty("transfer").GetProperty("message").GetString());
        Assert.False(File.Exists(Path.Combine(h.Config.DownloadDir, "tampered.bin")));
        await Harness.WaitForAsync(() => !Directory.EnumerateFiles(Path.Combine(h.Config.DownloadDir, TransferManager.PartialDir)).Any());
    }

    [Fact]
    public async Task FileLargerThanAnnounced_IsRejected()
    {
        var (src, _) = h.MakeFile("big", 10_000);
        plainOffers = true; // encrypted uploads are framed per chunk: covered by Encrypted_WrongLengthFrame_IsRejected
        var id = (await OfferAsync(("liar.bin", 5000, null)))[0];
        h.Transfers.AcceptIncoming(id);
        var up = await h.UploadAsync(token, id, src);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, up.Status);
        Assert.Equal(TransferStatus.Failed, h.Transfers.Get(id)!.Status);
    }

    [Fact]
    public async Task InsufficientDiskSpace_IsRefusedBeforeWriting()
    {
        h.FreeSpaceOverride = 10 * 1024 * 1024;
        var id = (await OfferAsync(("huge.zip", 5L * 1024 * 1024 * 1024, null)))[0];
        h.Transfers.AcceptIncoming(id);
        var t = h.Transfers.Get(id)!;
        Assert.Equal(TransferStatus.Failed, t.Status);
        Assert.Contains("Not enough disk space", t.Message);
    }

    [Fact]
    public async Task ConnectionLostMidUpload_ThenResumedFromStoredOffset()
    {
        const long size = 20L * 1024 * 1024;
        var (src, sha) = h.MakeFile("resume", size);
        plainOffers = true;
        var id = (await OfferAsync(("resume.mp4", size, null)))[0];
        h.Transfers.AcceptIncoming(id);

        // Raw socket: send headers + 7 MB of the body, then drop the connection (Wi-Fi loss).
        const string boundary = "----airbridgeTest";
        var head = Encoding.ASCII.GetBytes($"--{boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"resume.mp4\"\r\nContent-Type: application/octet-stream\r\n\r\n");
        using (var tcp = new TcpClient())
        {
            await tcp.ConnectAsync(IPAddress.Loopback, h.Port);
            var ns = tcp.GetStream();
            var signed = h.Phone(token).Signed(HttpMethod.Post, $"/api/transfers/{id}/upload?offset=0", null, streaming: true);
            var auth = string.Concat(signed.Headers.Select(x => $"{x.Key}: {x.Value.Single()}\r\n"));
            var req = $"POST /api/transfers/{id}/upload?offset=0 HTTP/1.1\r\nHost: 127.0.0.1:{h.Port}\r\n{auth}" +
                      $"Content-Type: multipart/form-data; boundary={boundary}\r\nContent-Length: {head.Length + size + 50}\r\n\r\n";
            await ns.WriteAsync(Encoding.ASCII.GetBytes(req));
            await ns.WriteAsync(head);
            await using var fs = File.OpenRead(src);
            var buf = new byte[1024 * 1024];
            for (var i = 0; i < 7; i++) { await fs.ReadExactlyAsync(buf); await ns.WriteAsync(buf); }
            await Task.Delay(500);
            tcp.Client.LingerState = new LingerOption(true, 0); // RST, like a vanished phone
        }
        await Harness.WaitForAsync(() => h.Transfers.Get(id)!.Status == TransferStatus.Connecting);
        Assert.Contains("interrupted", h.Transfers.Get(id)!.Message);

        var st = await h.ApiAsync(HttpMethod.Get, $"/api/transfers/{id}", token);
        var offset = st.Body.GetProperty("receivedBytes").GetInt64();
        Assert.InRange(offset, 1, size - 1);

        var up = await h.UploadAsync(token, id, src, offset);
        Assert.Equal(HttpStatusCode.OK, up.Status);
        Assert.Equal(sha, up.Body.GetProperty("sha256").GetString());
        await h.ApiAsync(HttpMethod.Post, $"/api/transfers/{id}/verify", token, new { sha256 = sha });
        Assert.Equal(sha, Harness.Sha256Of(Path.Combine(h.Config.DownloadDir, "resume.mp4")));
    }

    // ------------------------------------------------------------ encryption

    async Task<(string Src, string Sha, string Id, long Size)> AcceptedEncryptedAsync(long size = 3L * 1024 * 1024 + 123, string name = "enc.bin")
    {
        var (src, sha) = h.MakeFile(Guid.NewGuid().ToString("N"), size);
        var id = (await OfferAsync((name, size, null)))[0];
        Assert.True(h.Transfers.Get(id)!.Encrypted);
        h.Transfers.AcceptIncoming(id);
        return (src, sha, id, size);
    }

    /// <summary>
    /// The server refuses before reading the body; depending on timing the client sees the status
    /// or a reset while it is still sending. Either way nothing may be written.
    /// </summary>
    static async Task AssertRefusedAsync(Func<Task<(HttpStatusCode Status, JsonElement Body)>> send, HttpStatusCode expected)
    {
        try { Assert.Equal(expected, (await send()).Status); }
        catch (HttpRequestException) { }
    }

    void AssertRejectedAndCleaned(string id, (HttpStatusCode Status, JsonElement Body) up, string name = "enc.bin")
    {
        Assert.Equal(HttpStatusCode.BadRequest, up.Status);
        Assert.Equal("integrity", up.Body.GetProperty("reason").GetString());
        Assert.Equal(TransferStatus.Failed, h.Transfers.Get(id)!.Status);
        Assert.False(File.Exists(Path.Combine(h.Config.DownloadDir, name)));
        Assert.False(File.Exists(Path.Combine(h.Config.DownloadDir, TransferManager.PartialDir, id + ".part")));
    }

    [Fact]
    public async Task Encrypted_TamperedChunk_IsRejected_PartialDeleted()
    {
        var (src, _, id, size) = await AcceptedEncryptedAsync();
        var up = await h.Phone(token).UploadEncryptedAsync(id, src, size, 0, tamper: (i, c) => { if (i == 1) c[100] ^= 0x01; return c; });
        AssertRejectedAndCleaned(id, up);
    }

    [Fact]
    public async Task Encrypted_ReorderedChunk_IsRejected()
    {
        var (src, _, id, size) = await AcceptedEncryptedAsync();
        byte[]? first = null;
        var up = await h.Phone(token).UploadEncryptedAsync(id, src, size, 0, tamper: (i, c) =>
        {
            if (i == 0) first = c;
            return i == 1 ? first! : c; // chunk 0 replayed in position 1
        });
        AssertRejectedAndCleaned(id, up);
    }

    [Fact]
    public async Task Encrypted_WrongKey_IsRejected()
    {
        var (src, _, id, size) = await AcceptedEncryptedAsync();
        var wrongKey = E2E.RandomBytes(32);
        var up = await h.Phone(token).UploadEncryptedAsync(id, src, size, 0, tamper: (i, c) =>
        {
            var plain = new byte[c.Length - E2E.TagSize];
            using var fs = File.OpenRead(src);
            fs.Position = i * E2E.ChunkSize;
            fs.ReadExactly(plain);
            return E2E.Seal(wrongKey, E2E.ChunkNonce(i), plain, E2E.ChunkAd(id, i, E2E.ChunkCount(size)));
        });
        AssertRejectedAndCleaned(id, up);
    }

    [Fact]
    public async Task Encrypted_WrongLengthFrame_IsRejected()
    {
        var (src, _, id, size) = await AcceptedEncryptedAsync();
        var up = await h.Phone(token).UploadEncryptedAsync(id, src, size, 0, tamper: (i, c) => i == 2 ? c[..^1] : c);
        AssertRejectedAndCleaned(id, up);
    }

    [Fact]
    public async Task Encrypted_TruncatedUpload_IsNotAccepted_AndResumesByChunk()
    {
        var (src, sha, id, size) = await AcceptedEncryptedAsync();
        // Last chunks withheld (a batch, or a cut connection at a chunk boundary): stored, but the
        // transfer must not complete – the chunk count and "last chunk" flag are authenticated.
        var cut = await h.Phone(token).UploadEncryptedAsync(id, src, size, 0, stopAfterChunk: 1);
        Assert.Equal(HttpStatusCode.OK, cut.Status);
        Assert.False(cut.Body.GetProperty("complete").GetBoolean());
        Assert.Equal(2L * E2E.ChunkSize, cut.Body.GetProperty("receivedBytes").GetInt64());
        Assert.Equal(TransferStatus.Transferring, h.Transfers.Get(id)!.Status);

        // Resuming from a different chunk than stored is refused; from the right one it completes.
        await AssertRefusedAsync(() => h.Phone(token).UploadEncryptedAsync(id, src, size, 0), HttpStatusCode.Conflict);
        var up = await h.Phone(token).UploadEncryptedAsync(id, src, size, 2);
        Assert.Equal(HttpStatusCode.OK, up.Status);
        var v = await h.ApiAsync(HttpMethod.Post, $"/api/transfers/{id}/verify", token, new { sha256 = sha });
        Assert.Equal("completed", v.Body.GetProperty("transfer").GetProperty("status").GetString());
        Assert.Equal(sha, Harness.Sha256Of(Path.Combine(h.Config.DownloadDir, "enc.bin")));
    }

    [Fact]
    public async Task Encrypted_ShaMismatch_FailsAndDeletes()
    {
        var (src, _, id, size) = await AcceptedEncryptedAsync();
        Assert.Equal(HttpStatusCode.OK, (await h.Phone(token).UploadEncryptedAsync(id, src, size, 0)).Status);
        var v = await h.ApiAsync(HttpMethod.Post, $"/api/transfers/{id}/verify", token, new { sha256 = new string('0', 64) });
        Assert.Equal("failed", v.Body.GetProperty("transfer").GetProperty("status").GetString());
        Assert.False(File.Exists(Path.Combine(h.Config.DownloadDir, "enc.bin")));
    }

    [Fact]
    public async Task Encrypted_EmptyFile_RoundTrips()
    {
        var (src, sha, id, size) = await AcceptedEncryptedAsync(0, "empty.txt");
        Assert.Equal(HttpStatusCode.OK, (await h.Phone(token).UploadEncryptedAsync(id, src, size, 0)).Status);
        var v = await h.ApiAsync(HttpMethod.Post, $"/api/transfers/{id}/verify", token, new { sha256 = sha });
        Assert.Equal("completed", v.Body.GetProperty("transfer").GetProperty("status").GetString());
    }

    [Fact]
    public async Task LaptopRequiresEncryption_RefusesPlainOffers()
    {
        h.Config.RequireEncryption = true;
        plainOffers = true;
        var (st, b) = await h.ApiAsync(HttpMethod.Post, "/api/transfers/offer", token, new { files = new[] { new { clientId = "a", name = "a.txt", size = 1L, encrypted = false } } });
        Assert.Equal(HttpStatusCode.Forbidden, st);
        Assert.Equal("encryption-required", b.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task EncryptedTransfer_CannotBeFetchedInPlaintext()
    {
        var (src, _, id, _) = await AcceptedEncryptedAsync();
        await AssertRefusedAsync(() => h.UploadAsyncPlain(token, id, src), HttpStatusCode.BadRequest);
        var (_, _, down) = await OfferFromLaptopAsync(1000);
        await h.ApiAsync(HttpMethod.Post, $"/api/transfers/{down}/accept", token);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.Phone(token).SendStreamingAsync(HttpMethod.Get, $"/api/transfers/{down}/download?mode=page", new ByteArrayContent([]))).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await h.ApiAsync(HttpMethod.Post, $"/api/transfers/{down}/ticket", token)).Status);
    }

    [Fact]
    public async Task ReceivedFiles_AreMarkedAsFromTheInternet()
    {
        var (_, _, info) = await SendToLaptopAsync("motw.exe", 10);
        if (OperatingSystem.IsWindows())
        {
            var zone = File.ReadAllText(info.LocalPath! + ":Zone.Identifier");
            Assert.Contains("ZoneId=3", zone);
        }
        else if (OperatingSystem.IsMacOS())
        {
            var psi = new System.Diagnostics.ProcessStartInfo("xattr") { ArgumentList = { "-p", "com.apple.quarantine", info.LocalPath! }, RedirectStandardOutput = true };
            using var p = System.Diagnostics.Process.Start(psi)!;
            Assert.EndsWith(";AirBridge;", p.StandardOutput.ReadToEnd().Trim());
            p.WaitForExit();
        }
    }

    [Fact]
    public async Task CancelFromLaptop_StopsUpload_AndRemovesPartial()
    {
        const long size = 300L * 1024 * 1024;
        var (src, _) = h.MakeFile("cancel", size);
        var id = (await OfferAsync(("cancel.bin", size, null)))[0];
        h.Transfers.AcceptIncoming(id);
        var upload = h.UploadAsync(token, id, src);
        await Harness.WaitForAsync(() => h.Transfers.Get(id)!.Bytes > 1024 * 1024);
        h.Transfers.Cancel(id, byDesktop: true);
        try { await upload; } catch { }
        Assert.Equal(TransferStatus.Cancelled, h.Transfers.Get(id)!.Status);
        await Harness.WaitForAsync(() => !File.Exists(Path.Combine(h.Config.DownloadDir, TransferManager.PartialDir, id + ".part")));
        Assert.False(File.Exists(Path.Combine(h.Config.DownloadDir, "cancel.bin")));
    }

    [Fact]
    public async Task PathTraversal_StaysInsideDownloadFolder()
    {
        var a = await SendToLaptopAsync("../../evil.txt", 10);
        Assert.Equal(Path.Combine(h.Config.DownloadDir, "evil.txt"), a.Info.LocalPath);
        var b = await SendToLaptopAsync("photo.jpg", 10, "../../../Windows/System32/photo.jpg");
        Assert.Equal(Path.Combine(h.Config.DownloadDir, "Windows", "System32", "photo.jpg"), b.Info.LocalPath);
        var c = await SendToLaptopAsync("CON", 10);
        Assert.Equal("_CON", Path.GetFileName(c.Info.LocalPath));
    }

    [Fact]
    public async Task NoHistory_FinishedTransfersDisappear()
    {
        h.Transfers.FinishedRetention = TimeSpan.FromMilliseconds(300);
        var (_, _, info) = await SendToLaptopAsync("gone.txt", 10);
        await Harness.WaitForAsync(() => h.Transfers.Get(info.Id) is null, 8000);
        Assert.Empty(h.Transfers.List());
        Assert.True(File.Exists(info.LocalPath)); // the file stays, only the record goes
    }

    // ------------------------------------------------------------ Windows -> iPhone

    async Task<(string Src, string Sha, string Id)> OfferFromLaptopAsync(long size, string name = "clip.mov", bool encrypted = true)
    {
        var (src, sha) = h.MakeFile(name, size);
        var id = h.Transfers.OfferToDevice(h.Sessions.Get(deviceId)!, [(src, null)], encrypted)[0].Id;
        await Harness.WaitForAsync(() => h.Transfers.Get(id)!.Status == TransferStatus.Waiting);
        Assert.Equal(sha, h.Transfers.Get(id)!.Sha256);
        return (src, sha, id);
    }

    [Fact]
    public async Task EncryptedDownload_PhoneDecryptsAndVerifiesSha256_AndResumesByChunk()
    {
        const long size = 3L * 1024 * 1024 + 5;
        var (_, sha, id) = await OfferFromLaptopAsync(size, "Ünïcode file.pdf");
        await h.ApiAsync(HttpMethod.Post, $"/api/transfers/{id}/accept", token);
        var out1 = Path.Combine(h.Root, "dl-full");
        var (st, got, bytes) = await h.Phone(token).DownloadEncryptedAsync(id, out1, size);
        Assert.Equal(HttpStatusCode.OK, st);
        Assert.Equal(size, bytes);
        Assert.Equal(sha, got);
        await Harness.WaitForAsync(() => h.Transfers.Get(id)!.Status == TransferStatus.Verifying);

        // Resume from chunk 2 (fresh per-request key), then confirm.
        var out2 = Path.Combine(h.Root, "dl-tail");
        var (st2, _, tail) = await h.Phone(token).DownloadEncryptedAsync(id, out2, size, fromChunk: 2);
        Assert.Equal(HttpStatusCode.OK, st2);
        Assert.Equal(size - 2 * E2E.ChunkSize, tail);
        var v = await h.ApiAsync(HttpMethod.Post, $"/api/transfers/{id}/verify", token, new { sha256 = got });
        Assert.Equal("completed", v.Body.GetProperty("transfer").GetProperty("status").GetString());
        Assert.Equal("device", v.Body.GetProperty("transfer").GetProperty("verifiedBy").GetString());
    }

    [Fact]
    public async Task PlainPageDownload_WhenEncryptionIsOff()
    {
        var (_, sha, id) = await OfferFromLaptopAsync(5_000_000, "Ünïcode file.pdf", encrypted: false);
        await h.ApiAsync(HttpMethod.Post, $"/api/transfers/{id}/accept", token);
        var req = h.Phone(token).Signed(HttpMethod.Get, $"/api/transfers/{id}/download?mode=page", null, streaming: true);
        var res = await h.Http.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Contains("filename*=UTF-8''%C3%9Cn%C3%AFcode%20file.pdf", res.Content.Headers.ContentDisposition!.ToString());
        var got = Convert.ToHexStringLower(SHA256.HashData(await res.Content.ReadAsByteArrayAsync()));
        Assert.Equal(sha, got);
        await Harness.WaitForAsync(() => h.Transfers.Get(id)!.Status == TransferStatus.Verifying);
        var v = await h.ApiAsync(HttpMethod.Post, $"/api/transfers/{id}/verify", token, new { sha256 = got });
        Assert.Equal("completed", v.Body.GetProperty("transfer").GetProperty("status").GetString());
    }

    [Fact]
    public async Task DirectDownloadLink_RangedResume_LaptopVerifies_OnlyFromThePhone()
    {
        const int size = 8_000_000;
        var (src, sha, id) = await OfferFromLaptopAsync(size, encrypted: false);
        var (st, t) = await h.ApiAsync(HttpMethod.Post, $"/api/transfers/{id}/ticket", token);
        Assert.Equal(HttpStatusCode.OK, st);
        var url = t.GetProperty("url").GetString()!;
        Assert.Matches("^/dl/[A-Za-z0-9_-]{40,}$", url);

        // Resume from 3 MB, as Safari's download manager would after a drop.
        const int start = 3_000_000;
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(start, null);
        var res = await h.Http.SendAsync(req);
        Assert.Equal(HttpStatusCode.PartialContent, res.StatusCode);
        var tail = await res.Content.ReadAsByteArrayAsync();
        var full = File.ReadAllBytes(src)[..start].Concat(tail).ToArray();
        Assert.Equal(sha, Convert.ToHexStringLower(SHA256.HashData(full)));
        await Harness.WaitForAsync(() => h.Transfers.Get(id)!.Status == TransferStatus.Completed);
        Assert.Equal(VerifiedBy.Desktop, h.Transfers.Get(id)!.VerifiedBy);

        // Finished: the link stops working.
        Assert.Equal(HttpStatusCode.NotFound, (await h.Http.GetAsync(url)).StatusCode);
        Assert.Null(h.Transfers.ResolveTicket(url[4..], "192.168.1.99"));
    }

    [Fact]
    public async Task ADevice_CannotTouchAnotherDevicesTransfer()
    {
        var (_, _, id) = await OfferFromLaptopAsync(1000);
        var other = await h.PairAsync("Other phone");
        var r = await h.Phone(other.Token).SendStreamingAsync(HttpMethod.Get, $"/api/transfers/{id}/download?mode=enc", new ByteArrayContent([]));
        Assert.Equal(HttpStatusCode.NotFound, r.Status);
        Assert.Equal(HttpStatusCode.NotFound, (await h.ApiAsync(HttpMethod.Post, $"/api/transfers/{id}/ticket", other.Token)).Status);
    }

    // ------------------------------------------------------------ WebSocket + restart

    async Task<JsonElement> ReceiveJsonAsync(ClientWebSocket ws, string type, int timeoutMs = 10_000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        var buf = new byte[1 << 16];
        while (true)
        {
            var ms = new MemoryStream();
            WebSocketReceiveResult r;
            do { r = await ws.ReceiveAsync(buf, cts.Token); ms.Write(buf, 0, r.Count); } while (!r.EndOfMessage);
            if (r.MessageType == WebSocketMessageType.Close) throw new InvalidOperationException($"socket closed before '{type}' arrived");
            var text = Encoding.UTF8.GetString(ms.ToArray());
            var doc = h.Phone(token).OpenSocketMessage(text);
            Assert.NotNull(doc);
            if (doc!.Value.GetProperty("type").GetString() == type) return doc.Value;
        }
    }

    Task<ClientWebSocket> ConnectWsAsync() => h.Phone(token).ConnectSocketAsync(new Uri($"ws://127.0.0.1:{h.Port}/ws"));

    [Fact]
    public async Task WebSocket_IsEncrypted_AndRejectsForgedMessages()
    {
        using var ws = await ConnectWsAsync();
        var buf = new byte[1 << 16];
        var r = await ws.ReceiveAsync(buf, default);
        var raw = Encoding.UTF8.GetString(buf, 0, r.Count);
        Assert.DoesNotContain("Test Laptop", raw); // state snapshot is sealed
        Assert.NotNull(h.Phone(token).OpenSocketMessage(raw));
        Assert.Null(h.Phone(token).OpenSocketMessage(raw)); // replayed counter

        // A forged frame from the phone side closes the socket.
        await ws.SendAsync(Encoding.UTF8.GetBytes("{\"v\":2,\"k\":1,\"n\":\"AAAAAAAAAAAAAAAA\",\"c\":\"AAAAAAAAAAAAAAAAAAAAAA\"}"), WebSocketMessageType.Text, true, default);
        using var cts = new CancellationTokenSource(5000);
        WebSocketReceiveResult last;
        do last = await ws.ReceiveAsync(buf, cts.Token); while (last.MessageType != WebSocketMessageType.Close);
        Assert.Equal(WebSocketMessageType.Close, last.MessageType);
    }

    [Fact]
    public async Task WebSocket_WithBadSignature_IsRefused()
    {
        var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{h.Port}/ws"), default);
        var nonce = E2E.B64(E2E.RandomBytes(16));
        await ws.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { type = "open", sid = h.Phone(token).Sid, nonce, sig = "AAAA" })),
            WebSocketMessageType.Text, true, default);
        var buf = new byte[4096];
        var r = await ws.ReceiveAsync(buf, default);
        Assert.Contains("session:closed", Encoding.UTF8.GetString(buf, 0, r.Count));
    }

    [Fact]
    public async Task WebSocket_DeliversStateSnapshots()
    {
        using var ws = await ConnectWsAsync();
        var state = await ReceiveJsonAsync(ws, "state");
        Assert.Equal(deviceId, state.GetProperty("data").GetProperty("device").GetProperty("id").GetString());
        Assert.Equal("Test Laptop", state.GetProperty("data").GetProperty("desktopName").GetString());
        Assert.True(h.Server.Hub.IsConnected(deviceId));
        await OfferAsync(("live.txt", 5, null));
        var next = await ReceiveJsonAsync(ws, "state");
        Assert.Equal("waiting", next.GetProperty("data").GetProperty("transfers")[0].GetProperty("status").GetString());
    }

    [Fact]
    public async Task ConfirmEveryConnection_ApprovalArrivesWithState()
    {
        h.Config.ConfirmEveryConnection = true;
        Assert.Equal(HttpStatusCode.OK, await h.Phone(token).OpenAsync());
        using var ws = await ConnectWsAsync();
        await ReceiveJsonAsync(ws, "connection:pending"); // the socket is registered and waiting
        var pending = Assert.Single(h.Server.Channels.AwaitingApproval());
        Assert.True(h.Server.Channels.Approve(pending.Sid));
        h.Server.Hub.NotifyApproved(h.Server.Channels.Get(pending.Sid)!);
        await ReceiveJsonAsync(ws, "connection:approved");
        var state = await ReceiveJsonAsync(ws, "state");
        Assert.Equal(deviceId, state.GetProperty("data").GetProperty("device").GetProperty("id").GetString());
    }

    [Fact]
    public async Task ServerRestart_KeepsPairing()
    {
        var port = h.Port;
        await h.Server.RestartAsync(port);
        Assert.Equal(port, h.Server.Port);
        Assert.Equal(HttpStatusCode.OK, await h.Phone(token).OpenAsync()); // pairing survives; a fresh connection is opened
        using var ws = await ConnectWsAsync();
        var state = await ReceiveJsonAsync(ws, "state");
        Assert.Equal(deviceId, state.GetProperty("data").GetProperty("device").GetProperty("id").GetString());
    }

    [Fact]
    public async Task Revoke_EndsAccessImmediately()
    {
        using var ws = await ConnectWsAsync();
        await ReceiveJsonAsync(ws, "state");
        h.Sessions.Revoke(deviceId);
        await ReceiveJsonAsync(ws, "session:revoked");
        var r = await h.ApiAsync(HttpMethod.Get, "/api/transfers", token);
        Assert.Equal(HttpStatusCode.Unauthorized, r.Status);
    }

    [Fact]
    public async Task StopServer_ReleasesThePort()
    {
        var port = h.Port;
        await h.Server.StopAsync();
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start(); // would throw if Kestrel still held the socket
        listener.Stop();
        await h.Server.StartAsync(port);
    }
}
