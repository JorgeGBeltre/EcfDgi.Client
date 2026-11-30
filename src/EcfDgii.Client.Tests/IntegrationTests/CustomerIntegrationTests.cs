using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Xunit;
using Microsoft.Extensions.DependencyInjection;
using EcfDgii.Client.Application.Common.Interfaces;
using EcfDgii.Client.Application.Customers.Commands.CreateCustomer;
using EcfDgii.Client.Application.Customers.Common;
using EcfDgii.Client.Domain.Entities;

namespace EcfDgii.Client.IntegrationTests
{
    public class CustomerIntegrationTests : IClassFixture<CustomWebApplicationFactory>
    {
        private readonly CustomWebApplicationFactory _factory;
        private readonly HttpClient _client;

        public CustomerIntegrationTests(CustomWebApplicationFactory factory)
        {
            _factory = factory;
            _client = factory.CreateClient();
        }

        private Task AuthenticateAsync()
        {
            using var scope = _factory.Services.CreateScope();
            var tokenService = scope.ServiceProvider.GetRequiredService<ITokenService>();
            var token = tokenService.GenerateToken(new User
            {
                Id = Guid.NewGuid(),
                Username = $"cust_admin_{Guid.NewGuid():N}"[..16],
                Email = "admin@test.com",
                Role = "Admin"
            });

            _client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", token);
            return Task.CompletedTask;
        }

        [Fact]
        public async Task GetCustomers_WithoutAuth_ReturnsUnauthorized()
        {
            _client.DefaultRequestHeaders.Authorization = null;

            var response = await _client.GetAsync("api/customers");

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        [Fact]
        public async Task CreateCustomer_WithAuth_CreatesAndReturns()
        {
            await AuthenticateAsync();
            var command = new CreateCustomerCommand("Integrator Client", "int@client.com", "101000009");

            var response = await _client.PostAsJsonAsync("api/customers", command);

            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var id = await response.Content.ReadFromJsonAsync<Guid>();
            Assert.NotEqual(Guid.Empty, id);

            var verifyResponse = await _client.GetAsync($"api/customers/{id}");
            Assert.Equal(HttpStatusCode.OK, verifyResponse.StatusCode);
            var customer = await verifyResponse.Content.ReadFromJsonAsync<CustomerDto>();
            Assert.Equal("Integrator Client", customer!.Name);
        }
    }
}
