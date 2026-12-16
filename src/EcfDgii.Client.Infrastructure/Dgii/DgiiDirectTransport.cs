using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using EcfDgii.Client.Domain.Interfaces;
using EcfDgii.Client.Domain.Entities;
using EcfDgii.Client.Infrastructure.Serialization;
using EcfDgii.Client.Infrastructure.Security;

namespace EcfDgii.Client.Infrastructure.Dgii
{
    public class DgiiDirectTransport : IEcfTransport
    {
        private readonly HttpClient _httpClient;
        private readonly IEcfTokenManager? _tokenManager;
        private readonly EcfEnvironmentConfig _config;
        private readonly EcfXmlSerializer _xmlSerializer = new EcfXmlSerializer();

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        public DgiiDirectTransport(HttpClient httpClient, IEcfTokenManager? tokenManager, EcfEnvironmentConfig config)
        {
            _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
            _tokenManager = tokenManager;
            _config = config ?? throw new ArgumentNullException(nameof(config));
        }

        private async Task<HttpResponseMessage> SendWithReactiveAuthAsync(
            Func<string, HttpRequestMessage> buildRequest, CancellationToken ct, bool isIdempotentQuery = false)
        {
            var token = _tokenManager != null ? await _tokenManager.GetTokenAsync(ct) : string.Empty;
            HttpResponseMessage response;
            int retryCount = 0;
            const int maxRetries = 2;

            while (true)
            {
                try
                {
                    response = await _httpClient.SendAsync(buildRequest(token), ct);
                }
                catch (Exception ex) when (isIdempotentQuery && retryCount < maxRetries && !ct.IsCancellationRequested &&
                    (ex is IOException || (ex is HttpRequestException httpEx && httpEx.StatusCode is null)))
                {
                    retryCount++;
                    await Task.Delay(TimeSpan.FromMilliseconds(150 * Math.Pow(2, retryCount)), ct);
                    continue;
                }

                if (response.StatusCode == HttpStatusCode.Unauthorized && _tokenManager != null)
                {
                    response.Dispose();
                    await _tokenManager.InvalidateAsync(ct);
                    var freshToken = await _tokenManager.GetTokenAsync(ct);
                    response = await _httpClient.SendAsync(buildRequest(freshToken), ct);
                    break;
                }

                if (isIdempotentQuery &&
                    (response.StatusCode == HttpStatusCode.BadGateway ||
                     response.StatusCode == HttpStatusCode.ServiceUnavailable ||
                     response.StatusCode == HttpStatusCode.GatewayTimeout) &&
                    retryCount < maxRetries)
                {
                    retryCount++;
                    response.Dispose();
                    await Task.Delay(TimeSpan.FromMilliseconds(150 * Math.Pow(2, retryCount)), ct);
                    continue;
                }

                break;
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync(ct);
                var sanitized = System.Text.RegularExpressions.Regex.Replace(errorBody, @"<[^>]+>|[\r\n\t]+", " ").Trim();
                if (sanitized.Length > 150)
                {
                    sanitized = sanitized[..150] + "...";
                }
                throw new HttpRequestException(
                    string.IsNullOrWhiteSpace(sanitized)
                        ? $"DGII request failed with status {(int)response.StatusCode} ({response.ReasonPhrase})."
                        : $"DGII request failed with status {(int)response.StatusCode} ({response.ReasonPhrase}): {sanitized}",
                    null,
                    response.StatusCode);
            }
            return response;
        }

        public async Task<EcfRecepcionResponse> SendEcfAsync(string xmlContent, string fileName, CancellationToken ct = default)
        {
            using var response = await SendWithReactiveAuthAsync(token =>
            {
                var request = new HttpRequestMessage(HttpMethod.Post, $"{_config.RecepcionUrl}/api/facturaselectronicas");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                var content = new MultipartFormDataContent
                {
                    { new StringContent(xmlContent, Encoding.UTF8, "text/xml"), "xml", fileName }
                };
                request.Content = content;
                return request;
            }, ct);

            var responseBody = await response.Content.ReadAsStringAsync(ct);

            if (response.Content.Headers.ContentType?.MediaType == "application/xml" || responseBody.TrimStart().StartsWith("<"))
            {
                return _xmlSerializer.Deserialize<EcfRecepcionResponse>(responseBody);
            }

            return JsonSerializer.Deserialize<EcfRecepcionResponse>(responseBody, JsonOptions)!;
        }

        public async Task<RfceRecepcionResponse> SendRfceAsync(string xmlContent, string fileName, CancellationToken ct = default)
        {
            using var response = await SendWithReactiveAuthAsync(token =>
            {
                var request = new HttpRequestMessage(HttpMethod.Post, $"{_config.RecepcionFcUrl}/api/recepcion/ecf");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                var content = new MultipartFormDataContent
                {
                    { new StringContent(xmlContent, Encoding.UTF8, "text/xml"), "xml", fileName }
                };
                request.Content = content;
                return request;
            }, ct);

            var responseBody = await response.Content.ReadAsStringAsync(ct);

            if (response.Content.Headers.ContentType?.MediaType == "application/xml" || responseBody.TrimStart().StartsWith("<"))
            {
                return _xmlSerializer.Deserialize<RfceRecepcionResponse>(responseBody);
            }

            return JsonSerializer.Deserialize<RfceRecepcionResponse>(responseBody, JsonOptions)!;
        }

        public async Task<ConsultaResultadoResponse> ConsultarResultadoAsync(string trackId, CancellationToken ct = default)
        {
            var encodedTrackId = Uri.EscapeDataString(trackId ?? string.Empty);
            using var response = await SendWithReactiveAuthAsync(token =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, $"{_config.ConsultaResultadoUrl}/api/consultas/estado?trackid={encodedTrackId}");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                return request;
            }, ct, isIdempotentQuery: true);

            var responseBody = await response.Content.ReadAsStringAsync(ct);
            return JsonSerializer.Deserialize<ConsultaResultadoResponse>(responseBody, JsonOptions)!;
        }

        public async Task<ConsultaEstadoResponse> ConsultarEstadoAsync(ConsultaEstadoRequest req, CancellationToken ct = default)
        {
            var url = $"{_config.ConsultaEstadoUrl}/api/consultas/estado?rncemisor={Uri.EscapeDataString(req.RncEmisor ?? string.Empty)}&ncfelectronico={Uri.EscapeDataString(req.ENcf ?? string.Empty)}";
            if (!string.IsNullOrEmpty(req.RncComprador)) url += $"&rnccomprador={Uri.EscapeDataString(req.RncComprador)}";
            if (!string.IsNullOrEmpty(req.CodigoSeguridad)) url += $"&codigoseguridad={Uri.EscapeDataString(req.CodigoSeguridad)}";

            using var response = await SendWithReactiveAuthAsync(token =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                return request;
            }, ct, isIdempotentQuery: true);

            var responseBody = await response.Content.ReadAsStringAsync(ct);
            return JsonSerializer.Deserialize<ConsultaEstadoResponse>(responseBody, JsonOptions)!;
        }

        public async Task<List<TrackIdDetalle>> ConsultarTrackIdsAsync(string rncEmisor, string eNcf, CancellationToken ct = default)
        {
            var encodedRnc = Uri.EscapeDataString(rncEmisor ?? string.Empty);
            var encodedEncf = Uri.EscapeDataString(eNcf ?? string.Empty);
            using var response = await SendWithReactiveAuthAsync(token =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, $"{_config.ConsultaTrackIdsUrl}/api/trackids/consulta?rncemisor={encodedRnc}&encf={encodedEncf}");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                return request;
            }, ct, isIdempotentQuery: true);

            var responseBody = await response.Content.ReadAsStringAsync(ct);
            return JsonSerializer.Deserialize<List<TrackIdDetalle>>(responseBody, JsonOptions)!;
        }

        public async Task<RfceConsultaResponse> ConsultarRfceAsync(string rncEmisor, string eNcf, string codigoSeguridad, CancellationToken ct = default)
        {
            var encodedRnc = Uri.EscapeDataString(rncEmisor ?? string.Empty);
            var encodedEncf = Uri.EscapeDataString(eNcf ?? string.Empty);
            var encodedSec = Uri.EscapeDataString(codigoSeguridad ?? string.Empty);
            using var response = await SendWithReactiveAuthAsync(token =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, $"{_config.ConsultaRfceUrl}/api/Consultas/Consulta?RNC_Emisor={encodedRnc}&ENCF={encodedEncf}&Cod_Seguridad_eCF={encodedSec}");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                return request;
            }, ct, isIdempotentQuery: true);

            var responseBody = await response.Content.ReadAsStringAsync(ct);
            return JsonSerializer.Deserialize<RfceConsultaResponse>(responseBody, JsonOptions)!;
        }

        public async Task<AprobacionComercialResponse> SendAprobacionComercialAsync(string xmlContent, string fileName, CancellationToken ct = default)
        {
            using var response = await SendWithReactiveAuthAsync(token =>
            {
                var request = new HttpRequestMessage(HttpMethod.Post, $"{_config.AprobacionComercialUrl}/api/aprobacioncomercial");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                var content = new MultipartFormDataContent
                {
                    { new StringContent(xmlContent, Encoding.UTF8, "text/xml"), "xml", fileName }
                };
                request.Content = content;
                return request;
            }, ct);

            var responseBody = await response.Content.ReadAsStringAsync(ct);
            if (string.IsNullOrWhiteSpace(responseBody))
            {
                return new AprobacionComercialResponse { Estado = "Aceptado", Codigo = "1" };
            }

            try
            {
                return JsonSerializer.Deserialize<AprobacionComercialResponse>(responseBody, JsonOptions)
                    ?? new AprobacionComercialResponse { Estado = responseBody };
            }
            catch
            {
                return new AprobacionComercialResponse { Estado = responseBody, Codigo = response.IsSuccessStatusCode ? "1" : "2" };
            }
        }

        public async Task<AnulacionResponse> AnularRangosAsync(string xmlContent, CancellationToken ct = default)
        {
            using var response = await SendWithReactiveAuthAsync(token =>
            {
                var request = new HttpRequestMessage(HttpMethod.Post, $"{_config.AnulacionRangosUrl}/api/operaciones/anularrango");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                request.Content = new StringContent(xmlContent, Encoding.UTF8, "text/xml");
                return request;
            }, ct);

            var responseBody = await response.Content.ReadAsStringAsync(ct);
            return JsonSerializer.Deserialize<AnulacionResponse>(responseBody, JsonOptions)!;
        }

        private async Task<T> SendUnauthenticatedGetAsync<T>(string url, CancellationToken ct) where T : new()
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var response = await _httpClient.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync(ct);
                var truncated = errorBody.Length > 200 ? errorBody[..200] : errorBody;
                throw new HttpRequestException($"DGII Error ({(int)response.StatusCode} {response.ReasonPhrase}): {truncated}");
            }

            var responseBody = await response.Content.ReadAsStringAsync(ct);
            try
            {
                var result = JsonSerializer.Deserialize<T>(responseBody, JsonOptions);
                return result ?? new T();
            }
            catch (JsonException ex)
            {
                var truncated = responseBody.Length > 200 ? responseBody[..200] : responseBody;
                throw new HttpRequestException($"Error deserializando respuesta DGII ({(int)response.StatusCode}): {truncated}", ex);
            }
        }

        public async Task<List<DirectorioContribuyente>> ConsultarDirectorioAsync(CancellationToken ct = default)
        {
            return await SendUnauthenticatedGetAsync<List<DirectorioContribuyente>>($"{_config.DirectorioUrl}/api/consultas/listado", ct);
        }

        public async Task<DirectorioContribuyente> ConsultarDirectorioPorRncAsync(string rnc, CancellationToken ct = default)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{_config.DirectorioUrl}/api/consultas/obtenerdirectorioporrnc?RNC={rnc}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var response = await _httpClient.SendAsync(request, ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new DirectorioContribuyente { Rnc = rnc, Nombre = "No encontrado" };
            }

            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync(ct);
                var truncated = errorBody.Length > 200 ? errorBody[..200] : errorBody;
                throw new HttpRequestException($"DGII Error ({(int)response.StatusCode} {response.ReasonPhrase}): {truncated}");
            }

            var responseBody = await response.Content.ReadAsStringAsync(ct);
            try
            {
                var result = JsonSerializer.Deserialize<DirectorioContribuyente>(responseBody, JsonOptions);
                return result ?? new DirectorioContribuyente { Rnc = rnc, Nombre = "No encontrado" };
            }
            catch (JsonException ex)
            {
                var truncated = responseBody.Length > 200 ? responseBody[..200] : responseBody;
                throw new HttpRequestException($"Error deserializando respuesta DGII ({(int)response.StatusCode}): {truncated}", ex);
            }
        }

        public async Task<TimbreResponse> ConsultarTimbreAsync(TimbreEcfRequest req, CancellationToken ct = default)
        {
            var url = EcfSecurityUtils.BuildTimbreUrl(_config.TimbreUrl, req);
            return await SendUnauthenticatedGetAsync<TimbreResponse>(url, ct);
        }

        public async Task<TimbreFcResponse> ConsultarTimbreFcAsync(TimbreFcRequest req, CancellationToken ct = default)
        {
            var url = EcfSecurityUtils.BuildTimbreFcUrl(_config.TimbreFcUrl, req);
            return await SendUnauthenticatedGetAsync<TimbreFcResponse>(url, ct);
        }

        private async Task<T> SendStatusServiceGetAsync<T>(string url, CancellationToken ct) where T : new()
        {
            if (_tokenManager == null)
            {
                return await SendUnauthenticatedGetAsync<T>(url, ct);
            }

            var token = await _tokenManager.GetTokenAsync(ct);
            using var apikeyReq = new HttpRequestMessage(HttpMethod.Get, url);
            apikeyReq.Headers.TryAddWithoutValidation("Authorization", $"Apikey {token}");
            apikeyReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var response = await _httpClient.SendAsync(apikeyReq, ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                response.Dispose();
                using var bearerReq = new HttpRequestMessage(HttpMethod.Get, url);
                bearerReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                bearerReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                response = await _httpClient.SendAsync(bearerReq, ct);

                if (response.StatusCode == HttpStatusCode.Unauthorized)
                {
                    response.Dispose();
                    await _tokenManager.InvalidateAsync(ct);
                    var freshToken = await _tokenManager.GetTokenAsync(ct);
                    using var retryReq = new HttpRequestMessage(HttpMethod.Get, url);
                    retryReq.Headers.TryAddWithoutValidation("Authorization", $"Apikey {freshToken}");
                    retryReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    response = await _httpClient.SendAsync(retryReq, ct);
                }
            }

            using (response)
            {
                if (!response.IsSuccessStatusCode)
                {
                    var errorBody = await response.Content.ReadAsStringAsync(ct);
                    var truncated = errorBody.Length > 200 ? errorBody[..200] : errorBody;
                    throw new HttpRequestException($"DGII Error ({(int)response.StatusCode} {response.ReasonPhrase}): {truncated}");
                }

                var responseBody = await response.Content.ReadAsStringAsync(ct);
                var result = JsonSerializer.Deserialize<T>(responseBody, JsonOptions);
                return result ?? new T();
            }
        }

        public async Task<List<EstatusServicio>> ConsultarEstatusServiciosAsync(CancellationToken ct = default)
        {
            return await SendStatusServiceGetAsync<List<EstatusServicio>>($"{_config.EstatusServiciosUrl}/api/estatusservicios/obtenerestatus", ct);
        }

        public async Task<List<VentanaMantenimiento>> ConsultarVentanasMantenimientoAsync(CancellationToken ct = default)
        {
            return await SendStatusServiceGetAsync<List<VentanaMantenimiento>>($"{_config.EstatusServiciosUrl}/api/estatusservicios/obtenerventanasmantenimiento", ct);
        }

        public async Task<string> VerificarEstadoAmbienteAsync(AmbienteEnum ambiente, CancellationToken ct = default)
        {
            int ambienteId = ambiente switch
            {
                AmbienteEnum.PreCertificacion => 1,
                AmbienteEnum.Produccion => 2,
                AmbienteEnum.Certificacion => 3,
                _ => 1
            };

            using var request = new HttpRequestMessage(HttpMethod.Get, $"{_config.EstatusServiciosUrl}/api/estatusservicios/verificarestado?ambiente={ambienteId}");
            using var response = await _httpClient.SendAsync(request, ct);
            return await response.Content.ReadAsStringAsync(ct);
        }
    }
}
