using System.Security.Cryptography;
using System.Text;

namespace EcfDgii.Client.Infrastructure.Security
{
    public static class CanonicalRequestHelper
    {
        public static string BuildCanonicalString(string method, string pathAndQuery, string timestamp, string nonce, string body)
        {
            var bodyBytes = string.IsNullOrEmpty(body) ? System.Array.Empty<byte>() : Encoding.UTF8.GetBytes(body);
            return BuildCanonicalString(method, pathAndQuery, timestamp, nonce, (System.ReadOnlySpan<byte>)bodyBytes);
        }

        public static string BuildCanonicalString(string method, string pathAndQuery, string timestamp, string nonce, System.ReadOnlySpan<byte> rawBodyBytes)
        {
            var formattedMethod = (method ?? string.Empty).ToUpperInvariant();
            var formattedPath = string.IsNullOrWhiteSpace(pathAndQuery) ? "/" : pathAndQuery;
            var bodyHash = ComputeSha256Hex(rawBodyBytes);

            var sb = new StringBuilder();
            sb.Append(formattedMethod).Append('\n');
            sb.Append(formattedPath).Append('\n');
            sb.Append(timestamp).Append('\n');
            sb.Append(nonce).Append('\n');
            sb.Append(bodyHash);

            return sb.ToString();
        }

        public static string ComputeHmacSha256(string secretKey, string canonicalString)
        {
            using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secretKey));
            var hashBytes = hmac.ComputeHash(Encoding.UTF8.GetBytes(canonicalString));
            return Convert.ToBase64String(hashBytes);
        }

        public static string ComputeSha256Hex(string input)
        {
            var rawBytes = string.IsNullOrEmpty(input) ? System.Array.Empty<byte>() : Encoding.UTF8.GetBytes(input);
            return ComputeSha256Hex((System.ReadOnlySpan<byte>)rawBytes);
        }

        public static string ComputeSha256Hex(System.ReadOnlySpan<byte> rawBytes)
        {
            var hash = SHA256.HashData(rawBytes);
            return System.Convert.ToHexStringLower(hash);
        }
    }
}
