using System;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;
using EcfDgii.Client.Domain.Interfaces;
using EcfDgii.Client.Domain.Exceptions;

namespace EcfDgii.Client.Infrastructure.Security
{
    public class TenantSignerResolver : ITenantSignerResolver, IDisposable
    {
        private readonly IConfiguration _configuration;
        private readonly string? _connectionString;
        private readonly IEcfXmlSigner _defaultSigner;
        private readonly ILogger<TenantSignerResolver> _logger;

        private readonly ConcurrentDictionary<string, (IEcfXmlSigner Signer, DateTime ExpiresAt)> _cache = new();
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();
        private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(5);
        private bool _disposed;

        public TenantSignerResolver(
            IConfiguration configuration,
            IEcfXmlSigner defaultSigner,
            ILogger<TenantSignerResolver> logger)
        {
            _configuration = configuration;
            _defaultSigner = defaultSigner;
            _logger = logger;

            _connectionString = configuration.GetConnectionString("DefaultConnection")
                ?? configuration["ConnectionStrings:DefaultConnection"]
                ?? configuration["ConnectionStrings__DefaultConnection"]
                ?? configuration["DATABASE_URL"]
                ?? configuration["DB_CONNECTION_STRING"];
        }

        private const string PrefixV1 = "enc:v1:";
        private const string PrefixV2 = "enc:v2:";
        private const string PrefixV3 = "enc:v3:";
        private const string PrefixV4 = "enc:v4:";

        private static byte[] GetAssociatedData(string? tenantId, string versionTag)
        {
            var tenantTag = string.IsNullOrWhiteSpace(tenantId) ? "default" : tenantId.Trim().ToLowerInvariant();
            return System.Text.Encoding.UTF8.GetBytes($"tenant:{tenantTag}|field:CertificatePassword|{versionTag}");
        }

        private System.Collections.Generic.List<string> GetCandidateStorageSecrets()
        {
            var secrets = new System.Collections.Generic.List<string>(2);
            var primary = _configuration?["STORAGE_ENCRYPTION_KEY"] ?? _configuration?["StorageEncryption:Key"];
            if (!string.IsNullOrWhiteSpace(primary))
            {
                secrets.Add(primary.Trim());
            }

            var previous = _configuration?["STORAGE_ENCRYPTION_PREVIOUS_KEY"] ?? _configuration?["StorageEncryption:PreviousKey"];
            if (!string.IsNullOrWhiteSpace(previous))
            {
                var trimmedPrev = previous.Trim();
                if (!secrets.Contains(trimmedPrev, StringComparer.Ordinal))
                {
                    secrets.Add(trimmedPrev);
                }
            }

            if (secrets.Count == 0)
            {
                throw new System.Security.Cryptography.CryptographicException("STORAGE_ENCRYPTION_KEY must be configured explicitly and cannot fall back to JWT or worker secrets.");
            }

            return secrets;
        }

        private static byte[] DeriveKeyV4(string secret)
        {
            return System.Security.Cryptography.HKDF.DeriveKey(
                System.Security.Cryptography.HashAlgorithmName.SHA256,
                System.Text.Encoding.UTF8.GetBytes(secret),
                32,
                info: System.Text.Encoding.UTF8.GetBytes("ecf:certificate-password:v4"));
        }

        private static byte[] DeriveKeyV2(string secret)
        {
            return System.Security.Cryptography.HKDF.DeriveKey(
                System.Security.Cryptography.HashAlgorithmName.SHA256,
                System.Text.Encoding.UTF8.GetBytes(secret),
                32,
                info: System.Text.Encoding.UTF8.GetBytes("ecf:certificate-password:v1"));
        }

        private static byte[] DeriveKeyV1(string secret)
        {
            using var sha256 = System.Security.Cryptography.SHA256.Create();
            return sha256.ComputeHash(System.Text.Encoding.UTF8.GetBytes(secret));
        }

        private string EncryptPasswordV4(string plainText, string? tenantCode = null)
        {
            if (string.IsNullOrEmpty(plainText)) return string.Empty;

            var primary = _configuration?["STORAGE_ENCRYPTION_KEY"] ?? _configuration?["StorageEncryption:Key"];
            if (string.IsNullOrWhiteSpace(primary))
            {
                throw new System.Security.Cryptography.CryptographicException("STORAGE_ENCRYPTION_KEY must be configured explicitly to encrypt certificate passwords.");
            }

            var key = DeriveKeyV4(primary.Trim());
            var nonceSize = System.Security.Cryptography.AesGcm.NonceByteSizes.MaxSize;
            var tagSize = System.Security.Cryptography.AesGcm.TagByteSizes.MaxSize;
            var nonce = new byte[nonceSize];
            System.Security.Cryptography.RandomNumberGenerator.Fill(nonce);

            var plainBytes = System.Text.Encoding.UTF8.GetBytes(plainText);
            var cipherBytes = new byte[plainBytes.Length];
            var tag = new byte[tagSize];

            using (var aesGcm = new System.Security.Cryptography.AesGcm(key, tagSize))
            {
                aesGcm.Encrypt(nonce, plainBytes, cipherBytes, tag, GetAssociatedData(tenantCode, "v4"));
            }

            var combined = new byte[nonceSize + tagSize + cipherBytes.Length];
            Buffer.BlockCopy(nonce, 0, combined, 0, nonceSize);
            Buffer.BlockCopy(tag, 0, combined, nonceSize, tagSize);
            Buffer.BlockCopy(cipherBytes, 0, combined, nonceSize + tagSize, cipherBytes.Length);

            return PrefixV4 + Convert.ToBase64String(combined);
        }

        private static bool HasRecognizedEnvelopePrefix(string? value) =>
            !string.IsNullOrEmpty(value) && (
                value.StartsWith(PrefixV4, StringComparison.Ordinal) ||
                value.StartsWith(PrefixV3, StringComparison.Ordinal) ||
                value.StartsWith(PrefixV2, StringComparison.Ordinal) ||
                value.StartsWith(PrefixV1, StringComparison.Ordinal));

        private string DecryptPassword(string? cipherTextOrPlain, string? tenantCode = null)
        {
            if (string.IsNullOrEmpty(cipherTextOrPlain)) return string.Empty;

            bool isV4 = cipherTextOrPlain.StartsWith(PrefixV4, StringComparison.Ordinal);
            bool isV3 = !isV4 && cipherTextOrPlain.StartsWith(PrefixV3, StringComparison.Ordinal);
            bool isV2 = !isV4 && !isV3 && cipherTextOrPlain.StartsWith(PrefixV2, StringComparison.Ordinal);
            bool isV1 = !isV4 && !isV3 && !isV2 && cipherTextOrPlain.StartsWith(PrefixV1, StringComparison.Ordinal);

            if (!isV4 && !isV3 && !isV2 && !isV1)
            {
                throw new System.Security.Cryptography.CryptographicException("Certificate password is not encrypted with a recognized envelope version.");
            }

            var prefixLen = isV4 ? PrefixV4.Length : (isV3 ? PrefixV3.Length : (isV2 ? PrefixV2.Length : PrefixV1.Length));
            byte[] combined;
            try
            {
                combined = Convert.FromBase64String(cipherTextOrPlain.Substring(prefixLen));
            }
            catch (FormatException ex)
            {
                throw new System.Security.Cryptography.CryptographicException("Malformed base64 in encrypted certificate password envelope.", ex);
            }

            var nonceSize = System.Security.Cryptography.AesGcm.NonceByteSizes.MaxSize;
            var tagSize = System.Security.Cryptography.AesGcm.TagByteSizes.MaxSize;
            var cipherLength = combined.Length - nonceSize - tagSize;
            if (cipherLength < 0)
            {
                throw new System.Security.Cryptography.CryptographicException("Encrypted certificate password envelope is truncated.");
            }

            var nonce = new byte[nonceSize];
            var tag = new byte[tagSize];
            var cipherBytes = new byte[cipherLength];

            Buffer.BlockCopy(combined, 0, nonce, 0, nonceSize);
            Buffer.BlockCopy(combined, nonceSize, tag, 0, tagSize);
            Buffer.BlockCopy(combined, nonceSize + tagSize, cipherBytes, 0, cipherLength);

            var candidateSecrets = GetCandidateStorageSecrets();
            Exception? lastError = null;
            foreach (var secret in candidateSecrets)
            {
                try
                {
                    var plainBytes = new byte[cipherLength];
                    var key = isV4 ? DeriveKeyV4(secret) : ((isV3 || isV2) ? DeriveKeyV2(secret) : DeriveKeyV1(secret));
                    using var aesGcm = new System.Security.Cryptography.AesGcm(key, tagSize);
                    if (isV4)
                    {
                        aesGcm.Decrypt(nonce, cipherBytes, tag, plainBytes, GetAssociatedData(tenantCode, "v4"));
                    }
                    else if (isV3)
                    {
                        aesGcm.Decrypt(nonce, cipherBytes, tag, plainBytes, GetAssociatedData(tenantCode, "v3"));
                    }
                    else
                    {
                        aesGcm.Decrypt(nonce, cipherBytes, tag, plainBytes);
                    }

                    return System.Text.Encoding.UTF8.GetString(plainBytes);
                }
                catch (System.Security.Cryptography.CryptographicException ex)
                {
                    lastError = ex;
                }
            }

            _logger.LogError(lastError, "Failed to decrypt certificate password for tenant {TenantCode}", tenantCode);
            throw new System.Security.Cryptography.CryptographicException("Unable to decrypt certificate password with configured storage encryption key(s).", lastError);
        }

        public async Task<IEcfXmlSigner> ResolveSignerAsync(string? rnc, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(rnc))
            {
                return _defaultSigner;
            }

            var cleanRnc = Regex.Replace(rnc, @"[^\d]", "").Trim();
            if (string.IsNullOrEmpty(cleanRnc))
            {
                return _defaultSigner;
            }

            if (_cache.TryGetValue(cleanRnc, out var cached) && cached.ExpiresAt > DateTime.UtcNow)
            {
                return cached.Signer;
            }

            var lockObj = _locks.GetOrAdd(cleanRnc, _ => new SemaphoreSlim(1, 1));
            await lockObj.WaitAsync(ct);
            try
            {
                if (_cache.TryGetValue(cleanRnc, out cached) && cached.ExpiresAt > DateTime.UtcNow)
                {
                    return cached.Signer;
                }

                if (!string.IsNullOrWhiteSpace(_connectionString) &&
                    !_connectionString.Equals("InMemory", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        await using var conn = new NpgsqlConnection(_connectionString);
                        await conn.OpenAsync(ct);

                        var formattedRnc = cleanRnc.Length == 9
                            ? $"{cleanRnc[..1]}-{cleanRnc[1..3]}-{cleanRnc[3..8]}-{cleanRnc[8]}"
                            : (cleanRnc.Length == 11 ? $"{cleanRnc[..3]}-{cleanRnc[3..10]}-{cleanRnc[10]}" : cleanRnc);

                        const string query = @"
                            SELECT ""Code"", ""CompanyName"", ""CertificateRawData"", ""CertificatePasswordEncrypted""
                            FROM ""Tenants""
                            WHERE (""Rnc"" = @rnc OR ""Rnc"" = @formattedRnc)
                              AND ""IsActive"" = true
                            LIMIT 1;";

                        await using var cmd = new NpgsqlCommand(query, conn);
                        cmd.Parameters.AddWithValue("rnc", cleanRnc);
                        cmd.Parameters.AddWithValue("formattedRnc", formattedRnc);

                        string? code = null;
                        string? companyName = null;
                        byte[]? rawData = null;
                        var rawPassword = string.Empty;
                        var foundTenantRow = false;

                        await using (var reader = await cmd.ExecuteReaderAsync(ct))
                        {
                            if (await reader.ReadAsync(ct))
                            {
                                foundTenantRow = true;
                                code = reader["Code"] as string;
                                companyName = reader["CompanyName"] as string ?? code;
                                rawData = reader["CertificateRawData"] as byte[];
                                rawPassword = reader["CertificatePasswordEncrypted"] as string ?? string.Empty;
                            }
                        }

                        if (foundTenantRow && rawData != null && rawData.Length > 0)
                        {
                            if (rawData.Length > 2 * 1024 * 1024)
                            {
                                _logger.LogError("El certificado para Tenant {Code} en base de datos excede 2 MB.", code);
                                throw new EcfSigningException($"El certificado digital para el tenant {code} excede el límite de 2 MB.");
                            }

                            try
                            {
                                var password = HasRecognizedEnvelopePrefix(rawPassword)
                                    ? DecryptPassword(rawPassword, code)
                                    : rawPassword;
                                var needsV4Upgrade = !string.IsNullOrEmpty(rawPassword) &&
                                                     !rawPassword.StartsWith(PrefixV4, StringComparison.Ordinal);

                                var cert = X509CertificateLoader.LoadPkcs12(rawData, password, X509KeyStorageFlags.EphemeralKeySet);
                                var now = DateTime.UtcNow;
                                if (cert.NotBefore > now || cert.NotAfter < now)
                                {
                                    _logger.LogError("Certificado digital para Tenant {Code} (RNC {Rnc}) está fuera del periodo de validez ({NotBefore} - {NotAfter}).", code, cleanRnc, cert.NotBefore, cert.NotAfter);
                                    cert.Dispose();
                                    throw new EcfSigningException($"El certificado digital para el tenant {code} (RNC {cleanRnc}) ha expirado o aún no es válido.");
                                }

                                var signer = new EcfXmlSigner(cert, cleanRnc);
                                if (!signer.ValidateCertificateSn(cleanRnc))
                                {
                                    _logger.LogError("El certificado para Tenant {Code} no contiene el RNC {Rnc} correspondiente.", code, cleanRnc);
                                    signer.Dispose();
                                    throw new EcfSigningException($"El certificado digital cargado para el tenant {code} no corresponde al RNC {cleanRnc}.");
                                }

                                if (needsV4Upgrade && !string.IsNullOrWhiteSpace(code))
                                {
                                    try
                                    {
                                        var upgradedV4 = EncryptPasswordV4(password, code);
                                        const string updateSql = @"
                                            UPDATE ""Tenants""
                                            SET ""CertificatePasswordEncrypted"" = @encV4
                                            WHERE ""Code"" = @code
                                              AND ""CertificatePasswordEncrypted"" = @expectedOld;";
                                        await using var updateCmd = new NpgsqlCommand(updateSql, conn);
                                        updateCmd.Parameters.AddWithValue("encV4", upgradedV4);
                                        updateCmd.Parameters.AddWithValue("code", code);
                                        updateCmd.Parameters.AddWithValue("expectedOld", rawPassword);
                                        var updatedRows = await updateCmd.ExecuteNonQueryAsync(ct);
                                        if (updatedRows > 0)
                                        {
                                            _logger.LogInformation("Contraseña de certificado para Tenant {Code} migrada automáticamente a formato enc:v4:.", code);
                                        }
                                    }
                                    catch (Exception migEx)
                                    {
                                        _logger.LogWarning(migEx, "No se pudo persistir migración automática enc:v4: para Tenant {Code}.", code);
                                    }
                                }

                                _logger.LogInformation("Certificado digital cargado dinámicamente desde BD para RNC {Rnc} ({CompanyName})", cleanRnc, companyName);
                                if (_cache.TryRemove(cleanRnc, out var oldSigner))
                                {
                                    oldSigner.Signer.Dispose();
                                }
                                _cache[cleanRnc] = (signer, DateTime.UtcNow.Add(CacheDuration));
                                return signer;
                            }
                            catch (EcfSigningException)
                            {
                                throw;
                            }
                            catch (Exception ex)
                            {
                                _logger.LogError(ex, "Fallo al instanciar certificado digital para Tenant {Code} (RNC {Rnc}) desde BD.", code, cleanRnc);
                                throw new EcfSigningException($"No se pudo cargar el certificado digital para el RNC {cleanRnc}.");
                            }
                        }
                    }
                    catch (EcfSigningException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Error consultando tabla Tenants en BD para RNC {Rnc}.", cleanRnc);
                    }
                }

                var certDirs = new[] { "/app/certificates", "certificates" };
                foreach (var dir in certDirs)
                {
                    if (Directory.Exists(dir))
                    {
                        var pfxByRnc = Path.Combine(dir, $"{cleanRnc}.pfx");
                        if (File.Exists(pfxByRnc))
                        {
                            try
                            {
                                var diskPassword = _configuration["EcfClientOptions:CertificatePassword"]
                                    ?? _configuration["CERTIFICATE_PASSWORD"]
                                    ?? string.Empty;
                                var signer = new EcfXmlSigner(pfxByRnc, diskPassword, cleanRnc);
                                if (!signer.ValidateCertificateSn(cleanRnc))
                                {
                                    signer.Dispose();
                                    throw new EcfSigningException($"El certificado en disco para el RNC {cleanRnc} no contiene el RNC correspondiente.");
                                }

                                _logger.LogInformation("Certificado digital cargado desde archivo {Path} para RNC {Rnc}", pfxByRnc, cleanRnc);
                                if (_cache.TryRemove(cleanRnc, out var oldDiskSigner))
                                {
                                    oldDiskSigner.Signer.Dispose();
                                }
                                _cache[cleanRnc] = (signer, DateTime.UtcNow.Add(CacheDuration));
                                return signer;
                            }
                            catch (EcfSigningException)
                            {
                                throw;
                            }
                            catch (Exception ex)
                            {
                                _logger.LogError(ex, "Error al cargar certificado desde {Path}", pfxByRnc);
                                throw new EcfSigningException($"Error al cargar certificado desde disco para RNC {cleanRnc}.", ex);
                            }
                        }
                    }
                }

                _logger.LogInformation("No se encontró certificado específico para RNC {Rnc}. Utilizando firmador por defecto.", cleanRnc);
                return _defaultSigner;
            }
            finally
            {
                lockObj.Release();
            }
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                _disposed = true;
                foreach (var entry in _cache.Values)
                {
                    entry.Signer.Dispose();
                }
                _cache.Clear();
                foreach (var sem in _locks.Values)
                {
                    sem.Dispose();
                }
                _locks.Clear();
            }
        }
    }
}
