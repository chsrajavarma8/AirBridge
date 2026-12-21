using System.Text.Json;
using System.Text.Json.Serialization;

namespace AirBridge.Server;

// Wire models shared with the phone web app (AirBridge.Mobile/src/types/api.ts).
// Property and enum names are serialized exactly as the TypeScript types expect.

[JsonConverter(typeof(JsonStringEnumConverter<TransferStatus>))]
public enum TransferStatus
{
    [JsonStringEnumMemberName("waiting")] Waiting,
    [JsonStringEnumMemberName("connecting")] Connecting,
    [JsonStringEnumMemberName("preparing")] Preparing,
    [JsonStringEnumMemberName("transferring")] Transferring,
    [JsonStringEnumMemberName("verifying")] Verifying,
    [JsonStringEnumMemberName("completed")] Completed,
    [JsonStringEnumMemberName("failed")] Failed,
    [JsonStringEnumMemberName("cancelled")] Cancelled,
}

[JsonConverter(typeof(JsonStringEnumConverter<TransferDirection>))]
public enum TransferDirection
{
    /// <summary>Phone uploads to the laptop.</summary>
    [JsonStringEnumMemberName("to-desktop")] ToDesktop,
    /// <summary>Laptop sends to the phone.</summary>
    [JsonStringEnumMemberName("to-device")] ToDevice,
}

[JsonConverter(typeof(JsonStringEnumConverter<VerifiedBy>))]
public enum VerifiedBy
{
    [JsonStringEnumMemberName("device")] Device,
    [JsonStringEnumMemberName("desktop")] Desktop,
}

public static class TransferStatusExtensions
{
    public static bool IsFinished(this TransferStatus s) =>
        s is TransferStatus.Completed or TransferStatus.Failed or TransferStatus.Cancelled;
}

public sealed record TransferInfo
{
    public required string Id { get; init; }
    public required string BatchId { get; init; }
    public required TransferDirection Direction { get; init; }
    public required string DeviceId { get; init; }
    public required string DeviceName { get; init; }
    public required string Name { get; init; }
    public string? RelativePath { get; init; }
    public required long Size { get; init; }
    public required string Mime { get; init; }
    public required TransferStatus Status { get; init; }
    public long Bytes { get; init; }
    public double Speed { get; init; }
    public double? EtaSeconds { get; init; }
    public string? Sha256 { get; init; }
    public VerifiedBy? VerifiedBy { get; init; }
    public string? Message { get; init; }
    public long CreatedAt { get; init; }
    public long UpdatedAt { get; init; }
    public long? StartedAt { get; init; }
    public long? FinishedAt { get; init; }
    /// <summary>File contents travel end-to-end encrypted.</summary>
    public bool Encrypted { get; init; }

    /// <summary>Desktop only (never serialized to phones): saved or source path.</summary>
    [JsonIgnore] public string? LocalPath { get; init; }
}

public sealed record DeviceInfo(
    string Id,
    string Name,
    string Platform,
    string Ip,
    bool Connected,
    long PairedAt,
    long LastSeen,
    long ExpiresAt,
    bool SameSubnet,
    bool QuickSaveAllowed,
    string PairedIp = "");

[JsonConverter(typeof(JsonStringEnumConverter<PairingStatus>))]
public enum PairingStatus
{
    [JsonStringEnumMemberName("pending")] Pending,
    [JsonStringEnumMemberName("paired")] Paired,
    [JsonStringEnumMemberName("rejected")] Rejected,
    [JsonStringEnumMemberName("expired")] Expired,
    [JsonStringEnumMemberName("cancelled")] Cancelled,
}

public sealed record PairingRequestInfo(
    string Id,
    string? Code,
    string DeviceName,
    string Platform,
    string Ip,
    long CreatedAt,
    long ExpiresAt,
    bool DesktopConfirmed,
    bool DeviceConfirmed,
    PairingStatus Status,
    bool Restart = false);

/// <summary>What a paired phone receives over its WebSocket.</summary>
public sealed record DeviceSnapshot(
    string DesktopName,
    DeviceSnapshotDevice Device,
    IReadOnlyList<TransferInfo> Transfers,
    long InPageDownloadLimit,
    bool QuickSave,
    string Language,
    bool RequireEncryption);

public sealed record DeviceSnapshotDevice(string Id, string Name, long ExpiresAt);

public sealed record OfferFile(
    string ClientId,
    string Name,
    long Size,
    string? Type,
    string? RelativePath,
    double? LastModified,
    bool Encrypted = true);

public static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };
}

public static class Clock
{
    public static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
