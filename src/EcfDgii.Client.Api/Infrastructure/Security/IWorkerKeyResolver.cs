using Microsoft.Extensions.Caching.Memory;

namespace EcfDgii.Client.Api.Infrastructure.Security
{
    public class WorkerKeyInfo
    {
        public string KeyId { get; set; } = string.Empty;
        public string Secret { get; set; } = string.Empty;
        public string TenantId { get; set; } = string.Empty;
        public List<string> AllowedRncs { get; set; } = new();
        public DateTimeOffset? ValidUntil { get; set; }
        public bool IsActive { get; set; } = true;
    }

    public interface IWorkerKeyResolver
    {
        Task<WorkerKeyInfo?> GetKeyInfoAsync(string keyId);
    }

    public class ConfigurationWorkerKeyResolver : IWorkerKeyResolver
    {
        private readonly IConfiguration _config;
        private readonly IHostEnvironment _env;
        private readonly Microsoft.Extensions.Caching.Memory.IMemoryCache? _cache;

        public ConfigurationWorkerKeyResolver(
            IConfiguration config,
            IHostEnvironment env,
            Microsoft.Extensions.Caching.Memory.IMemoryCache? cache = null)
        {
            _config = config;
            _env = env;
            _cache = cache;
        }

        public async Task<WorkerKeyInfo?> GetKeyInfoAsync(string keyId)
        {
            if (string.IsNullOrWhiteSpace(keyId))
                return null;

            var configuredKeyId = _config["WORKER_KEY_ID"] ?? _config["WorkerKeyId"] ?? "default-worker-id";
            var configuredSecret = _config["WORKER_SECRET_KEY"] ?? _config["WorkerSecretKey"];

            if (!_env.IsDevelopment() && (configuredSecret == "WorkerSecretKey" || string.IsNullOrWhiteSpace(configuredSecret)))
            {
                throw new InvalidOperationException("Worker secret key is insecure or unconfigured for production environment.");
            }

            if (string.IsNullOrWhiteSpace(configuredSecret))
            {
                if (!_env.IsDevelopment())
                {
                    return null;
                }
                configuredSecret = "WorkerSecretKey";
            }

            if (string.Equals(keyId, configuredKeyId, StringComparison.OrdinalIgnoreCase))
            {
                var allowedRncs = await ResolveAllowedRncsAsync();
                var info = new WorkerKeyInfo
                {
                    KeyId = configuredKeyId,
                    Secret = configuredSecret,
                    TenantId = _config["WORKER_TENANT_ID"] ?? _config["WorkerTenantId"] ?? "default-tenant",
                    AllowedRncs = allowedRncs,
                    IsActive = true
                };
                return info;
            }

            return null;
        }

        private async Task<List<string>> ResolveAllowedRncsAsync()
        {
            var rawConfigured = _config["WORKER_ALLOWED_RNCS"] ?? _config["WorkerAllowedRncs"];
            if (!string.IsNullOrWhiteSpace(rawConfigured) && rawConfigured.Trim() != "*")
            {
                return rawConfigured
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .ToList();
            }

            var connStr = _config.GetConnectionString("DefaultConnection")
                ?? _config["ConnectionStrings:DefaultConnection"]
                ?? _config["ConnectionStrings__DefaultConnection"];

            if (!string.IsNullOrWhiteSpace(connStr) && !connStr.Equals("InMemory", StringComparison.OrdinalIgnoreCase))
            {
                const string cacheKey = "worker:active_tenant_rncs";
                if (_cache != null && _cache.TryGetValue(cacheKey, out List<string>? cachedList) && cachedList != null)
                {
                    return cachedList;
                }

                var resolved = new HashSet<string>(StringComparer.Ordinal);
                AddConfiguredPrimaryRncs(resolved);

                try
                {
                    await using var conn = new Npgsql.NpgsqlConnection(connStr);
                    await conn.OpenAsync();
                    const string sql = @"SELECT ""Rnc"" FROM ""Tenants"" WHERE ""IsActive"" = true AND ""CertificateRawData"" IS NOT NULL AND octet_length(""CertificateRawData"") > 0;";
                    await using var cmd = new Npgsql.NpgsqlCommand(sql, conn);
                    await using var reader = await cmd.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        var rnc = reader["Rnc"] as string;
                        if (!string.IsNullOrWhiteSpace(rnc))
                        {
                            var clean = System.Text.RegularExpressions.Regex.Replace(rnc, @"[^\d]", "");
                            if (!string.IsNullOrEmpty(clean))
                            {
                                resolved.Add(clean);
                            }
                        }
                    }

                    var list = resolved.ToList();
                    if (_cache != null)
                    {
                        _cache.Set(cacheKey, list, new Microsoft.Extensions.Caching.Memory.MemoryCacheEntryOptions
                        {
                            AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(30),
                            Size = 1
                        });
                    }
                    return list;
                }
                catch
                {
                    return resolved.ToList();
                }
            }

            if (_env.IsDevelopment())
            {
                return new List<string> { "*" };
            }

            var fallback = new HashSet<string>(StringComparer.Ordinal);
            AddConfiguredPrimaryRncs(fallback);
            return fallback.ToList();
        }

        private void AddConfiguredPrimaryRncs(HashSet<string> target)
        {
            var emisorRnc = _config["EcfEmisor:Rnc"];
            if (!string.IsNullOrWhiteSpace(emisorRnc))
            {
                var clean = System.Text.RegularExpressions.Regex.Replace(emisorRnc, @"[^\d]", "");
                if (!string.IsNullOrEmpty(clean)) target.Add(clean);
            }

            var clientRnc = _config["EcfClientOptions:RncEmisor"];
            if (!string.IsNullOrWhiteSpace(clientRnc))
            {
                var clean = System.Text.RegularExpressions.Regex.Replace(clientRnc, @"[^\d]", "");
                if (!string.IsNullOrEmpty(clean)) target.Add(clean);
            }
        }
    }
}
