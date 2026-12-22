using System.Net;
using System.Net.Sockets;
using System.Text;
using AirBridge.Server;
using AirBridge.Server.Networking;
using AirBridge.Server.Security;

namespace AirBridge.Tests;

public sealed class PairingTests
{
    static Action<HttpRequestMessage> Secret(string s) => r => r.Headers.Add("X-Pairing-Secret", s);

    /// <summary>Phone side of steps 1–2 (key exchange, commit/reveal); returns the code the phone computes.</summary>
    internal static async Task<(string Id, string Secret, string Code)> StartAsync(Harness h, string name = "iPhone")
    {
        var (priv, pub) = E2E.NewKeyPair();
        var (st, t) = await h.ApiAsync(HttpMethod.Post, "/api/pair/request", body: new { deviceName = name, pk = E2E.B64(pub) });
        Assert.Equal(HttpStatusCode.Created, st);
        var id = t.GetProperty("id").GetString()!;
        var secret = t.GetProperty("secret").GetString()!;
        Assert.False(t.TryGetProperty("code", out _)); // the code is never sent
        var pkL = E2E.FromB64(t.GetProperty("pk").GetString(), 32)!;
        var commit = E2E.FromB64(t.GetProperty("commit").GetString(), 32)!;
        var nP = E2E.RandomBytes(32);
        var (rs, r) = await h.ApiAsync(HttpMethod.Post, $"/api/pair/{id}/reveal", body: new { nonce = E2E.B64(nP) }, tweak: Secret(secret));
        Assert.Equal(HttpStatusCode.OK, rs);
        var nL = E2E.FromB64(r.GetProperty("nonce").GetString(), 32)!;
        Assert.True(E2E.FixedEquals(commit, E2E.PairCommit(pkL, pub, nL)));
        return (id, secret, E2E.PairCode(E2E.Agree(priv, pkL), pub, pkL, nP, nL));
    }

    [Fact]
    public async Task PairsOnlyAfterBothSidesConfirm_DeviceIdDeliveredOnce_NoSecretOnTheWire()
    {
        await using var h = await Harness.StartAsync();
        var (id, secret, code) = await StartAsync(h);
        Assert.Matches("^\\d{6}$", code);
        Assert.Equal(code, h.Pairing.Get(id)!.Code); // both screens show the same number

        await h.ApiAsync(HttpMethod.Post, $"/api/pair/{id}/confirm", body: new { code }, tweak: Secret(secret));
        var (_, s) = await h.ApiAsync(HttpMethod.Get, $"/api/pair/{id}/status", tweak: Secret(secret));
        Assert.Equal("pending", s.GetProperty("status").GetString());
        Assert.False(s.TryGetProperty("deviceId", out _));

        Assert.True(h.Pairing.ConfirmDesktop(id, code).Ok);
        var res = await h.Http.SendAsync(Req($"/api/pair/{id}/status", secret));
        Assert.False(res.Headers.Contains("Set-Cookie"));
        var text = await res.Content.ReadAsStringAsync();
        var body = System.Text.Json.JsonDocument.Parse(text).RootElement;
        Assert.Equal("paired", body.GetProperty("status").GetString());
        Assert.False(body.TryGetProperty("token", out _));
        var deviceId = body.GetProperty("deviceId").GetString()!;
        Assert.NotNull(h.Sessions.Get(deviceId));
        Assert.DoesNotContain(h.Sessions.Get(deviceId)!.Credential, text); // the credential never travels

        var (_, again) = await h.ApiAsync(HttpMethod.Get, $"/api/pair/{id}/status", tweak: Secret(secret));
        Assert.False(again.TryGetProperty("deviceId", out _));
    }

    static HttpRequestMessage Req(string url, string secret)
    {
        var r = new HttpRequestMessage(HttpMethod.Get, url);
        r.Headers.Add("X-Pairing-Secret", secret);
        return r;
    }

    [Fact]
    public async Task ManInTheMiddle_GetsADifferentCode()
    {
        await using var h = await Harness.StartAsync();
        // An attacker relays the request but substitutes its own key: the laptop computes the code
        // from the attacker's key, the real phone from the laptop's key – the numbers differ.
        var (privPhone, pubPhone) = E2E.NewKeyPair();
        var (_, pubAttacker) = E2E.NewKeyPair();
        var (_, t) = await h.ApiAsync(HttpMethod.Post, "/api/pair/request", body: new { deviceName = "iPhone", pk = E2E.B64(pubAttacker) });
        var id = t.GetProperty("id").GetString()!;
        var pkL = E2E.FromB64(t.GetProperty("pk").GetString(), 32)!;
        var nP = E2E.RandomBytes(32);
        var (_, r) = await h.ApiAsync(HttpMethod.Post, $"/api/pair/{id}/reveal", body: new { nonce = E2E.B64(nP) },
            tweak: Secret(t.GetProperty("secret").GetString()!));
        var nL = E2E.FromB64(r.GetProperty("nonce").GetString(), 32)!;
        var phoneCode = E2E.PairCode(E2E.Agree(privPhone, pkL), pubPhone, pkL, nP, nL);
        Assert.NotEqual(phoneCode, h.Pairing.Get(id)!.Code);
    }

    [Fact]
    public async Task RevealOnlyOnce_AndBadKeysRejected()
    {
        await using var h = await Harness.StartAsync();
        var (id, secret, _) = await StartAsync(h);
        var (st, _) = await h.ApiAsync(HttpMethod.Post, $"/api/pair/{id}/reveal", body: new { nonce = E2E.B64(E2E.RandomBytes(32)) }, tweak: Secret(secret));
        Assert.Equal(HttpStatusCode.Conflict, st);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.ApiAsync(HttpMethod.Post, "/api/pair/request", body: new { deviceName = "x", pk = "short" })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.ApiAsync(HttpMethod.Post, "/api/pair/request", body: new { deviceName = "x" })).Status);

        // A low-order (all-zero) key is refused at reveal, without an error page.
        var (_, z) = await h.ApiAsync(HttpMethod.Post, "/api/pair/request", body: new { deviceName = "z", pk = E2E.B64(new byte[32]) });
        var (zs, _) = await h.ApiAsync(HttpMethod.Post, $"/api/pair/{z.GetProperty("id").GetString()}/reveal",
            body: new { nonce = E2E.B64(E2E.RandomBytes(32)) }, tweak: Secret(z.GetProperty("secret").GetString()!));
        Assert.Equal(HttpStatusCode.BadRequest, zs);
        var (st2, _) = await h.ApiAsync(HttpMethod.Post, $"/api/pair/{id}/reveal", body: new { nonce = E2E.B64(E2E.RandomBytes(32)) }, tweak: Secret("wrong"));
        Assert.Equal(HttpStatusCode.NotFound, st2);
    }

    [Fact]
    public async Task IncorrectCode_IsRejected_AndLocksAfterFiveAttempts()
    {
        await using var h = await Harness.StartAsync();
        var (id, secret, code) = await StartAsync(h);
        var wrong = code == "000000" ? "111111" : "000000";
        for (var i = 0; i < 4; i++)
        {
            var (st, b) = await h.ApiAsync(HttpMethod.Post, $"/api/pair/{id}/confirm", body: new { code = wrong }, tweak: Secret(secret));
            Assert.Equal(HttpStatusCode.Forbidden, st);
            Assert.Equal("wrong-code", b.GetProperty("reason").GetString());
        }
        var (locked, _) = await h.ApiAsync(HttpMethod.Post, $"/api/pair/{id}/confirm", body: new { code = wrong }, tweak: Secret(secret));
        Assert.Equal((HttpStatusCode)423, locked);
        var (late, _) = await h.ApiAsync(HttpMethod.Post, $"/api/pair/{id}/confirm", body: new { code }, tweak: Secret(secret));
        Assert.Equal(HttpStatusCode.Conflict, late);
        Assert.False(h.Pairing.ConfirmDesktop(id, code).Ok);
    }

    [Fact]
    public async Task ExpiredCode_IsRejected()
    {
        await using var h = await Harness.StartAsync(new PairingOptions(TimeSpan.FromMilliseconds(300), 4, 5));
        var (id, secret, code) = await StartAsync(h);
        await Task.Delay(600);
        var (st, _) = await h.ApiAsync(HttpMethod.Post, $"/api/pair/{id}/confirm", body: new { code }, tweak: Secret(secret));
        Assert.Equal(HttpStatusCode.Gone, st);
    }

    [Fact]
    public async Task NewCode_EndsTheAttempt_AndAsksThePhoneToRestart()
    {
        await using var h = await Harness.StartAsync();
        var (id, secret, code) = await StartAsync(h);
        Assert.True(h.Pairing.Regenerate(id));
        Assert.False(h.Pairing.ConfirmDesktop(id, code).Ok);
        var (_, s) = await h.ApiAsync(HttpMethod.Get, $"/api/pair/{id}/status", tweak: Secret(secret));
        Assert.True(s.GetProperty("restart").GetBoolean());
    }

    [Fact]
    public async Task PairRequests_AreRateLimited()
    {
        await using var h = await Harness.StartAsync();
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 8; i++)
            codes.Add((await h.ApiAsync(HttpMethod.Post, "/api/pair/request", body: new { deviceName = $"d{i}", pk = E2E.B64(E2E.NewKeyPair().Public) })).Status);
        Assert.Contains((HttpStatusCode)429, codes);
    }

    [Fact]
    public async Task PairingCanBeTurnedOff()
    {
        await using var h = await Harness.StartAsync();
        h.Config.PairingEnabled = false;
        var (st, b) = await h.ApiAsync(HttpMethod.Post, "/api/pair/request", body: new { deviceName = "iPhone", pk = E2E.B64(E2E.NewKeyPair().Public) });
        Assert.Equal(HttpStatusCode.Forbidden, st);
        Assert.Equal("pairing-disabled", b.GetProperty("reason").GetString());
    }

    [Fact]
    public void Codes_AreUniformSixDigitStrings()
    {
        var seen = new HashSet<string>();
        var (priv, pub) = E2E.NewKeyPair();
        var (_, pub2) = E2E.NewKeyPair();
        var shared = E2E.Agree(priv, pub2);
        for (var i = 0; i < 2000; i++)
        {
            var c = E2E.PairCode(shared, pub, pub2, E2E.RandomBytes(32), E2E.RandomBytes(32));
            Assert.Matches("^\\d{6}$", c);
            seen.Add(c);
        }
        Assert.True(seen.Count > 1990);
    }
}

public sealed class AccessTests
{
    [Fact]
    public async Task ApiWithoutValidConnection_IsRejected()
    {
        await using var h = await Harness.StartAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.ApiAsync(HttpMethod.Get, "/api/transfers")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.ApiAsync(HttpMethod.Get, "/api/transfers", new string('x', 43))).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.ApiAsync(HttpMethod.Post, "/api/transfers/offer", body: new { files = Array.Empty<object>() })).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.ApiAsync(HttpMethod.Get, "/api/session")).Status);
    }

    [Fact]
    public async Task Handshake_NeedsTheDeviceCredential()
    {
        await using var h = await Harness.StartAsync();
        var (token, deviceId) = await h.PairAsync();
        var phone = h.Phone(token);
        var thief = PhoneClient.FromCredential(h.Http, deviceId, E2E.RandomBytes(32));
        Assert.Equal(HttpStatusCode.Unauthorized, await thief.OpenAsync());
        var stranger = PhoneClient.FromCredential(h.Http, "nope", phone.Credential);
        Assert.Equal(HttpStatusCode.Unauthorized, await stranger.OpenAsync());
        Assert.Equal(HttpStatusCode.OK, await phone.OpenAsync());
        Assert.Equal(HttpStatusCode.OK, (await h.ApiAsync(HttpMethod.Get, "/api/transfers", token)).Status);
    }

    [Fact]
    public async Task Requests_MustBeSigned_AndCannotBeReplayed()
    {
        await using var h = await Harness.StartAsync();
        var (token, _) = await h.PairAsync();
        var phone = h.Phone(token);

        // Tampered signature.
        var (bad, _) = await h.ApiAsync(HttpMethod.Get, "/api/transfers", token, tweak: r =>
        {
            r.Headers.Remove("X-AB-Sig");
            r.Headers.Add("X-AB-Sig", E2E.B64(E2E.RandomBytes(32)));
        });
        Assert.Equal(HttpStatusCode.Unauthorized, bad);

        // A signature for a different path.
        var (moved, _) = await h.ApiAsync(HttpMethod.Get, "/api/session", token, tweak: r => r.RequestUri = new Uri("/api/transfers", UriKind.Relative));
        Assert.Equal(HttpStatusCode.Unauthorized, moved);

        // Exact replay of a valid request.
        var nonce = E2E.B64(E2E.RandomBytes(16));
        Assert.Equal(HttpStatusCode.OK, (await h.Http.SendAsync(phone.Signed(HttpMethod.Get, "/api/transfers", null, false, nonce))).StatusCode);
        var replay = await h.Http.SendAsync(phone.Signed(HttpMethod.Get, "/api/transfers", null, false, nonce));
        Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
    }

    [Fact]
    public async Task Bodies_AreEncrypted_AndTamperingIsDetected()
    {
        await using var h = await Harness.StartAsync();
        var (token, _) = await h.PairAsync();
        var phone = h.Phone(token);
        var offer = new { files = new[] { new { clientId = "a", name = "Secret plans.pdf", size = 10L, encrypted = true } } };

        // Plain JSON (not an envelope) is refused.
        var nonce = E2E.B64(E2E.RandomBytes(16));
        var plain = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(offer);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.Http.SendAsync(phone.Signed(HttpMethod.Post, "/api/transfers/offer", plain, false, nonce))).StatusCode);

        // Envelope with one flipped ciphertext byte (re-signed, so only the encryption can catch it).
        nonce = E2E.B64(E2E.RandomBytes(16));
        var env = System.Text.Json.JsonDocument.Parse(phone.SealRequest(offer, nonce)).RootElement;
        var c = E2E.FromB64(env.GetProperty("c").GetString())!;
        c[3] ^= 1;
        var tampered = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { v = 2, n = env.GetProperty("n").GetString(), c = E2E.B64(c) });
        Assert.Equal(HttpStatusCode.BadRequest, (await h.Http.SendAsync(phone.Signed(HttpMethod.Post, "/api/transfers/offer", tampered, false, nonce))).StatusCode);

        // The genuine request works, and neither direction carries the file name in the clear.
        nonce = E2E.B64(E2E.RandomBytes(16));
        var sealedBody = phone.SealRequest(offer, nonce);
        Assert.DoesNotContain("Secret plans", Encoding.UTF8.GetString(sealedBody));
        var res = await h.Http.SendAsync(phone.Signed(HttpMethod.Post, "/api/transfers/offer", sealedBody, false, nonce));
        var text = await res.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        Assert.DoesNotContain("Secret plans", text);
        Assert.Equal("Secret plans.pdf", phone.OpenResponse(text, nonce).GetProperty("transfers")[0].GetProperty("name").GetString());
    }

    [Fact]
    public async Task ConnectionsAreBoundToThePhonesAddress()
    {
        await using var h = await Harness.StartAsync();
        var (token, deviceId) = await h.PairAsync();
        var phone = h.Phone(token);
        // Pretend the phone was paired from another address: a new connection from here is refused.
        var rec = h.Sessions.Get(deviceId)!;
        rec.PairedIp = "192.168.50.7";
        Assert.Equal(HttpStatusCode.Unauthorized, await phone.OpenAsync());
        h.Config.BindToPairedAddress = false;
        Assert.Equal(HttpStatusCode.OK, await phone.OpenAsync());
    }

    [Fact]
    public async Task ForgetDevice_EndsItsConnections_AndWipesKeys()
    {
        await using var h = await Harness.StartAsync();
        var (token, deviceId) = await h.PairAsync();
        var chan = h.Server.Channels.ForDevice(deviceId).Single();
        h.Sessions.Revoke(deviceId);
        Assert.True(chan.Closed);
        Assert.All(chan.PhoneToLaptop, b => Assert.Equal(0, b));
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.ApiAsync(HttpMethod.Get, "/api/transfers", token)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, await h.Phone(token).OpenAsync());
    }

    [Fact]
    public async Task IdleConnections_Expire()
    {
        await using var h = await Harness.StartAsync();
        h.Config.IdleTimeout = TimeSpan.FromMilliseconds(200);
        var (token, _) = await h.PairAsync();
        await Task.Delay(300);
        h.Server.Channels.SweepNow();
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.ApiAsync(HttpMethod.Get, "/api/transfers", token)).Status);
        Assert.Equal(HttpStatusCode.OK, await h.Phone(token).OpenAsync()); // a paired phone just reconnects
    }

    [Fact]
    public async Task ExpiredTrust_RequiresPairingAgain()
    {
        await using var h = await Harness.StartAsync();
        var (token, deviceId) = await h.PairAsync();
        h.Sessions.Get(deviceId)!.ExpiresAt = Clock.Now() - 1;
        Assert.Equal(HttpStatusCode.Unauthorized, await h.Phone(token).OpenAsync());
    }

    [Fact]
    public async Task ConfirmEveryConnection_HoldsRequestsUntilApproved()
    {
        await using var h = await Harness.StartAsync();
        var (token, deviceId) = await h.PairAsync();
        h.Config.ConfirmEveryConnection = true;
        var phone = h.Phone(token);
        await phone.OpenAsync();
        Assert.False(phone.Approved);
        var (st, b) = await h.ApiAsync(HttpMethod.Get, "/api/transfers", token);
        Assert.Equal(HttpStatusCode.Forbidden, st);
        Assert.Equal("awaiting-approval", b.GetProperty("reason").GetString());
        var pending = Assert.Single(h.Server.Channels.AwaitingApproval());
        Assert.True(h.Server.Channels.Approve(pending.Sid));
        Assert.Equal(HttpStatusCode.OK, (await h.ApiAsync(HttpMethod.Get, "/api/transfers", token)).Status);
    }

    [Fact]
    public async Task StopSharing_EndsEverything()
    {
        await using var h = await Harness.StartAsync();
        var (token, deviceId) = await h.PairAsync();
        var chan = h.Server.Channels.ForDevice(deviceId).Single();
        await h.Server.StopSharingAsync();
        Assert.False(h.Server.Running);
        Assert.True(chan.Closed);
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => h.Http.GetAsync("/api/health"));
    }

    [Fact]
    public async Task ForeignHost_CrossOrigin_AndCrossSite_AreBlocked()
    {
        await using var h = await Harness.StartAsync();
        var (token, _) = await h.PairAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await h.ApiAsync(HttpMethod.Get, "/api/transfers", token, tweak: r => r.Headers.Add("Origin", "http://evil.example"))).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.ApiAsync(HttpMethod.Get, "/api/health", tweak: r => r.Headers.Add("Sec-Fetch-Site", "cross-site"))).Status);
        Assert.Equal(HttpStatusCode.OK, (await h.ApiAsync(HttpMethod.Get, "/api/transfers", token, tweak: r => r.Headers.Add("Origin", h.Base))).Status);

        // DNS rebinding: a request that arrives with someone else's Host header.
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, h.Port);
        var ns = tcp.GetStream();
        await ns.WriteAsync(Encoding.ASCII.GetBytes("GET /api/health HTTP/1.1\r\nHost: evil.example\r\nConnection: close\r\n\r\n"));
        var resp = await new StreamReader(ns).ReadToEndAsync();
        Assert.StartsWith("HTTP/1.1 403", resp);
    }

    [Fact]
    public async Task NeverServesArbitraryFiles()
    {
        await using var h = await Harness.StartAsync();
        foreach (var p in new[] { "/index.html", "/../sessions.json", "/assets/../index.html", "/api/../../Windows/win.ini", "/sessions.json", "/legal/../sessions.json", "/legal/secret.md", "/dl/abc", "/dl/../sessions.json" })
            Assert.NotEqual(HttpStatusCode.OK, (await h.ApiAsync(HttpMethod.Get, p)).Status);
        Assert.Equal(HttpStatusCode.OK, (await h.ApiAsync(HttpMethod.Get, "/")).Status);
        Assert.Equal(HttpStatusCode.OK, (await h.ApiAsync(HttpMethod.Get, "/legal/privacy.md")).Status);
    }

    [Fact]
    public async Task ValidatesRequestBodies()
    {
        await using var h = await Harness.StartAsync();
        var (token, _) = await h.PairAsync();
        object[] bad =
        [
            new { files = Array.Empty<object>() },
            new { files = new[] { new { clientId = "a", name = "", size = 1L } } },
            new { files = new[] { new { clientId = "a", name = "a", size = -1L } } },
            new { files = "nope" },
        ];
        foreach (var b in bad) Assert.Equal(HttpStatusCode.BadRequest, (await h.ApiAsync(HttpMethod.Post, "/api/transfers/offer", token, b)).Status);
    }

    [Fact]
    public async Task OversizeJson_IsRejected()
    {
        await using var h = await Harness.StartAsync();
        var (token, _) = await h.PairAsync();
        try
        {
            var (st, _) = await h.ApiAsync(HttpMethod.Post, "/api/transfers/offer", token, new { pad = new string('a', 2 * 1024 * 1024) });
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, st);
        }
        catch (HttpRequestException e) when (e.InnerException is IOException)
        {
            // The server answered 413 and closed the connection while the client was still sending
            // (Linux reports this to the sender as a broken pipe). The body was refused either way.
        }
        using var fresh = new HttpClient { BaseAddress = h.Http.BaseAddress }; // the refused connection is closed; check on a new one
        Assert.True((await fresh.GetAsync("/api/health")).IsSuccessStatusCode);
    }

    [Fact]
    public async Task SecurityHeaders_ArePresent()
    {
        await using var h = await Harness.StartAsync();
        var res = await h.Http.GetAsync("/");
        Assert.Equal("nosniff", res.Headers.GetValues("X-Content-Type-Options").Single());
        var csp = res.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("frame-ancestors 'none'", csp);
        Assert.Contains("object-src 'none'", csp);
        Assert.Equal("no-referrer", res.Headers.GetValues("Referrer-Policy").Single());
    }
}

public sealed class UnitTests
{
    [Fact]
    public void FileNames_StartingWithDots_AreAllowed_ButTraversalIsNot()
    {
        var root = Path.Combine(Path.GetTempPath(), "ab-root");
        Assert.EndsWith("..notes.txt", FileNames.SafeJoin(root, FileNames.Sanitize("..notes.txt")));
        Assert.Throws<InvalidOperationException>(() => FileNames.SafeJoin(root, "..", "x.txt"));
        Assert.Throws<InvalidOperationException>(() => FileNames.SafeJoin(root + "-evil", "..", "ab-root-evil2", "x"));
        Assert.Throws<InvalidOperationException>(() => FileNames.SafeJoin(root, "..", "ab-root-other", "x.txt")); // sibling with the same prefix
    }

    [Fact]
    public void FileNames_DropInvisibleDirectionOverrides()
    {
        Assert.Equal("invoicetxt.exe", FileNames.Sanitize("invoice\u202Etxt.exe"));
        Assert.Equal("a_b", FileNames.Sanitize("a\u0085b"));
    }

    [Theory]
    [InlineData("My Photo 1.HEIC", "My Photo 1.HEIC")]
    [InlineData("写真.jpg", "写真.jpg")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData("..\\..\\win.ini", "win.ini")]
    [InlineData("a<b>c:d\"e|f?g*h.txt", "a_b_c_d_e_f_g_h.txt")]
    [InlineData("trailing. . ", "trailing")]
    [InlineData("NUL.txt", "_NUL.txt")]
    [InlineData("..", "file")]
    [InlineData("", "file")]
    public void Sanitize_KeepsNamesSafeButFaithful(string input, string expected) => Assert.Equal(expected, FileNames.Sanitize(input));

    [Fact]
    public void Sanitize_TruncatesLongNames_KeepingExtension()
    {
        var s = FileNames.Sanitize(new string('é', 300) + ".pdf");
        Assert.EndsWith(".pdf", s);
        Assert.True(Encoding.UTF8.GetByteCount(s) <= 200);
    }

    [Fact]
    public void RelativeDirs_AndSafeJoin()
    {
        Assert.Equal(Path.Combine("a", "b"), FileNames.SanitizeRelativeDir("../../a/./b/file.txt"));
        Assert.Null(FileNames.SanitizeRelativeDir("file.txt"));
        var root = Path.Combine(Path.GetTempPath(), "base");
        Assert.Throws<InvalidOperationException>(() => FileNames.SafeJoin(root, "../x"));
        Assert.Throws<InvalidOperationException>(() => FileNames.SafeJoin(root, Path.Combine("..", "x")));
        if (OperatingSystem.IsWindows()) Assert.Throws<InvalidOperationException>(() => FileNames.SafeJoin(@"C:\base", @"..\x"));
        // Elsewhere "\" is an ordinary character, not a separator; names from phones never contain one anyway.
        else Assert.Equal(Path.Combine(root, "..\\x"), FileNames.SafeJoin(root, "..\\x"));
    }

    [Theory]
    [InlineData("192.168.1.5", true)] [InlineData("10.0.0.2", true)] [InlineData("172.16.4.4", true)] [InlineData("172.31.255.1", true)]
    [InlineData("127.0.0.1", true)] [InlineData("::1", true)] [InlineData("::ffff:192.168.0.3", true)] [InlineData("fe80::1", true)] [InlineData("fd00::5", true)]
    [InlineData("8.8.8.8", false)] [InlineData("172.32.0.1", false)] [InlineData("100.64.0.1", false)] [InlineData("2001:4860::1", false)] [InlineData("garbage", false)]
    public void LanAddressClassification(string ip, bool lan) => Assert.Equal(lan, LanAddress.IsLan(ip));

    [Fact]
    public void Interfaces_PreferWifi_AndDetectOtherSubnets()
    {
        var list = NetworkMonitor.Sort([
            new LanInterface("vEthernet (WSL)", "Hyper-V", "172.20.0.1", "255.255.240.0", InterfaceKind.Virtual),
            new LanInterface("Wi-Fi", "Intel Wi-Fi", "192.168.1.5", "255.255.255.0", InterfaceKind.Wifi),
        ]);
        Assert.Equal("Wi-Fi", list[0].Name);
        Assert.True(NetworkMonitor.IsInLocalSubnet("192.168.1.77", list));
        Assert.False(NetworkMonitor.IsInLocalSubnet("192.168.2.77", list));
    }

    [Fact]
    public void ContentDisposition_IsRfc6266()
    {
        Assert.Equal("attachment; filename=\"a b.pdf\"; filename*=UTF-8''a%20b.pdf", FileNames.ContentDisposition("a b.pdf"));
        Assert.Contains("filename*=UTF-8''%E5%86%99%E7%9C%9F.jpg", FileNames.ContentDisposition("写真.jpg"));
    }

    [Fact]
    public void Pin_IsHashedAndChecked_WithLockout()
    {
        var stored = PinProtector.Hash("4821");
        Assert.DoesNotContain("4821", stored);
        Assert.True(PinProtector.Matches("4821", stored));
        Assert.False(PinProtector.Matches("4822", stored));
        var p = new PinProtector();
        for (var i = 0; i < 5; i++) Assert.False(p.Check("0000", stored));
        Assert.True(p.LockoutRemaining > TimeSpan.Zero);
        Assert.False(p.Check("4821", stored)); // locked even with the right PIN
        Assert.False(PinProtector.IsValidPin("12a4"));
        Assert.True(PinProtector.IsValidPin("123456"));
    }
}
