using System.Security.Cryptography;
using System.Text;

namespace AirBridge.Server.Security;

/// <summary>
/// Application PIN: stored only as a salted PBKDF2-SHA256 hash, with an
/// escalating lockout after repeated wrong attempts.
/// </summary>
public sealed class PinProtector
{
    const int Iterations = 210_000;
    int _failures;
    DateTimeOffset _lockedUntil = DateTimeOffset.MinValue;

    public static bool IsValidPin(string? pin) => pin is { Length: >= 4 and <= 8 } && pin.All(char.IsAsciiDigit);

    public static string Hash(string pin)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(pin), salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2-sha256${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool Matches(string pin, string stored)
    {
        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2-sha256" || !int.TryParse(parts[1], out var iter)) return false;
        var salt = Convert.FromBase64String(parts[2]);
        var expected = Convert.FromBase64String(parts[3]);
        var actual = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(pin), salt, iter, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    public TimeSpan LockoutRemaining => _lockedUntil > DateTimeOffset.UtcNow ? _lockedUntil - DateTimeOffset.UtcNow : TimeSpan.Zero;

    /// <summary>Checks a PIN attempt, applying lockout (30 s after 5 failures, doubling after that).</summary>
    public bool Check(string pin, string storedHash)
    {
        if (LockoutRemaining > TimeSpan.Zero) return false;
        if (Matches(pin, storedHash))
        {
            _failures = 0;
            return true;
        }
        _failures++;
        if (_failures >= 5)
            _lockedUntil = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30 * Math.Pow(2, _failures - 5));
        return false;
    }
}
