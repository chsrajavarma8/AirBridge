using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using AirBridge.Server.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace AirBridge.Server.Transfers;

public enum DuplicateMode { Rename, Ask }

public enum ConflictChoice { KeepBoth, Replace, Skip }

public sealed record ConflictRequest(TransferInfo Transfer, string ExistingPath);

public sealed class TransferException(int status, string message, object? extra = null) : Exception(message)
{
    public int Status { get; } = status;
    public object? Extra { get; } = extra;
}

/// <summary>Live configuration, read on every use so settings changes apply immediately.</summary>
public interface ITransferConfig
{
    string DownloadDir { get; }
    bool SenderFolders { get; }
    DuplicateMode Duplicates { get; }
    bool QuickSave { get; }
    int BufferSize { get; }
}

/// <summary>
/// Owns every transfer in both directions. File data always moves as raw HTTP
/// streams (never base64, never buffered whole); every await on the network or
/// disk is the backpressure. A transfer is reported completed only after a
/// SHA-256 comparison succeeds. Finished transfers are kept only briefly so the
/// UIs can show the outcome – there is no transfer history.
/// </summary>
public sealed class TransferManager : IDisposable
{
    public const string PartialDir = ".airbridge-partial";
    public static readonly TimeSpan ResumeWindow = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan OfferTtl = TimeSpan.FromMinutes(15);
    public const long DiskReserve = 64L * 1024 * 1024;

    sealed class Transfer
    {
        public required string Id;
        public required string BatchId;
        public required TransferDirection Direction;
        public required string DeviceId;
        public required string DeviceName;
        public required string Name;
        public string? RelativePath;
        public long Size;
        public required string Mime;
        public TransferStatus Status;
        public long Bytes;
        public double Speed;
        public double? Eta;
        public string? Sha256;
        public VerifiedBy? VerifiedBy;
        public string? Message;
        public long CreatedAt, UpdatedAt;
        public long? StartedAt, FinishedAt;
        public string? LocalPath;
        public DateTime SourceMtime;
        public string? PartPath;
        public string? ServerSha256;
        public long? ResumeDeadline;
        public CancellationTokenSource? Active;
        public Task Settled = Task.CompletedTask;
        public long SampleAt, SampleBytes;
        /// <summary>File contents travel end-to-end encrypted (ChaCha20-Poly1305 chunks).</summary>
        public bool Encrypted;
        /// <summary>Unencrypted laptop→phone only: one-time-style link for Safari's download manager.</summary>
        public string? Ticket;
        public string? TicketIp;
    }

    readonly Dictionary<string, Transfer> _transfers = new();
    readonly Lock _gate = new();
    readonly ITransferConfig _config;
    readonly ILogger _log;
    readonly Func<string, long> _freeSpace;
    readonly Timer _sweeper;

    public TimeSpan FinishedRetention { get; set; } = TimeSpan.FromSeconds(12);

    /// <summary>Raised with the affected device id (null = all devices).</summary>
    public event Action<string?>? Changed;
    public event Action<IReadOnlyList<TransferInfo>>? Offered;
    public event Action<TransferInfo>? Finished;
    /// <summary>Asked when a received file's name already exists and duplicates are set to "Ask".</summary>
    public Func<ConflictRequest, Task<ConflictChoice>>? ConflictResolver { get; set; }

    public TransferManager(ITransferConfig config, ILogger log, Func<string, long>? freeSpace = null)
    {
        _config = config;
        _log = log;
        _freeSpace = freeSpace ?? DefaultFreeSpace;
        _sweeper = new Timer(_ => Sweep(), null, 2000, 2000);
    }

    static long DefaultFreeSpace(string dir) => new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dir))!).AvailableFreeSpace;

    public static string FormatBytes(double n)
    {
        string[] u = ["B", "KB", "MB", "GB", "TB"];
        var i = 0;
        while (n >= 1024 && i < u.Length - 1) { n /= 1024; i++; }
        return i == 0 ? $"{n:0} B" : $"{n:0.0} {u[i]}";
    }

    // ------------------------------------------------------------------ queries

    public IReadOnlyList<TransferInfo> List()
    {
        lock (_gate) return _transfers.Values.OrderByDescending(t => t.CreatedAt).Select(ToInfo).ToList();
    }

    public IReadOnlyList<TransferInfo> ListForDevice(string deviceId)
    {
        lock (_gate)
            return _transfers.Values.Where(t => t.DeviceId == deviceId).OrderByDescending(t => t.CreatedAt).Select(ToInfo).ToList();
    }

    public TransferInfo? Get(string id)
    {
        lock (_gate) return _transfers.TryGetValue(id, out var t) ? ToInfo(t) : null;
    }

    Transfer ForDevice(string id, string deviceId)
    {
        lock (_gate)
            return _transfers.TryGetValue(id, out var t) && t.DeviceId == deviceId ? t : throw new TransferException(404, "Transfer not found");
    }

    static TransferInfo ToInfo(Transfer t) => new()
    {
        Id = t.Id, BatchId = t.BatchId, Direction = t.Direction, DeviceId = t.DeviceId, DeviceName = t.DeviceName,
        Name = t.Name, RelativePath = t.RelativePath, Size = t.Size, Mime = t.Mime, Status = t.Status, Bytes = t.Bytes,
        Speed = t.Speed, EtaSeconds = t.Eta, Sha256 = t.Sha256, VerifiedBy = t.VerifiedBy, Message = t.Message,
        CreatedAt = t.CreatedAt, UpdatedAt = t.UpdatedAt, StartedAt = t.StartedAt, FinishedAt = t.FinishedAt, LocalPath = t.LocalPath,
        Encrypted = t.Encrypted,
    };

    // ------------------------------------------------------------ state helpers

    void Set(Transfer t, Action<Transfer> patch)
    {
        TransferInfo? finished = null;
        lock (_gate)
        {
            var wasFinished = t.Status.IsFinished();
            patch(t);
            t.UpdatedAt = Clock.Now();
            if (!wasFinished && t.Status.IsFinished())
            {
                t.FinishedAt = Clock.Now();
                t.Speed = 0;
                t.Eta = null;
                t.ResumeDeadline = null;
                finished = ToInfo(t);
            }
        }
        if (finished is not null) Finished?.Invoke(finished);
        Changed?.Invoke(t.DeviceId);
    }

    void Progress(Transfer t, long bytes)
    {
        var emit = false;
        lock (_gate)
        {
            var now = Clock.Now();
            t.Bytes = bytes;
            if (t.SampleAt == 0) { t.SampleAt = now; t.SampleBytes = bytes; }
            else if (now - t.SampleAt >= 400)
            {
                var inst = (bytes - t.SampleBytes) * 1000.0 / (now - t.SampleAt);
                t.Speed = t.Speed > 0 ? t.Speed * 0.6 + inst * 0.4 : inst;
                t.SampleAt = now;
                t.SampleBytes = bytes;
                t.Eta = t.Speed > 0 ? Math.Max(0, Math.Round((t.Size - bytes) / t.Speed)) : null;
                t.UpdatedAt = now;
                emit = true;
            }
        }
        if (emit) Changed?.Invoke(t.DeviceId);
    }

    static void ResetSpeed(Transfer t)
    {
        t.SampleAt = 0;
        t.SampleBytes = 0;
        t.Speed = 0;
        t.Eta = null;
    }

    void Fail(Transfer t, string message)
    {
        _log.LogWarning("Transfer {Id} failed: {Message}", t.Id, message);
        Set(t, x => { x.Status = TransferStatus.Failed; x.Message = message; });
        if (t.Direction == TransferDirection.ToDesktop) _ = RemovePartAsync(t);
    }

    async Task RemovePartAsync(Transfer t)
    {
        try { await t.Settled.ConfigureAwait(false); } catch { }
        if (t.PartPath is null) return;
        for (var i = 0; i < 10; i++)
        {
            try { if (File.Exists(t.PartPath)) File.Delete(t.PartPath); return; }
            catch (IOException) { await Task.Delay(100).ConfigureAwait(false); }
            catch (UnauthorizedAccessException) { await Task.Delay(100).ConfigureAwait(false); }
        }
    }

    Transfer Create(Transfer t)
    {
        t.CreatedAt = t.UpdatedAt = Clock.Now();
        lock (_gate) _transfers[t.Id] = t;
        Changed?.Invoke(t.DeviceId);
        return t;
    }

    // ===================================================== phone -> laptop

    public IReadOnlyList<TransferInfo> OfferFromDevice(SessionRecord device, IReadOnlyList<OfferFile> files)
    {
        var batch = Crypto.RandomId();
        var auto = _config.QuickSave && device.QuickSaveAllowed;
        var created = files.Select(f => Create(new Transfer
        {
            Id = Crypto.RandomId(), BatchId = batch, Direction = TransferDirection.ToDesktop,
            DeviceId = device.Id, DeviceName = device.Name, Name = FileNames.Sanitize(f.Name),
            RelativePath = f.RelativePath, Size = f.Size, Mime = FileNames.MimeFor(f.Name, f.Type),
            Status = TransferStatus.Waiting, Message = auto ? null : "Waiting for you to accept on the laptop", Encrypted = f.Encrypted,
        })).ToList();
        List<TransferInfo> infos;
        lock (_gate) infos = created.Select(ToInfo).ToList();
        Offered?.Invoke(infos);
        if (auto) foreach (var t in created) AcceptIncoming(t.Id);
        return infos;
    }

    public void AcceptIncoming(string id)
    {
        Transfer? t;
        lock (_gate) if (!_transfers.TryGetValue(id, out t) || t.Direction != TransferDirection.ToDesktop || t.Status != TransferStatus.Waiting) return;
        var dir = _config.DownloadDir;
        try
        {
            Directory.CreateDirectory(Path.Combine(dir, PartialDir));
            TryHide(Path.Combine(dir, PartialDir));
            var free = _freeSpace(dir);
            long pending;
            lock (_gate)
                pending = _transfers.Values
                    .Where(o => o != t && o.Direction == TransferDirection.ToDesktop && o.Status is TransferStatus.Connecting or TransferStatus.Transferring)
                    .Sum(o => o.Size - o.Bytes);
            if (free - pending - DiskReserve < t.Size)
            {
                Fail(t, $"Not enough disk space on the laptop: {FormatBytes(t.Size)} needed, {FormatBytes(Math.Max(0, free - pending))} available");
                return;
            }
        }
        catch (Exception e)
        {
            Fail(t, $"Cannot write to the download folder: {e.Message}");
            return;
        }
        t.PartPath = Path.Combine(dir, PartialDir, $"{t.Id}.part");
        Set(t, x => { x.Status = TransferStatus.Connecting; x.Message = null; });
    }

    public void RejectIncoming(string id)
    {
        Transfer? t;
        lock (_gate) if (!_transfers.TryGetValue(id, out t) || t.Direction != TransferDirection.ToDesktop || t.Status != TransferStatus.Waiting) return;
        Set(t, x => { x.Status = TransferStatus.Cancelled; x.Message = "Declined on the laptop"; });
    }

    static void TryHide(string dir)
    {
        try { File.SetAttributes(dir, File.GetAttributes(dir) | FileAttributes.Hidden); } catch { }
    }

    static long PartLength(string? path)
    {
        try { return path is not null && File.Exists(path) ? new FileInfo(path).Length : 0; } catch { return 0; }
    }

    public long ReceivedBytes(string id, string deviceId) => PartLength(ForDevice(id, deviceId).PartPath);

    /// <summary>
    /// Streams one multipart upload into the partial file, resuming at <paramref name="offset"/>
    /// (which must equal the bytes already stored). Responds with the SHA-256 of the file as stored
    /// on disk; the phone confirms it against the hash of the original.
    /// </summary>
    public async Task HandleUploadAsync(HttpContext ctx, string id, string deviceId, long offset)
    {
        var t = ForDevice(id, deviceId);
        if (t.Direction != TransferDirection.ToDesktop) throw new TransferException(400, "Not an upload");
        if (t.Encrypted) throw new TransferException(400, "This transfer is encrypted");
        if (t.Status is not (TransferStatus.Connecting or TransferStatus.Transferring))
            throw new TransferException(409, $"Transfer is {t.Status.ToString().ToLowerInvariant()}", new { status = t.Status });
        if (t.PartPath is null) throw new TransferException(409, "Transfer was not accepted");

        // A new request for the same transfer supersedes a stale one (e.g. after a Wi-Fi blip).
        t.Active?.Cancel();
        try { await t.Settled; } catch { }

        var stored = PartLength(t.PartPath);
        if (offset != 0 && offset != stored) throw new TransferException(409, "Offset mismatch", new { receivedBytes = stored });
        if (offset > t.Size) throw new TransferException(400, "Offset beyond file size");
        var remaining = t.Size - offset;

        var free = SafeFree(_config.DownloadDir);
        if (free - DiskReserve < remaining)
        {
            Fail(t, $"Not enough disk space on the laptop: {FormatBytes(remaining)} needed, {FormatBytes(free)} available");
            throw new TransferException(507, t.Message!);
        }

        if (!MediaTypeHeaderValue.TryParse(ctx.Request.ContentType, out var mediaType) ||
            HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value is not { Length: > 0 and <= 200 } boundary)
            throw new TransferException(400, "Expected multipart/form-data");
        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = null;

        var bufferSize = _config.BufferSize;
        ResetSpeed(t);
        Set(t, x =>
        {
            x.Status = TransferStatus.Transferring;
            x.Bytes = offset;
            x.Message = offset > 0 ? "Resumed after interruption" : null;
            x.StartedAt ??= Clock.Now();
            x.ResumeDeadline = null;
        });

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        var settled = new TaskCompletionSource();
        t.Active = cts;
        t.Settled = settled.Task;
        var tooLarge = false;
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            var reader = new MultipartReader(boundary, ctx.Request.Body) { BodyLengthLimit = null };
            var gotFile = false;
            MultipartSection? section;
            while (!gotFile && (section = await reader.ReadNextSectionAsync(cts.Token)) is not null)
            {
                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var cd) || !cd.IsFileDisposition()) continue;
                gotFile = true;
                await using var file = new FileStream(t.PartPath, offset > 0 ? FileMode.Open : FileMode.Create, FileAccess.Write, FileShare.Read,
                    bufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (offset > 0) { file.SetLength(offset); file.Position = offset; }
                long written = 0;
                int n;
                while ((n = await section.Body.ReadAsync(buffer.AsMemory(0, bufferSize), cts.Token)) > 0)
                {
                    if (written + n > remaining) { tooLarge = true; break; }
                    await file.WriteAsync(buffer.AsMemory(0, n), cts.Token);
                    written += n;
                    Progress(t, offset + written);
                }
                await file.FlushAsync(CancellationToken.None);
            }
            if (!gotFile) throw new TransferException(400, "No file in request");
        }
        catch (Exception e) when (e is not TransferException)
        {
            ArrayPool<byte>.Shared.Return(buffer);
            t.Active = null;
            settled.TrySetResult();
            if (e is IOException io && (io.HResult & 0xFFFF) is 0x70 or 0x27) // ERROR_DISK_FULL / ERROR_HANDLE_DISK_FULL
            {
                Fail(t, "The laptop ran out of disk space during the transfer");
                throw new TransferException(507, "Insufficient storage");
            }
            if (t.Status.IsFinished()) throw new TransferException(409, $"Transfer {t.Status.ToString().ToLowerInvariant()}", new { status = t.Status });
            // Connection dropped: keep the partial file and wait for the phone to resume.
            var got = PartLength(t.PartPath);
            _log.LogInformation("Upload {Id} interrupted at {Bytes} bytes ({Error})", t.Id, got, e.GetType().Name);
            ResetSpeed(t);
            Set(t, x =>
            {
                x.Status = TransferStatus.Connecting;
                x.Bytes = got;
                x.Message = "Connection interrupted – waiting for the device to resume";
                x.ResumeDeadline = Clock.Now() + (long)ResumeWindow.TotalMilliseconds;
            });
            throw new TransferException(409, "Upload interrupted", new { receivedBytes = got });
        }
        ArrayPool<byte>.Shared.Return(buffer);
        t.Active = null;
        settled.TrySetResult();

        if (tooLarge)
        {
            Fail(t, "File is larger than announced; transfer rejected");
            throw new TransferException(413, "File larger than announced");
        }
        var length = PartLength(t.PartPath);
        if (length < t.Size)
        {
            Set(t, x =>
            {
                x.Status = TransferStatus.Connecting;
                x.Bytes = length;
                x.Message = "Upload incomplete – waiting for the device to resume";
                x.ResumeDeadline = Clock.Now() + (long)ResumeWindow.TotalMilliseconds;
            });
            throw new TransferException(409, "Upload incomplete", new { receivedBytes = length });
        }

        // Hash what actually landed on disk, not what we think we wrote.
        ResetSpeed(t);
        Set(t, x => { x.Status = TransferStatus.Verifying; x.Bytes = x.Size; x.Message = "Computing SHA-256 on the laptop"; });
        string serverSha;
        try { serverSha = await Integrity.Sha256FileAsync(t.PartPath, bufferSize, CancellationToken.None); }
        catch (Exception e)
        {
            _log.LogWarning("Transfer {Id}: read-back failed ({Error})", t.Id, e.GetType().Name);
            Fail(t, "Could not read back the received file");
            throw new TransferException(500, "Verification read failed");
        }
        if (t.Status == TransferStatus.Cancelled) throw new TransferException(409, "Transfer cancelled");
        t.ServerSha256 = serverSha;
        Set(t, x =>
        {
            x.Message = "Waiting for the device to confirm the SHA-256";
            x.ResumeDeadline = Clock.Now() + (long)ResumeWindow.TotalMilliseconds;
        });
        await ctx.Response.WriteAsJsonAsync(new { sha256 = serverSha, bytes = length });
    }

    long SafeFree(string dir)
    {
        try { return _freeSpace(dir); } catch { return long.MaxValue / 2; }
    }

    /// <summary>The phone sends the SHA-256 it computed from the original file.</summary>
    public async Task<TransferInfo> VerifyIncomingAsync(string id, string deviceId, string? clientSha)
    {
        var t = ForDevice(id, deviceId);
        if (t.Status != TransferStatus.Verifying || t.ServerSha256 is null || t.PartPath is null)
            throw new TransferException(409, $"Transfer is {t.Status.ToString().ToLowerInvariant()}", new { status = t.Status });
        if (!Crypto.IsSha256Hex(clientSha))
        {
            Fail(t, "Device could not compute the SHA-256 of the original file");
            return Get(id)!;
        }
        if (clientSha != t.ServerSha256)
        {
            Fail(t, "Integrity check failed: SHA-256 mismatch. The damaged file was discarded.");
            return Get(id)!;
        }
        Set(t, x => x.Message = "Saving");
        try
        {
            var finalPath = await FinalizeAsync(t);
            if (finalPath is null)
            {
                await RemovePartAsync(t);
                Set(t, x => { x.Status = TransferStatus.Cancelled; x.Message = "Not saved: a file with this name already exists"; });
            }
            else
            {
                Set(t, x =>
                {
                    x.Status = TransferStatus.Completed;
                    x.Sha256 = clientSha;
                    x.VerifiedBy = Server.VerifiedBy.Device;
                    x.LocalPath = finalPath;
                    x.Name = Path.GetFileName(finalPath);
                    x.Message = null;
                });
                MarkOfTheWeb(finalPath);
                _log.LogInformation("Transfer {Id} received ({Bytes} bytes, {Mode}), SHA-256 verified", t.Id, t.Size, t.Encrypted ? "encrypted" : "unencrypted");
            }
        }
        catch (Exception e)
        {
            _log.LogWarning("Transfer {Id}: saving failed ({Error})", t.Id, e.GetType().Name);
            Fail(t, "Could not save the file on the laptop");
        }
        return Get(id)!;
    }

    /// <summary>
    /// Tags the received file as coming from another computer, so the system treats it like a download.
    /// Windows: Mark of the Web (zone 3) for SmartScreen, Office Protected View and antivirus.
    /// macOS: the quarantine attribute, so Gatekeeper checks apps and scripts before they first open.
    /// </summary>
    static void MarkOfTheWeb(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            try { File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n"); }
            catch { /* not NTFS (e.g. FAT32/exFAT USB drive): no alternate data streams */ }
        }
        else if (OperatingSystem.IsMacOS())
        {
            try { Quarantine.Mark(path); }
            catch { /* file system without extended attributes */ }
        }
    }

    /// <summary>Moves the verified .part file to its final place. Never overwrites silently.</summary>
    async Task<string?> FinalizeAsync(Transfer t)
    {
        var root = _config.DownloadDir;
        var parts = new List<string>();
        if (_config.SenderFolders) parts.Add(FileNames.Sanitize(t.DeviceName));
        if (FileNames.SanitizeRelativeDir(t.RelativePath) is { } sub) parts.Add(sub);
        var dir = parts.Count > 0 ? FileNames.SafeJoin(root, [.. parts]) : Path.GetFullPath(root);
        Directory.CreateDirectory(dir);

        var target = FileNames.SafeJoin(dir, t.Name);
        if (TryReserve(target)) return MoveInto(t, target, overwrite: true);

        if (_config.Duplicates == DuplicateMode.Ask && ConflictResolver is { } ask)
        {
            ConflictChoice choice;
            try { choice = await ask(new ConflictRequest(Get(t.Id)!, target)).WaitAsync(TimeSpan.FromMinutes(2)); }
            catch { choice = ConflictChoice.KeepBoth; } // no answer: keep both, never overwrite silently
            if (choice == ConflictChoice.Skip) return null;
            if (choice == ConflictChoice.Replace) return MoveInto(t, target, overwrite: true);
        }
        for (var n = 1; n < 10_000; n++)
        {
            var candidate = FileNames.SafeJoin(dir, FileNames.Numbered(t.Name, n));
            if (TryReserve(candidate)) return MoveInto(t, candidate, overwrite: true);
        }
        throw new IOException("Could not find a free file name");
    }

    /// <summary>Atomically claims a file name (fails if it exists).</summary>
    static bool TryReserve(string path)
    {
        try
        {
            using var _ = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            return true;
        }
        catch (IOException) when (File.Exists(path) || Directory.Exists(path)) { return false; }
    }

    static string MoveInto(Transfer t, string path, bool overwrite)
    {
        File.Move(t.PartPath!, path, overwrite);
        return path;
    }

    // ===================================================== laptop -> phone

    public IReadOnlyList<TransferInfo> OfferToDevice(SessionRecord device, IReadOnlyList<(string Path, string? RelativePath)> files, bool encrypted = true)
    {
        var batch = Crypto.RandomId();
        var created = new List<Transfer>();
        foreach (var (path, rel) in files)
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) continue;
            created.Add(Create(new Transfer
            {
                Id = Crypto.RandomId(), BatchId = batch, Direction = TransferDirection.ToDevice, DeviceId = device.Id,
                DeviceName = device.Name, Name = fi.Name, RelativePath = rel, Size = fi.Length, Mime = FileNames.MimeFor(fi.Name),
                Status = TransferStatus.Preparing, LocalPath = fi.FullName, SourceMtime = fi.LastWriteTimeUtc,
                Message = "Computing SHA-256", Encrypted = encrypted,
            }));
        }
        // Hash sequentially in the background so offers appear immediately.
        _ = Task.Run(async () =>
        {
            foreach (var t in created)
            {
                if (t.Status != TransferStatus.Preparing) continue;
                using var cts = new CancellationTokenSource();
                t.Active = cts;
                try
                {
                    var sha = await Integrity.Sha256FileAsync(t.LocalPath!, _config.BufferSize, cts.Token, n => Progress(t, n));
                    t.Active = null;
                    if (t.Status != TransferStatus.Preparing) continue;
                    ResetSpeed(t);
                    Set(t, x => { x.Status = TransferStatus.Waiting; x.Sha256 = sha; x.Bytes = 0; x.Message = "Waiting for the device to accept"; });
                    Offered?.Invoke([Get(t.Id)!]);
                }
                catch (Exception e)
                {
                    t.Active = null;
                    if (t.Status == TransferStatus.Preparing) Fail(t, $"Cannot read the file: {e.Message}");
                }
            }
        });
        lock (_gate) return created.Select(ToInfo).ToList();
    }

    public TransferInfo AcceptOutgoing(string id, string deviceId)
    {
        var t = ForDevice(id, deviceId);
        if (t.Direction != TransferDirection.ToDevice) throw new TransferException(400, "Not a download");
        if (t.Status != TransferStatus.Waiting) throw new TransferException(409, $"Transfer is {t.Status.ToString().ToLowerInvariant()}", new { status = t.Status });
        Set(t, x => { x.Status = TransferStatus.Connecting; x.Message = null; });
        return Get(id)!;
    }

    public TransferInfo RejectOutgoing(string id, string deviceId)
    {
        var t = ForDevice(id, deviceId);
        if (t.Direction != TransferDirection.ToDevice) throw new TransferException(400, "Not a download");
        if (!t.Status.IsFinished())
        {
            t.Active?.Cancel();
            Set(t, x => { x.Status = TransferStatus.Cancelled; x.Message = "Declined on the device"; });
        }
        return Get(id)!;
    }

    /// <summary>
    /// Streams the original file. mode "page": the web app hashes and reports back.
    /// mode "direct": Safari's download manager saves it, so the laptop hashes every byte
    /// it sends (plus any skipped prefix on a ranged resume) against the original hash.
    /// Supports a single "Range: bytes=N-".
    /// </summary>
    public async Task HandleDownloadAsync(HttpContext ctx, string id, string deviceId, bool direct)
    {
        var t = ForDevice(id, deviceId);
        if (t.Direction != TransferDirection.ToDevice) throw new TransferException(400, "Not a download");
        if (t.Encrypted) throw new TransferException(400, "This transfer is encrypted");
        if (direct && t.Status == TransferStatus.Waiting) AcceptOutgoing(id, deviceId);
        if (t.Status is not (TransferStatus.Connecting or TransferStatus.Transferring or TransferStatus.Verifying))
            throw new TransferException(409, $"Transfer is {t.Status.ToString().ToLowerInvariant()}", new { status = t.Status });
        if (t.LocalPath is null || t.Sha256 is null) throw new TransferException(409, "File not ready");

        var fi = new FileInfo(t.LocalPath);
        if (!fi.Exists)
        {
            Fail(t, "The original file is no longer available on the laptop");
            throw new TransferException(410, "Source file missing");
        }
        if (fi.Length != t.Size || Math.Abs((fi.LastWriteTimeUtc - t.SourceMtime).TotalMilliseconds) > 2)
        {
            Fail(t, "The original file changed after it was offered; send it again");
            throw new TransferException(409, "Source file changed");
        }

        long start = 0;
        var range = ctx.Request.Headers.Range.ToString();
        if (range.Length > 0)
        {
            var m = System.Text.RegularExpressions.Regex.Match(range.Trim(), @"^bytes=(\d+)-$");
            if (!m.Success || !long.TryParse(m.Groups[1].Value, out start) || start >= t.Size)
            {
                ctx.Response.StatusCode = 416;
                ctx.Response.Headers.ContentRange = $"bytes */{t.Size}";
                return;
            }
        }

        t.Active?.Cancel();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        t.Active = cts;
        var bufferSize = _config.BufferSize;
        IncrementalHash? hash = null;
        if (direct)
        {
            Set(t, x => { x.Status = TransferStatus.Transferring; x.Message = start > 0 ? "Resuming download" : null; x.StartedAt ??= Clock.Now(); });
            hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            if (start > 0) await Integrity.HashRangeAsync(t.LocalPath, 0, start, hash, bufferSize, cts.Token);
        }

        var res = ctx.Response;
        res.StatusCode = start > 0 ? 206 : 200;
        res.ContentType = "application/octet-stream";
        res.ContentLength = t.Size - start;
        res.Headers.AcceptRanges = "bytes";
        res.Headers.ContentDisposition = FileNames.ContentDisposition(t.Name);
        res.Headers["X-Content-SHA256"] = t.Sha256;
        res.Headers.CacheControl = "no-store";
        if (start > 0) res.Headers.ContentRange = $"bytes {start}-{t.Size - 1}/{t.Size}";

        ResetSpeed(t);
        Set(t, x =>
        {
            x.Status = TransferStatus.Transferring;
            x.Bytes = start;
            x.Message = start > 0 ? "Resuming download" : null;
            x.StartedAt ??= Clock.Now();
            x.ResumeDeadline = null;
        });

        long sent = start;
        string? sentSha = null;
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            await using var src = new FileStream(t.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            src.Position = start;
            int n;
            while ((n = await src.ReadAsync(buffer.AsMemory(0, bufferSize), cts.Token)) > 0)
            {
                hash?.AppendData(buffer, 0, n);
                await res.Body.WriteAsync(buffer.AsMemory(0, n), cts.Token);
                sent += n;
                Progress(t, sent);
            }
            await res.Body.FlushAsync(cts.Token);
            if (hash is not null) sentSha = Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException)
        {
            t.Active = null;
            if (t.Status.IsFinished()) return;
            _log.LogInformation("Download {Id} interrupted at {Bytes} bytes ({Error})", t.Id, sent, e.GetType().Name);
            ResetSpeed(t);
            Set(t, x =>
            {
                x.Status = TransferStatus.Connecting;
                x.Message = "Connection interrupted – waiting for the device to resume";
                x.ResumeDeadline = Clock.Now() + (long)ResumeWindow.TotalMilliseconds;
            });
            ctx.Abort();
            return;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            hash?.Dispose();
        }
        t.Active = null;
        if (sent != t.Size)
        {
            Fail(t, $"Sent {sent} of {t.Size} bytes – the file changed while sending");
            return;
        }
        if (direct && sentSha != t.Sha256)
        {
            Fail(t, "Integrity check failed: the bytes sent did not match the original SHA-256");
            return;
        }
        if (direct)
        {
            Set(t, x => { x.Status = TransferStatus.Completed; x.VerifiedBy = Server.VerifiedBy.Desktop; x.Bytes = x.Size; x.Message = "Saved by Safari · bytes verified by the laptop"; });
        }
        else
        {
            Set(t, x =>
            {
                x.Status = TransferStatus.Verifying;
                x.Bytes = x.Size;
                x.Message = "Waiting for the device to confirm the SHA-256";
                x.ResumeDeadline = Clock.Now() + (long)ResumeWindow.TotalMilliseconds;
            });
        }
    }

    /// <summary>The phone reports the SHA-256 of the bytes it received (page mode).</summary>
    public TransferInfo VerifyOutgoing(string id, string deviceId, string? clientSha)
    {
        var t = ForDevice(id, deviceId);
        if (t.Direction != TransferDirection.ToDevice) throw new TransferException(400, "Not a download");
        if (t.Status is not (TransferStatus.Transferring or TransferStatus.Verifying))
            throw new TransferException(409, $"Transfer is {t.Status.ToString().ToLowerInvariant()}", new { status = t.Status });
        if (Crypto.IsSha256Hex(clientSha) && clientSha == t.Sha256)
            Set(t, x => { x.Status = TransferStatus.Completed; x.VerifiedBy = Server.VerifiedBy.Device; x.Bytes = x.Size; x.Message = null; });
        else
            Fail(t, "Integrity check failed on the device: SHA-256 mismatch");
        return Get(id)!;
    }

    // ===================================================== end-to-end encrypted streams

    static async Task<bool> ReadExactlyOrEndAsync(Stream s, Memory<byte> buffer, CancellationToken ct)
    {
        var got = 0;
        while (got < buffer.Length)
        {
            var n = await s.ReadAsync(buffer[got..], ct);
            if (n == 0)
            {
                if (got == 0) return false;
                throw new EndOfStreamException("Truncated frame");
            }
            got += n;
        }
        return true;
    }

    static int PlainChunkLength(long size, long index) =>
        (int)Math.Min(E2E.ChunkSize, size - index * E2E.ChunkSize);

    /// <summary>
    /// Encrypted upload (phone → laptop). The body is a run of frames: [u32 big-endian length]
    /// [ChaCha20-Poly1305 ciphertext+tag]. Each chunk uses a key unique to this request
    /// (HKDF from the connection key and a random salt) and is bound to the transfer, its index and
    /// the "last chunk" flag. A chunk is authenticated before any of it is written; a single
    /// failure stops the transfer and deletes the partial file.
    /// </summary>
    public async Task HandleEncryptedUploadAsync(HttpContext ctx, string id, string deviceId, long firstChunk, byte[] phoneToLaptop, byte[] salt)
    {
        var t = ForDevice(id, deviceId);
        if (t.Direction != TransferDirection.ToDesktop) throw new TransferException(400, "Not an upload");
        if (!t.Encrypted) throw new TransferException(400, "This transfer is not encrypted");
        if (t.Status is not (TransferStatus.Connecting or TransferStatus.Transferring))
            throw new TransferException(409, $"Transfer is {t.Status.ToString().ToLowerInvariant()}", new { status = t.Status });
        if (t.PartPath is null) throw new TransferException(409, "Transfer was not accepted");

        t.Active?.Cancel();
        try { await t.Settled; } catch { }

        var total = E2E.ChunkCount(t.Size);
        var stored = PartLength(t.PartPath);
        if (stored % E2E.ChunkSize != 0 && stored != t.Size)
        {
            // Only whole, authenticated chunks are ever written; anything else is discarded.
            stored = stored / E2E.ChunkSize * E2E.ChunkSize;
            using (var f = new FileStream(t.PartPath, FileMode.Open, FileAccess.Write)) f.SetLength(stored);
        }
        var next = stored / E2E.ChunkSize;
        if (firstChunk != next) throw new TransferException(409, "Offset mismatch", new { receivedBytes = stored });
        if (next >= total && t.Size > 0) throw new TransferException(409, "Upload already complete", new { receivedBytes = stored });

        var remaining = t.Size - stored;
        var free = SafeFree(_config.DownloadDir);
        if (free - DiskReserve < remaining)
        {
            Fail(t, $"Not enough disk space on the laptop: {FormatBytes(remaining)} needed, {FormatBytes(free)} available");
            throw new TransferException(507, t.Message!);
        }
        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = null;

        var key = E2E.FileKey(phoneToLaptop, salt, t.Id);
        ResetSpeed(t);
        Set(t, x =>
        {
            x.Status = TransferStatus.Transferring;
            x.Bytes = stored;
            x.Message = stored > 0 ? "Resumed after interruption" : null;
            x.StartedAt ??= Clock.Now();
            x.ResumeDeadline = null;
        });

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        var settled = new TaskCompletionSource();
        t.Active = cts;
        t.Settled = settled.Task;
        var frame = ArrayPool<byte>.Shared.Rent(E2E.MaxFrame);
        var plain = ArrayPool<byte>.Shared.Rent(E2E.ChunkSize);
        var header = new byte[4];
        string? tamper = null;
        try
        {
            await using var file = new FileStream(t.PartPath, stored > 0 ? FileMode.Open : FileMode.Create, FileAccess.Write, FileShare.Read,
                1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);
            file.SetLength(stored);
            file.Position = stored;
            var body = ctx.Request.Body;
            while (await ReadExactlyOrEndAsync(body, header, cts.Token))
            {
                var len = BinaryPrimitives.ReadUInt32BigEndian(header);
                if (next >= total) { tamper = "More data than the file size announced"; break; }
                var plainLen = PlainChunkLength(t.Size, next);
                if (len != plainLen + E2E.TagSize) { tamper = "An encrypted chunk had the wrong length"; break; }
                if (!await ReadExactlyOrEndAsync(body, frame.AsMemory(0, (int)len), cts.Token)) throw new EndOfStreamException("Truncated frame");
                if (!E2E.TryOpen(key, E2E.ChunkNonce(next), frame.AsSpan(0, (int)len), E2E.ChunkAd(t.Id, next, total), plain.AsSpan(0, plainLen)))
                {
                    tamper = "Encrypted data failed authentication (altered, reordered or wrong key)";
                    break;
                }
                await file.WriteAsync(plain.AsMemory(0, plainLen), cts.Token);
                next++;
                stored += plainLen;
                Progress(t, stored);
            }
            await file.FlushAsync(CancellationToken.None);
        }
        catch (Exception e) when (e is not TransferException)
        {
            t.Active = null;
            settled.TrySetResult();
            if (e is IOException io && (io.HResult & 0xFFFF) is 0x70 or 0x27)
            {
                Fail(t, "The laptop ran out of disk space during the transfer");
                throw new TransferException(507, "Insufficient storage");
            }
            if (t.Status.IsFinished()) throw new TransferException(409, $"Transfer {t.Status.ToString().ToLowerInvariant()}", new { status = t.Status });
            var got = PartLength(t.PartPath) / E2E.ChunkSize * E2E.ChunkSize;
            _log.LogInformation("Encrypted upload {Id} interrupted at {Bytes} bytes ({Error})", t.Id, got, e.GetType().Name);
            ResetSpeed(t);
            Set(t, x =>
            {
                x.Status = TransferStatus.Connecting;
                x.Bytes = got;
                x.Message = "Connection interrupted – waiting for the device to resume";
                x.ResumeDeadline = Clock.Now() + (long)ResumeWindow.TotalMilliseconds;
            });
            throw new TransferException(409, "Upload interrupted", new { receivedBytes = got });
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plain.AsSpan(0, E2E.ChunkSize));
            ArrayPool<byte>.Shared.Return(frame);
            ArrayPool<byte>.Shared.Return(plain);
        }
        t.Active = null;
        settled.TrySetResult();

        if (tamper is not null)
        {
            _log.LogWarning("Encrypted upload {Id} rejected: {Reason}", t.Id, tamper);
            Fail(t, tamper + ". The transfer was stopped and the partial file deleted.");
            throw new TransferException(400, t.Message!, new { reason = "integrity" });
        }
        if (stored < t.Size)
        {
            // A batch ended cleanly at a chunk boundary (Safari can't stream request bodies, so the
            // phone sends several requests). Keep going; give up only if the phone goes quiet.
            Set(t, x => x.ResumeDeadline = Clock.Now() + (long)ResumeWindow.TotalMilliseconds);
            await ctx.Response.WriteAsJsonAsync(new { ok = true, complete = false, receivedBytes = stored });
            return;
        }
        await CompleteUploadAsync(ctx, t);
    }

    /// <summary>After all bytes arrived: hash what is on disk and wait for the phone's SHA-256.</summary>
    async Task CompleteUploadAsync(HttpContext ctx, Transfer t)
    {
        var length = PartLength(t.PartPath);
        if (length < t.Size)
        {
            Set(t, x =>
            {
                x.Status = TransferStatus.Connecting;
                x.Bytes = length;
                x.Message = "Upload incomplete – waiting for the device to resume";
                x.ResumeDeadline = Clock.Now() + (long)ResumeWindow.TotalMilliseconds;
            });
            throw new TransferException(409, "Upload incomplete", new { receivedBytes = length });
        }
        ResetSpeed(t);
        Set(t, x => { x.Status = TransferStatus.Verifying; x.Bytes = x.Size; x.Message = "Computing SHA-256 on the laptop"; });
        string serverSha;
        try { serverSha = await Integrity.Sha256FileAsync(t.PartPath!, _config.BufferSize, CancellationToken.None); }
        catch (Exception e)
        {
            _log.LogWarning("Transfer {Id}: read-back failed ({Error})", t.Id, e.GetType().Name);
            Fail(t, "Could not read back the received file");
            throw new TransferException(500, "Verification read failed");
        }
        if (t.Status == TransferStatus.Cancelled) throw new TransferException(409, "Transfer cancelled");
        t.ServerSha256 = serverSha;
        Set(t, x =>
        {
            x.Message = "Waiting for the device to confirm the SHA-256";
            x.ResumeDeadline = Clock.Now() + (long)ResumeWindow.TotalMilliseconds;
        });
        // The hash itself is not echoed: this response is not wrapped in an encrypted envelope.
        await ctx.Response.WriteAsJsonAsync(new { ok = true, complete = true, bytes = length });
    }

    /// <summary>
    /// Encrypted download (laptop → phone): frames as for uploads, starting at <paramref name="fromChunk"/>
    /// (resume). The phone decrypts, hashes the plaintext and confirms the SHA-256. No file name or
    /// hash is sent in headers.
    /// </summary>
    public async Task HandleEncryptedDownloadAsync(HttpContext ctx, string id, string deviceId, long fromChunk, byte[] laptopToPhone)
    {
        var t = ForDevice(id, deviceId);
        if (t.Direction != TransferDirection.ToDevice) throw new TransferException(400, "Not a download");
        if (!t.Encrypted) throw new TransferException(400, "This transfer is not encrypted");
        if (t.Status is not (TransferStatus.Connecting or TransferStatus.Transferring or TransferStatus.Verifying))
            throw new TransferException(409, $"Transfer is {t.Status.ToString().ToLowerInvariant()}", new { status = t.Status });
        if (t.LocalPath is null || t.Sha256 is null) throw new TransferException(409, "File not ready");
        var fi = new FileInfo(t.LocalPath);
        if (!fi.Exists)
        {
            Fail(t, "The original file is no longer available on the laptop");
            throw new TransferException(410, "Source file missing");
        }
        if (fi.Length != t.Size || Math.Abs((fi.LastWriteTimeUtc - t.SourceMtime).TotalMilliseconds) > 2)
        {
            Fail(t, "The original file changed after it was offered; send it again");
            throw new TransferException(409, "Source file changed");
        }
        var total = E2E.ChunkCount(t.Size);
        if (fromChunk < 0 || fromChunk >= total) throw new TransferException(416, "Invalid chunk");

        var salt = E2E.RandomBytes(32);
        var key = E2E.FileKey(laptopToPhone, salt, t.Id);
        long length = 0;
        for (var i = fromChunk; i < total; i++) length += 4 + PlainChunkLength(t.Size, i) + E2E.TagSize;

        t.Active?.Cancel();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        t.Active = cts;
        var res = ctx.Response;
        res.StatusCode = 200;
        res.ContentType = "application/octet-stream";
        res.ContentLength = length;
        res.Headers.CacheControl = "no-store";
        res.Headers["X-AB-File-Salt"] = E2E.B64(salt);

        ResetSpeed(t);
        var start = fromChunk * E2E.ChunkSize;
        Set(t, x =>
        {
            x.Status = TransferStatus.Transferring;
            x.Bytes = start;
            x.Message = start > 0 ? "Resuming download" : null;
            x.StartedAt ??= Clock.Now();
            x.ResumeDeadline = null;
        });
        var plain = ArrayPool<byte>.Shared.Rent(E2E.ChunkSize);
        var header = new byte[4];
        var sent = start;
        try
        {
            await using var src = new FileStream(t.LocalPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            src.Position = start;
            for (var i = fromChunk; i < total; i++)
            {
                var n = PlainChunkLength(t.Size, i);
                await src.ReadExactlyAsync(plain.AsMemory(0, n), cts.Token);
                var sealedChunk = E2E.Seal(key, E2E.ChunkNonce(i), plain.AsSpan(0, n), E2E.ChunkAd(t.Id, i, total));
                BinaryPrimitives.WriteUInt32BigEndian(header, (uint)sealedChunk.Length);
                await res.Body.WriteAsync(header, cts.Token);
                await res.Body.WriteAsync(sealedChunk, cts.Token);
                sent += n;
                Progress(t, sent);
            }
            await res.Body.FlushAsync(cts.Token);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException or EndOfStreamException)
        {
            t.Active = null;
            if (t.Status.IsFinished()) return;
            _log.LogInformation("Encrypted download {Id} interrupted at {Bytes} bytes ({Error})", t.Id, sent, e.GetType().Name);
            ResetSpeed(t);
            Set(t, x =>
            {
                x.Status = TransferStatus.Connecting;
                x.Message = "Connection interrupted – waiting for the device to resume";
                x.ResumeDeadline = Clock.Now() + (long)ResumeWindow.TotalMilliseconds;
            });
            ctx.Abort();
            return;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plain.AsSpan(0, E2E.ChunkSize));
            ArrayPool<byte>.Shared.Return(plain);
        }
        t.Active = null;
        Set(t, x =>
        {
            x.Status = TransferStatus.Verifying;
            x.Bytes = x.Size;
            x.Message = "Waiting for the device to confirm the SHA-256";
            x.ResumeDeadline = Clock.Now() + (long)ResumeWindow.TotalMilliseconds;
        });
    }

    /// <summary>
    /// Unencrypted laptop → phone only: a random link for Safari's download manager (which cannot
    /// sign requests). It works only from the requesting phone's address and only while the transfer runs.
    /// </summary>
    public string CreateDirectTicket(string id, string deviceId, string ip)
    {
        var t = ForDevice(id, deviceId);
        if (t.Direction != TransferDirection.ToDevice) throw new TransferException(400, "Not a download");
        if (t.Encrypted) throw new TransferException(409, "Encrypted files are decrypted on the phone and cannot use Safari's download manager");
        lock (_gate)
        {
            t.Ticket ??= Crypto.RandomToken(32);
            t.TicketIp = ip;
            return t.Ticket;
        }
    }

    public (string Id, string DeviceId)? ResolveTicket(string? ticket, string ip)
    {
        if (string.IsNullOrEmpty(ticket) || ticket.Length > 100) return null;
        lock (_gate)
        {
            foreach (var t in _transfers.Values)
                if (t.Ticket is not null && Crypto.SafeEquals(t.Ticket, ticket) && t.TicketIp == ip && !t.Status.IsFinished())
                    return (t.Id, t.DeviceId);
        }
        return null;
    }

    // ===================================================== shared

    public bool Cancel(string id, bool byDesktop)
    {
        Transfer? t;
        lock (_gate) if (!_transfers.TryGetValue(id, out t) || t.Status.IsFinished()) return false;
        t.Active?.Cancel();
        Set(t, x => { x.Status = TransferStatus.Cancelled; x.Message = byDesktop ? "Cancelled on the laptop" : "Cancelled on the device"; });
        if (t.Direction == TransferDirection.ToDesktop) _ = RemovePartAsync(t);
        return true;
    }

    public bool CancelForDevice(string id, string deviceId)
    {
        ForDevice(id, deviceId);
        return Cancel(id, byDesktop: false);
    }

    /// <summary>Fails every in-flight transfer (sharing stopped / app exiting).</summary>
    public void AbortAll(string reason) => Abort(reason, null);

    /// <summary>Ends every unfinished transfer of one device (it was disconnected or its session revoked).</summary>
    public void AbortDevice(string deviceId, string reason) => Abort(reason, deviceId);

    void Abort(string reason, string? deviceId)
    {
        List<Transfer> live;
        lock (_gate) live = _transfers.Values.Where(t => !t.Status.IsFinished() && (deviceId is null || t.DeviceId == deviceId)).ToList();
        foreach (var t in live)
        {
            t.Active?.Cancel();
            Fail(t, reason);
        }
    }

    /// <summary>Removes partial files left behind by a crash.</summary>
    public void CleanupPartials()
    {
        var dir = Path.Combine(_config.DownloadDir, PartialDir);
        if (!Directory.Exists(dir)) return;
        HashSet<string> live;
        lock (_gate) live = _transfers.Values.Where(t => t.PartPath is not null).Select(t => Path.GetFileName(t.PartPath!)).ToHashSet();
        foreach (var f in Directory.EnumerateFiles(dir, "*.part"))
            if (!live.Contains(Path.GetFileName(f))) try { File.Delete(f); } catch { }
    }

    void Sweep()
    {
        var now = Clock.Now();
        List<Transfer> all;
        lock (_gate) all = _transfers.Values.ToList();
        var removed = new HashSet<string>();
        foreach (var t in all)
        {
            if (t.Status == TransferStatus.Waiting && now - t.CreatedAt > OfferTtl.TotalMilliseconds)
                Set(t, x => { x.Status = TransferStatus.Cancelled; x.Message = "The offer expired"; });
            else if (t.ResumeDeadline is { } d && d < now && !t.Status.IsFinished())
                Fail(t, t.Status == TransferStatus.Verifying ? "The device never confirmed the SHA-256" : "The device did not reconnect in time");
            else if (t.Status.IsFinished() && t.FinishedAt is { } f && now - f > FinishedRetention.TotalMilliseconds)
            {
                // No history: finished transfers disappear once the UIs have shown the outcome.
                lock (_gate) _transfers.Remove(t.Id);
                removed.Add(t.DeviceId);
            }
        }
        foreach (var d in removed) Changed?.Invoke(d);
    }

    public void Dispose() => _sweeper.Dispose();
}
