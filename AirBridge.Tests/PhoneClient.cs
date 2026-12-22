using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AirBridge.Server.Security;

namespace AirBridge.Tests;

/// <summary>
/// A test phone speaking protocol v2 exactly like the iPhone web app (AirBridge.Mobile/src/services/e2e.ts):
/// pairing with key exchange + commit/reveal, an authenticated X25519 handshake per connection,
/// signed requests, encrypted JSON envelopes and encrypted file chunks.
/// </summary>
public sealed class PhoneClient
{
    readonly HttpClient _http;
    public string DeviceId { get; private set; } = "";
    public byte[] Credential { get; private set; } = [];
    public string Sid { get; private set; } = "";
    public bool Approved { get; private set; }
    public byte[] AuthKey { get; private set; } = [];
    public byte[] PhoneToLaptop { get; private set; } = [];
    public byte[] LaptopToPhone { get; private set; } = [];
    /// <summary>Tests can override the address-binding behaviour by sending from a different socket (not possible on loopback).</summary>
    public string? LastNonce { get; private set; }

    PhoneClient(HttpClient http) => _http = http;

    public static PhoneClient FromCredential(HttpClient http, string deviceId, byte[] credential) =>
        new(http) { DeviceId = deviceId, Credential = credential };

    public static async Task<PhoneClient> PairAsync(Harness h, string name)
    {
        var (priv, pub) = E2E.NewKeyPair();
        var r = await h.Http.PostAsJsonAsync("/api/pair/request", new { deviceName = name, pk = E2E.B64(pub) });
        r.EnsureSuccessStatusCode();
        var t = await r.Content.ReadFromJsonAsync<JsonElement>();
        var id = t.GetProperty("id").GetString()!;
        var secret = t.GetProperty("secret").GetString()!;
        var pkL = E2E.FromB64(t.GetProperty("pk").GetString(), 32)!;
        var commit = E2E.FromB64(t.GetProperty("commit").GetString(), 32)!;

        var nP = E2E.RandomBytes(32);
        var rev = new HttpRequestMessage(HttpMethod.Post, $"/api/pair/{id}/reveal") { Content = JsonContent.Create(new { nonce = E2E.B64(nP) }) };
        rev.Headers.Add("X-Pairing-Secret", secret);
        var rr = await h.Http.SendAsync(rev);
        rr.EnsureSuccessStatusCode();
        var nL = E2E.FromB64((await rr.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("nonce").GetString(), 32)!;
        Assert.True(E2E.FixedEquals(commit, E2E.PairCommit(pkL, pub, nL)), "laptop commitment does not open");

        var shared = E2E.Agree(priv, pkL);
        var code = E2E.PairCode(shared, pub, pkL, nP, nL);
        Assert.Equal(code, h.Pairing.Get(id)!.Code); // what the laptop screen shows
        Assert.True(h.Pairing.ConfirmDesktop(id, code).Ok);
        var c = new HttpRequestMessage(HttpMethod.Post, $"/api/pair/{id}/confirm") { Content = JsonContent.Create(new { code }) };
        c.Headers.Add("X-Pairing-Secret", secret);
        (await h.Http.SendAsync(c)).EnsureSuccessStatusCode();
        var s = new HttpRequestMessage(HttpMethod.Get, $"/api/pair/{id}/status");
        s.Headers.Add("X-Pairing-Secret", secret);
        var status = await (await h.Http.SendAsync(s)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(status.TryGetProperty("token", out _));
        return new PhoneClient(h.Http)
        {
            DeviceId = status.GetProperty("deviceId").GetString()!,
            Credential = E2E.DeviceCredential(shared, pub, pkL, nP, nL),
        };
    }

    /// <summary>Opens a new secure connection (fresh X25519 keys, mutual authentication with the credential).</summary>
    public async Task<HttpStatusCode> OpenAsync(byte[]? credentialOverride = null)
    {
        var cred = credentialOverride ?? Credential;
        var (priv, pub) = E2E.NewKeyPair();
        var n = E2E.RandomBytes(16);
        var r = await _http.PostAsJsonAsync("/api/session/open", new
        {
            deviceId = DeviceId, pk = E2E.B64(pub), nonce = E2E.B64(n), mac = E2E.B64(E2E.OpenMac(cred, DeviceId, pub, n)),
        });
        if (!r.IsSuccessStatusCode) return r.StatusCode;
        var o = await r.Content.ReadFromJsonAsync<JsonElement>();
        Sid = o.GetProperty("sid").GetString()!;
        var pkL = E2E.FromB64(o.GetProperty("pk").GetString(), 32)!;
        var nL = E2E.FromB64(o.GetProperty("nonce").GetString(), 16)!;
        var transcript = E2E.Transcript(DeviceId, pub, n, pkL, nL);
        Assert.True(E2E.FixedEquals(E2E.FromB64(o.GetProperty("mac").GetString(), 32), E2E.OpenOkMac(cred, transcript, Sid)), "laptop not authenticated");
        (AuthKey, PhoneToLaptop, LaptopToPhone) = E2E.SessionKeys(E2E.Agree(priv, pkL), cred, transcript);
        Approved = o.GetProperty("approved").GetBoolean();
        return r.StatusCode;
    }

    public HttpRequestMessage Signed(HttpMethod m, string url, byte[]? body, bool streaming, string? nonce = null)
    {
        nonce ??= E2E.B64(E2E.RandomBytes(16));
        LastNonce = nonce;
        var hash = streaming ? "-" : Convert.ToHexStringLower(SHA256.HashData(body ?? []));
        var req = new HttpRequestMessage(m, url);
        req.Headers.Add("X-AB-Sid", Sid);
        req.Headers.Add("X-AB-Nonce", nonce);
        req.Headers.Add("X-AB-Sig", E2E.RequestSignature(AuthKey, m.Method, url, nonce, hash));
        if (body is { Length: > 0 }) req.Content = new ByteArrayContent(body) { Headers = { ContentType = new("application/json") } };
        // Streamed uploads ask first ("Expect: 100-continue"): when the server refuses one (wrong offset,
        // finished transfer) the body is never sent, so the connection is not cut mid-upload. Without it,
        // Linux reports such a refusal to the sender as a broken pipe, which then also hits the next upload.
        if (streaming) req.Headers.ExpectContinue = true;
        return req;
    }

    public byte[] SealRequest(object body, string nonce)
    {
        var n = E2E.RandomBytes(E2E.NonceSize);
        var c = E2E.Seal(PhoneToLaptop, n, JsonSerializer.SerializeToUtf8Bytes(body, AirBridge.Server.Json.Options), E2E.RpcAd(true, Sid, nonce));
        return JsonSerializer.SerializeToUtf8Bytes(new { v = 2, n = E2E.B64(n), c = E2E.B64(c) });
    }

    public JsonElement OpenResponse(string text, string nonce)
    {
        if (text.Length == 0 || !text.TrimStart().StartsWith('{')) return default;
        var env = JsonDocument.Parse(text).RootElement;
        if (!(env.TryGetProperty("v", out var v) && v.GetInt32() == 2 && env.TryGetProperty("c", out _))) return env.Clone();
        var plain = E2E.Open(LaptopToPhone, E2E.FromB64(env.GetProperty("n").GetString(), 12)!, E2E.FromB64(env.GetProperty("c").GetString())!,
            E2E.RpcAd(false, Sid, nonce));
        Assert.NotNull(plain);
        return JsonDocument.Parse(plain!).RootElement.Clone();
    }

    public async Task<(HttpStatusCode Status, JsonElement Body)> ApiAsync(HttpMethod m, string url, object? body = null, Action<HttpRequestMessage>? tweak = null)
    {
        var nonce = E2E.B64(E2E.RandomBytes(16));
        var req = Signed(m, url, body is null ? null : SealRequest(body, nonce), streaming: false, nonce);
        tweak?.Invoke(req);
        var res = await _http.SendAsync(req);
        return (res.StatusCode, OpenResponse(await res.Content.ReadAsStringAsync(), nonce));
    }

    public async Task<(HttpStatusCode Status, JsonElement Body)> SendStreamingAsync(HttpMethod m, string url, HttpContent content)
    {
        var req = Signed(m, url, null, streaming: true);
        req.Content = content;
        var res = await _http.SendAsync(req);
        var text = await res.Content.ReadAsStringAsync();
        return (res.StatusCode, text.StartsWith('{') ? JsonDocument.Parse(text).RootElement.Clone() : default);
    }

    /// <summary>Encrypts a file into frames, chunk by chunk, streaming from disk.</summary>
    public Task<(HttpStatusCode Status, JsonElement Body)> UploadEncryptedAsync(string id, string path, long size, long fromChunk,
        Func<long, byte[], byte[]>? tamper = null, long? stopAfterChunk = null)
    {
        var salt = E2E.RandomBytes(32);
        var key = E2E.FileKey(PhoneToLaptop, salt, id);
        var content = new StreamContent(new EncryptingStream(path, size, id, key, fromChunk, tamper, stopAfterChunk), 1 << 16);
        content.Headers.ContentType = new("application/octet-stream");
        var req = Signed(HttpMethod.Post, $"/api/transfers/{id}/upload?chunk={fromChunk}", null, streaming: true);
        req.Headers.Add("X-AB-File-Salt", E2E.B64(salt));
        req.Content = content;
        return SendAsync(req);
    }

    async Task<(HttpStatusCode, JsonElement)> SendAsync(HttpRequestMessage req)
    {
        var res = await _http.SendAsync(req);
        var text = await res.Content.ReadAsStringAsync();
        return (res.StatusCode, text.StartsWith('{') ? JsonDocument.Parse(text).RootElement.Clone() : default);
    }

    /// <summary>Downloads an encrypted transfer, decrypting and authenticating every chunk; returns the plaintext SHA-256.</summary>
    public async Task<(HttpStatusCode Status, string? Sha256, long Bytes)> DownloadEncryptedAsync(string id, string savePath, long size, long fromChunk = 0)
    {
        var req = Signed(HttpMethod.Get, $"/api/transfers/{id}/download?mode=enc&chunk={fromChunk}", null, streaming: true);
        using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        if (!res.IsSuccessStatusCode) return (res.StatusCode, null, 0);
        Assert.False(res.Content.Headers.Contains("Content-Disposition"));
        var salt = E2E.FromB64(res.Headers.GetValues("X-AB-File-Salt").First(), 32)!;
        var key = E2E.FileKey(LaptopToPhone, salt, id);
        var total = E2E.ChunkCount(size);
        await using var body = await res.Content.ReadAsStreamAsync();
        await using var outFile = File.Create(savePath);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var header = new byte[4];
        long bytes = 0;
        for (var i = fromChunk; i < total; i++)
        {
            await body.ReadExactlyAsync(header);
            var len = (int)BinaryPrimitives.ReadUInt32BigEndian(header);
            var frame = new byte[len];
            await body.ReadExactlyAsync(frame);
            var plain = E2E.Open(key, E2E.ChunkNonce(i), frame, E2E.ChunkAd(id, i, total));
            Assert.NotNull(plain);
            sha.AppendData(plain!);
            await outFile.WriteAsync(plain!);
            bytes += plain!.Length;
        }
        return (res.StatusCode, Convert.ToHexStringLower(sha.GetHashAndReset()), bytes);
    }

    /// <summary>Encrypted frames produced lazily from a file (bounded memory).</summary>
    sealed class EncryptingStream(string path, long size, string id, byte[] key, long fromChunk, Func<long, byte[], byte[]>? tamper, long? stopAfter) : Stream
    {
        readonly FileStream _src = OpenAt(path, fromChunk);
        readonly long _total = E2E.ChunkCount(size);
        long _next = fromChunk;
        byte[] _buf = [];
        int _pos;

        static FileStream OpenAt(string p, long chunk)
        {
            var fs = File.OpenRead(p);
            fs.Position = chunk * E2E.ChunkSize;
            return fs;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos >= _buf.Length)
            {
                if (_next >= _total || (stopAfter is { } s && _next > s)) return 0;
                var n = (int)Math.Min(E2E.ChunkSize, size - _next * E2E.ChunkSize);
                var plain = new byte[n];
                _src.ReadExactly(plain);
                var sealedChunk = E2E.Seal(key, E2E.ChunkNonce(_next), plain, E2E.ChunkAd(id, _next, _total));
                if (tamper is not null) sealedChunk = tamper(_next, sealedChunk);
                _buf = new byte[4 + sealedChunk.Length];
                BinaryPrimitives.WriteUInt32BigEndian(_buf, (uint)sealedChunk.Length);
                sealedChunk.CopyTo(_buf, 4);
                _pos = 0;
                _next++;
            }
            var k = Math.Min(count, _buf.Length - _pos);
            Array.Copy(_buf, _pos, buffer, offset, k);
            _pos += k;
            return k;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _src.Dispose();
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Encrypted WebSocket client (first message "open", then sealed, numbered envelopes).</summary>
    public async Task<System.Net.WebSockets.ClientWebSocket> ConnectSocketAsync(Uri wsUri)
    {
        var ws = new System.Net.WebSockets.ClientWebSocket();
        await ws.ConnectAsync(wsUri, default);
        var nonce = E2E.B64(E2E.RandomBytes(16));
        var sig = E2E.B64(E2E.Hmac(AuthKey, E2E.Utf8("AB-ws-v2\n" + nonce)));
        await ws.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { type = "open", sid = Sid, nonce, sig })),
            System.Net.WebSockets.WebSocketMessageType.Text, true, default);
        return ws;
    }

    long _wsIn;

    /// <summary>Decrypts one server envelope (checks the counter increases).</summary>
    public JsonElement? OpenSocketMessage(string text)
    {
        var env = JsonDocument.Parse(text).RootElement;
        if (!env.TryGetProperty("k", out var k)) return env.Clone(); // plain notice (e.g. session:closed)
        var counter = k.GetInt64();
        if (counter <= _wsIn) return null;
        var plain = E2E.Open(LaptopToPhone, E2E.FromB64(env.GetProperty("n").GetString(), 12)!, E2E.FromB64(env.GetProperty("c").GetString())!,
            E2E.WsAd(true, Sid, counter));
        if (plain is null) return null;
        _wsIn = counter;
        return JsonDocument.Parse(plain).RootElement.Clone();
    }

    long _wsOut;

    public string SealSocketMessage(object message)
    {
        var counter = ++_wsOut;
        var n = E2E.RandomBytes(12);
        var c = E2E.Seal(PhoneToLaptop, n, JsonSerializer.SerializeToUtf8Bytes(message), E2E.WsAd(false, Sid, counter));
        return JsonSerializer.Serialize(new { v = 2, k = counter, n = E2E.B64(n), c = E2E.B64(c) });
    }
}
