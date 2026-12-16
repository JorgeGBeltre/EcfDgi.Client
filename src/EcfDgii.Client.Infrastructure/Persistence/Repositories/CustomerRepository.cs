using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using EcfDgii.Client.Application.Common.Interfaces;
using EcfDgii.Client.Domain.Entities;
using EcfDgii.Client.Domain.Interfaces;

namespace EcfDgii.Client.Infrastructure.Persistence.Repositories
{
    public class CustomerRepository : ICustomerRepository
    {
        private readonly ApplicationDbContext _dbContext;
        private readonly ICurrentUserService? _currentUserService;

        public CustomerRepository(ApplicationDbContext dbContext, ICurrentUserService? currentUserService = null)
        {
            _dbContext = dbContext;
            _currentUserService = currentUserService;
        }

        private string EffectiveTenantId
        {
            get
            {
                var tenant = _currentUserService?.TenantId;
                return string.IsNullOrWhiteSpace(tenant) ? "default-tenant" : tenant.Trim();
            }
        }

        public Task<Customer?> GetByIdAsync(Guid id, CancellationToken ct = default)
        {
            var tenantId = EffectiveTenantId;
            return _dbContext.Customers.FirstOrDefaultAsync(c => c.Id == id && c.TenantId == tenantId, ct);
        }

        public Task<List<Customer>> GetAllAsync(CancellationToken ct = default)
        {
            var tenantId = EffectiveTenantId;
            return _dbContext.Customers.Where(c => c.TenantId == tenantId).ToListAsync(ct);
        }

        public async Task AddAsync(Customer customer, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(customer.TenantId) || customer.TenantId == "default-tenant")
            {
                customer.TenantId = EffectiveTenantId;
            }
            await _dbContext.Customers.AddAsync(customer, ct);
        }

        public void Update(Customer customer)
        {
            _dbContext.Customers.Update(customer);
        }

        public void Delete(Customer customer)
        {
            _dbContext.Customers.Remove(customer);
        }
    }
}
