#nullable enable
using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace EastFive.Azure.Login
{
    /// <summary>
    /// How a password account's password is stored: <c>pbkdf2-sha256$iterations$salt$hash</c>, with a
    /// random 16-byte salt and a 32-byte PBKDF2-SHA256 output, both base64. A stored value without the
    /// prefix is the earlier format, base64 SHA-256 of <c>"{user} {password}"</c>, still accepted so
    /// that its account can sign in and be rewritten.
    /// </summary>
    internal static class PasswordHash
    {
        public const string Scheme = "pbkdf2-sha256";

        /// <summary>OWASP's 2023 recommendation for PBKDF2-HMAC-SHA256.</summary>
        public const int Iterations = 600_000;

        private const int SaltBytes = 16;
        private const int HashBytes = 32;

        private static readonly byte[] DummySalt = new byte[SaltBytes];

        public static string Create(string password, int iterations = Iterations)
        {
            var salt = RandomNumberGenerator.GetBytes(SaltBytes);
            var hash = Derive(password, salt, iterations);
            return string.Join('$', Scheme, iterations.ToString(CultureInfo.InvariantCulture),
                Convert.ToBase64String(salt), Convert.ToBase64String(hash));
        }

        /// <summary>
        /// Whether <paramref name="password"/> matches <paramref name="stored"/>, and whether a match
        /// should be stored again in the current format. Every call costs about one current-format
        /// derivation, whatever the stored format, so the answer's timing does not tell them apart.
        /// </summary>
        public static bool Verify(string? stored, string? userIdentification, string? password,
            out bool needsRehash)
        {
            needsRehash = false;
            if (password is null || string.IsNullOrEmpty(stored))
                return Mismatch(password);

            if (!stored.StartsWith(Scheme + "$", StringComparison.Ordinal))
            {
                var legacy = Encoding.UTF8.GetBytes(
                    Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes($"{userIdentification} {password}"))));
                if (!CryptographicOperations.FixedTimeEquals(legacy, Encoding.UTF8.GetBytes(stored)))
                    return Mismatch(password);
                needsRehash = true;
                return true;
            }

            if (!TryParse(stored, out var iterations, out var salt, out var expected))
                return Mismatch(password);

            var actual = Derive(password, salt, iterations);
            if (!CryptographicOperations.FixedTimeEquals(actual, expected))
            {
                if (iterations < Iterations)
                    Derive(password, DummySalt, Iterations - iterations);
                return false;
            }
            needsRehash = iterations < Iterations;
            return true;
        }

        /// <summary>
        /// Spends what a current-format check would, for a sign-in that is refused without one (an
        /// unknown user, a malformed or older hash), so the refusal takes as long.
        /// </summary>
        public static bool Mismatch(string? password)
        {
            Derive(password ?? string.Empty, DummySalt, Iterations);
            return false;
        }

        private static byte[] Derive(string password, byte[] salt, int iterations) =>
            Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, HashBytes);

        private static bool TryParse(string stored,
            out int iterations, out byte[] salt, out byte[] hash)
        {
            iterations = 0;
            salt = Array.Empty<byte>();
            hash = Array.Empty<byte>();
            var parts = stored.Split('$');
            if (parts.Length != 4
                || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out iterations)
                || iterations < 1 || iterations > Iterations * 10)
                return false;
            return TryFromBase64(parts[2], out salt) && salt.Length > 0
                && TryFromBase64(parts[3], out hash) && hash.Length == HashBytes;
        }

        private static bool TryFromBase64(string encoded, out byte[] bytes)
        {
            var buffer = new byte[encoded.Length * 3 / 4 + 3];
            var decoded = Convert.TryFromBase64String(encoded, buffer, out var written);
            bytes = decoded ? buffer[..written] : Array.Empty<byte>();
            return decoded;
        }
    }
}
