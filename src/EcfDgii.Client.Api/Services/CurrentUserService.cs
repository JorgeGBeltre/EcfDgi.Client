using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using EcfDgii.Client.Application.Common.Interfaces;

namespace EcfDgii.Client.Api.Services
{
    public class CurrentUserService : ICurrentUserService
    {
        private readonly IHttpContextAccessor _httpContextAccessor;

        public CurrentUserService(IHttpContextAccessor httpContextAccessor)
        {
            _httpContextAccessor = httpContextAccessor;
        }

        public string? UserId => _httpContextAccessor.HttpContext?.User?.FindFirstValue(ClaimTypes.NameIdentifier);

        public string? Username => _httpContextAccessor.HttpContext?.User?.FindFirstValue(ClaimTypes.Name);

        public string TenantId
        {
            get
            {
                var ctx = _httpContextAccessor.HttpContext;
                if (ctx == null) return "default-tenant";

                var claim = ctx.User?.FindFirstValue("tenant_id") ?? ctx.User?.FindFirstValue("TenantId");
                if (!string.IsNullOrWhiteSpace(claim) && !string.Equals(claim.Trim(), "default-tenant", System.StringComparison.OrdinalIgnoreCase))
                {
                    return claim.Trim();
                }

                if (ctx.User?.HasClaim("client_type", "worker") == true &&
                    ctx.Request.Headers.TryGetValue("X-Tenant-Id", out var headerTenant) &&
                    !string.IsNullOrWhiteSpace(headerTenant))
                {
                    return headerTenant.ToString().Trim();
                }

                return "default-tenant";
            }
        }
    }
}
