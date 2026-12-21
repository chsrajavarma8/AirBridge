using System.Net;
using System.Text;
using System.Text.Json;
using AirBridge.Server.Security;

namespace AirBridge.Tests;

/// <summary>
/// Randomised (seeded, so reproducible) inputs against the parsers, the decryption and the HTTP API.
/// The properties: untrusted input never crashes anything, never yields a 5xx, and never produces
/// a file name that can leave the download folder.
/// </summary>
public sealed class FuzzTests
{
    const int Seed = 20261221;

    static string RandomText(Random r, int max)
    {
        // Mix of path syntax, reserved names, control characters, Unicode and plain letters.
        string[] pieces = ["..", ".", "/", "\\", ":", "::$DATA", "CON", "nul", "COM1", "lpt¹", "*", "?", "\"", "<", ">", "|", "\0", "\u202E",
            " ", "~", "%2e%2e", "C:", "\\\\?\\", "file", "写真", "🎉", "é", "\t", "\n", "a", "b", ".txt", ".exe", "$"];
        var sb = new StringBuilder();
        var n = r.Next(0, max);
        for (var i = 0; i < n; i++)
            sb.Append(r.Next(4) == 0 ? (char)r.Next(0, 0x3000) : pieces[r.Next(pieces.Length)]);
        return sb.ToString();
    }

    [Fact]
    public void FileNames_NeverEscapeTheFolder_OrUseUnsafeNames()
    {
        var r = new Random(Seed);
        var root = Path.Combine(Path.GetTempPath(), "ab-fuzz-root");
        for (var i = 0; i < 20_000; i++)
        {
            var input = RandomText(r, 40);
            var name = FileNames.Sanitize(input);
            Assert.False(string.IsNullOrWhiteSpace(name));
            Assert.DoesNotContain('/', name);
            Assert.DoesNotContain('\\', name);
            Assert.DoesNotContain(':', name); // no drive letters or alternate data streams
            Assert.True(name.IndexOfAny(['<', '>', '"', '|', '?', '*']) < 0);
            Assert.True(name.All(c => c >= 32 && c is < (char)127 or > (char)159));
            Assert.True(name.All(c => c is not ('\u202E' or '\u202D' or '\u2066' or '\u2067' or '\u2068' or '\u2069' or '\u200F' or '\u200E')));
            Assert.NotEqual("..", name);
            Assert.False(name.EndsWith('.') || name.EndsWith(' '));
            Assert.True(Encoding.UTF8.GetByteCount(name) <= 200);
            var stem = name.Split('.')[0];
            Assert.DoesNotMatch("^(?i)(con|prn|aux|nul|com[0-9¹²³]|lpt[0-9¹²³])$", stem);

            var dir = FileNames.SanitizeRelativeDir(input + "/x");
            string full;
            try { full = FileNames.SafeJoin(root, dir ?? "", name); }
            catch (InvalidOperationException) { Assert.Fail($"escaped: input={JsonSerializer.Serialize(input)} dir={JsonSerializer.Serialize(dir)} name={JsonSerializer.Serialize(name)}"); return; }
            Assert.True(full.StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase), $"outside: {JsonSerializer.Serialize(full)} from {JsonSerializer.Serialize(input)}");
        }
    }

    [Fact]
    public void Decryption_RejectsEveryMutation_WithoutThrowing()
    {
        var r = new Random(Seed);
        var key = E2E.RandomBytes(32);
        for (var i = 0; i < 3_000; i++)
        {
            var plain = new byte[r.Next(0, 300)];
            r.NextBytes(plain);
            var ad = Encoding.UTF8.GetBytes("ad" + r.Next());
            var nonce = E2E.ChunkNonce(r.Next());
            var sealedData = E2E.Seal(key, nonce, plain, ad);
            var mutated = (byte[])sealedData.Clone();
            switch (r.Next(4))
            {
                case 0: mutated[r.Next(mutated.Length)] ^= (byte)(1 << r.Next(8)); break;
                case 1: mutated = mutated[..r.Next(mutated.Length)]; break;
                case 2: mutated = [.. mutated, (byte)r.Next(256)]; break;
                default: r.NextBytes(mutated); break;
            }
            Assert.Null(E2E.Open(key, nonce, mutated, ad));
        }
        for (var i = 0; i < 3_000; i++)
        {
            var junk = RandomText(r, 60);
            _ = E2E.FromB64(junk); // never throws
            _ = E2E.FromB64(junk, 32);
        }
    }

    [Fact]
    public async Task Api_GarbageBodies_NeverCauseServerErrors()
    {
        await using var h = await Harness.StartAsync();
        var (token, _) = await h.PairAsync();
        var phone = h.Phone(token);
        var r = new Random(Seed);
        string[] routes = ["/api/transfers/offer", "/api/session/prefs", "/api/transfers/x/verify", "/api/transfers/x/accept", "/api/transfers/x/ticket"];

        for (var i = 0; i < 150; i++)
        {
            var route = routes[r.Next(routes.Length)];
            HttpStatusCode status;
            if (r.Next(2) == 0)
            {
                // Correctly signed, but the envelope itself is garbage.
                var body = new byte[r.Next(0, 400)];
                r.NextBytes(body);
                if (r.Next(2) == 0) body = Encoding.UTF8.GetBytes("{\"v\":2,\"n\":\"" + RandomText(r, 20) + "\",\"c\":\"" + RandomText(r, 40) + "\"}");
                var req = phone.Signed(HttpMethod.Post, route, body, streaming: false);
                status = (await h.Http.SendAsync(req)).StatusCode;
            }
            else
            {
                // A valid envelope around random JSON values.
                object payload = r.Next(5) switch
                {
                    0 => new { files = new[] { new { name = RandomText(r, 30), size = r.NextInt64(-5, long.MaxValue), relativePath = RandomText(r, 30), sha256 = RandomText(r, 70), encrypted = r.Next(2) == 0 } } },
                    1 => new { files = Enumerable.Range(0, r.Next(0, 3)).Select(_ => (object?)null).ToArray() },
                    2 => new { encrypt = RandomText(r, 5) },
                    3 => new { sha256 = r.Next() },
                    _ => JsonSerializer.Deserialize<JsonElement>("[" + r.Next() + "]"),
                };
                status = (await phone.ApiAsync(HttpMethod.Post, route, payload)).Status;
            }
            Assert.True((int)status < 500, $"{route} → {(int)status} on iteration {i}");
        }

        // Unsigned and malformed headers.
        for (var i = 0; i < 50; i++)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, routes[r.Next(routes.Length)]);
            // HTTP headers are ASCII; anything else never reaches the server.
            static string Ascii(string t) => new(t.Where(c => c is > ' ' and < (char)127).ToArray());
            req.Headers.TryAddWithoutValidation("X-AB-Sid", Ascii(RandomText(r, 30)));
            req.Headers.TryAddWithoutValidation("X-AB-Nonce", Ascii(RandomText(r, 30)));
            req.Headers.TryAddWithoutValidation("X-AB-Sig", Ascii(RandomText(r, 60)));
            var res = await h.Http.SendAsync(req);
            Assert.True((int)res.StatusCode is >= 400 and < 500, $"unsigned → {(int)res.StatusCode}");
        }

        // The pairing endpoints with garbage.
        for (var i = 0; i < 60; i++)
        {
            var content = new StringContent(r.Next(2) == 0 ? RandomText(r, 200) : JsonSerializer.Serialize(new { deviceName = RandomText(r, 100), pk = RandomText(r, 50), nonce = RandomText(r, 50), code = RandomText(r, 8) }),
                Encoding.UTF8, "application/json");
            var path = r.Next(3) switch { 0 => "/api/pair/request", 1 => $"/api/pair/{Uri.EscapeDataString(RandomText(r, 10))}/reveal", _ => $"/api/pair/{Uri.EscapeDataString(RandomText(r, 10))}/confirm" };
            var res = await h.Http.PostAsync(path, content);
            Assert.True((int)res.StatusCode < 500, $"{path} → {(int)res.StatusCode}");
        }
    }
}
