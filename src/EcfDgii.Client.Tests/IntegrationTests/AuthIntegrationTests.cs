using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Threading.Tasks;
using System.Xml;
using Xunit;
using Microsoft.Extensions.DependencyInjection;
using EcfDgii.Client.Application.Auth.Commands.Login;
using EcfDgii.Client.Application.Auth.Commands.Register;
using EcfDgii.Client.Application.Auth.Common;
using EcfDgii.Client.Application.Common.Interfaces;
using EcfDgii.Client.Domain.Entities;
using EcfDgii.Client.Infrastructure.Security;

namespace EcfDgii.Client.IntegrationTests
{
    public class AuthIntegrationTests : IClassFixture<CustomWebApplicationFactory>
    {
        private readonly CustomWebApplicationFactory _factory;
        private readonly HttpClient _client;

        public AuthIntegrationTests(CustomWebApplicationFactory factory)
        {
            _factory = factory;
            _client = factory.CreateClient();
        }

        private string CreateJwtForRole(string role)
        {
            using var scope = _factory.Services.CreateScope();
            var tokenService = scope.ServiceProvider.GetRequiredService<ITokenService>();
            return tokenService.GenerateToken(new User
            {
                Id = Guid.NewGuid(),
                Username = $"svc_{role.ToLowerInvariant()}",
                Email = $"{role.ToLowerInvariant()}@example.test",
                Role = role
            });
        }

        [Fact]
        public async Task Register_AnonymousRequest_Returns401Unauthorized()
        {
            var command = new RegisterUserCommand("anonuser", "anonuser@test.com", "Password123!");

            var response = await _client.PostAsJsonAsync("api/auth/register", command);

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        [Fact]
        public async Task Register_AdminAuthenticated_ReturnsAuthResponse_AndUserRoleCannotAccessCustomers()
        {
            var username = $"newuser_{Guid.NewGuid():N}"[..14];
            var command = new RegisterUserCommand(username, $"{username}@test.com", "Password123!");

            using var registerReq = new HttpRequestMessage(HttpMethod.Post, "api/auth/register")
            {
                Content = JsonContent.Create(command)
            };
            registerReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", CreateJwtForRole("Admin"));

            var response = await _client.SendAsync(registerReq);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var result = await response.Content.ReadFromJsonAsync<AuthResponseDto>();
            Assert.NotNull(result);
            Assert.Equal(username, result.Username);
            Assert.False(string.IsNullOrEmpty(result.Token));

            using var customersReq = new HttpRequestMessage(HttpMethod.Get, "api/customers");
            customersReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", result.Token);
            var customersResp = await _client.SendAsync(customersReq);
            Assert.Equal(HttpStatusCode.Forbidden, customersResp.StatusCode);
        }

        [Fact]
        public async Task Login_ValidUser_ReturnsToken()
        {
            var username = $"user_{Guid.NewGuid():N}"[..12];
            var email = $"{username}@test.com";
            var password = $"P@ss_{Guid.NewGuid():N}123!";
            var registerCmd = new RegisterUserCommand(username, email, password);
            using var regReq = new HttpRequestMessage(HttpMethod.Post, "api/auth/register")
            {
                Content = JsonContent.Create(registerCmd)
            };
            regReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", CreateJwtForRole("Admin"));
            var regResponse = await _client.SendAsync(regReq);
            regResponse.EnsureSuccessStatusCode();

            var command = new LoginUserCommand(username, password);

            var response = await _client.PostAsJsonAsync("api/auth/login", command);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var result = await response.Content.ReadFromJsonAsync<AuthResponseDto>();
            Assert.NotNull(result);
            Assert.Equal(username, result.Username);
            Assert.Equal("User", result.Role);
            Assert.False(string.IsNullOrEmpty(result.Token));
        }

        [Fact]
        public async Task GetSemilla_AnonymousRequest_Returns200AndSemillaXml()
        {
            var response = await _client.GetAsync("fe/autenticacion/api/semilla");

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var xml = await response.Content.ReadAsStringAsync();
            Assert.Contains("<SemillaModel", xml);
            Assert.Contains("<valor>", xml);
        }

        [Fact]
        public async Task ValidarSemilla_UnsignedXml_Returns400BadRequest()
        {
            var semillaResponse = await _client.GetAsync("fe/autenticacion/api/semilla");
            semillaResponse.EnsureSuccessStatusCode();
            var semillaXml = await semillaResponse.Content.ReadAsStringAsync();

            using var content = new MultipartFormDataContent();
            content.Add(new StringContent(semillaXml, Encoding.UTF8, "text/xml"), "xml", "semilla.xml");

            var response = await _client.PostAsync("fe/autenticacion/api/validacioncertificado", content);

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        [Fact]
        public async Task ValidarSemilla_SignedIssuedSemilla_Returns200AndRejectsReplay()
        {
            var semillaResponse = await _client.GetAsync("fe/autenticacion/api/semilla");
            semillaResponse.EnsureSuccessStatusCode();
            var semillaXml = await semillaResponse.Content.ReadAsStringAsync();

            using var signer = new EcfXmlSigner(string.Empty, string.Empty);
            var signedSemillaXml = signer.SignXml(semillaXml, "101000009");

            using var content1 = new MultipartFormDataContent();
            content1.Add(new StringContent(signedSemillaXml, Encoding.UTF8, "text/xml"), "xml", "semilla.xml");

            var response1 = await _client.PostAsync("fe/autenticacion/api/validacioncertificado", content1);

            Assert.Equal(HttpStatusCode.OK, response1.StatusCode);
            var body = await response1.Content.ReadAsStringAsync();
            Assert.Contains("<RespuestaAutenticacion>", body);
            Assert.Contains("<token>", body);

            using var content2 = new MultipartFormDataContent();
            content2.Add(new StringContent(signedSemillaXml, Encoding.UTF8, "text/xml"), "xml", "semilla.xml");
            var response2 = await _client.PostAsync("fe/autenticacion/api/validacioncertificado", content2);
            Assert.Equal(HttpStatusCode.BadRequest, response2.StatusCode);
        }

        [Fact]
        public async Task RecepcioneCF_EnforcesSeedTokenAndValidXmlSignature_AndBlocksDtd()
        {
            var unsignedEcf = "<ECF><Encabezado><IdDoc><eNCF>E310000000001</eNCF></IdDoc><Emisor><RNCEmisor>101000009</RNCEmisor></Emisor><Comprador><RNCComprador>101000001</RNCComprador></Comprador></Encabezado></ECF>";

            using var unauthContent = new MultipartFormDataContent();
            unauthContent.Add(new StringContent(unsignedEcf, Encoding.UTF8, "application/xml"), "xml", "ecf.xml");
            var unauthResp = await _client.PostAsync("fe/recepcion/api/ecf", unauthContent);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);

            var semillaResp = await _client.GetAsync("fe/autenticacion/api/semilla");
            var semillaXml = await semillaResp.Content.ReadAsStringAsync();
            using var senderSigner = new EcfXmlSigner(string.Empty, string.Empty);
            var signedSemilla = senderSigner.SignXml(semillaXml, "101000009");

            using var authForm = new MultipartFormDataContent();
            authForm.Add(new StringContent(signedSemilla, Encoding.UTF8, "text/xml"), "xml", "semilla.xml");
            var tokenResp = await _client.PostAsync("fe/autenticacion/api/validacioncertificado", authForm);
            tokenResp.EnsureSuccessStatusCode();
            var tokenDoc = new XmlDocument { XmlResolver = null };
            tokenDoc.LoadXml(await tokenResp.Content.ReadAsStringAsync());
            var seedToken = tokenDoc.SelectSingleNode("//token")?.InnerText?.Trim();
            Assert.False(string.IsNullOrWhiteSpace(seedToken));

            using var unsignedReq = new HttpRequestMessage(HttpMethod.Post, "fe/recepcion/api/ecf");
            unsignedReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", seedToken);
            var unsignedForm = new MultipartFormDataContent();
            unsignedForm.Add(new StringContent(unsignedEcf, Encoding.UTF8, "application/xml"), "xml", "ecf.xml");
            unsignedReq.Content = unsignedForm;
            var unsignedResp = await _client.SendAsync(unsignedReq);
            Assert.Equal(HttpStatusCode.BadRequest, unsignedResp.StatusCode);

            var dtdXml = "<!DOCTYPE foo [<!ELEMENT foo ANY>]>" + unsignedEcf;
            using var dtdReq = new HttpRequestMessage(HttpMethod.Post, "fe/recepcion/api/ecf");
            dtdReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", seedToken);
            var dtdForm = new MultipartFormDataContent();
            dtdForm.Add(new StringContent(dtdXml, Encoding.UTF8, "application/xml"), "xml", "ecf.xml");
            dtdReq.Content = dtdForm;
            var dtdResp = await _client.SendAsync(dtdReq);
            Assert.Equal(HttpStatusCode.BadRequest, dtdResp.StatusCode);

            var signedEcf = senderSigner.SignXml(unsignedEcf, "101000009");
            using var validReq = new HttpRequestMessage(HttpMethod.Post, "fe/recepcion/api/ecf");
            validReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", seedToken);
            var validForm = new MultipartFormDataContent();
            validForm.Add(new StringContent(signedEcf, Encoding.UTF8, "application/xml"), "xml", "ecf.xml");
            validReq.Content = validForm;
            var validResp = await _client.SendAsync(validReq);
            Assert.Equal(HttpStatusCode.OK, validResp.StatusCode);
            var arecfXml = await validResp.Content.ReadAsStringAsync();
            Assert.Contains("<ARECF>", arecfXml);
            Assert.Contains("<Signature", arecfXml);
        }

        [Fact]
        public async Task Login_RepeatedFailedAttempts_LocksOutAccountEvenWithValidPassword()
        {
            var username = $"lock_{Guid.NewGuid():N}"[..13];
            var email = $"{username}@test.com";
            var password = $"P@ss_{Guid.NewGuid():N}123!";
            using var regReq = new HttpRequestMessage(HttpMethod.Post, "api/auth/register")
            {
                Content = JsonContent.Create(new RegisterUserCommand(username, email, password))
            };
            regReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", CreateJwtForRole("Admin"));
            (await _client.SendAsync(regReq)).EnsureSuccessStatusCode();

            for (int i = 0; i < 5; i++)
            {
                var badResp = await _client.PostAsJsonAsync("api/auth/login", new LoginUserCommand(username, "WrongPass123!"));
                Assert.Equal(HttpStatusCode.Unauthorized, badResp.StatusCode);
            }

            var lockedResp = await _client.PostAsJsonAsync("api/auth/login", new LoginUserCommand(username, password));
            Assert.Equal(HttpStatusCode.Unauthorized, lockedResp.StatusCode);
        }

        [Fact]
        public async Task NoTenantClaimJwt_WithCrossTenantHeader_Returns403Forbidden()
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "api/documents/by-source/txn-cross-tenant");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", CreateJwtForRole("Admin"));
            req.Headers.Add("X-Tenant-Id", "other-company-tenant");

            var resp = await _client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }
    }
}
