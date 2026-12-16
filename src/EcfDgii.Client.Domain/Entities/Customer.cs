using EcfDgii.Client.Domain.Common;

namespace EcfDgii.Client.Domain.Entities
{
    public class Customer : AuditableEntity
    {
        public string TenantId { get; set; } = "default-tenant";
        public string Name { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string Rnc { get; set; } = string.Empty;
    }
}
