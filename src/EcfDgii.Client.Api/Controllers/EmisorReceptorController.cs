using System;
using System.Buffers;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Threading.Tasks;
using System.Xml;
using EcfDgii.Client.Domain.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace EcfDgii.Client.Api.Controllers
{
    [ApiController]
    [Authorize(Policy = "UserOrWorker")]
    [EnableRateLimiting("fe-receptor")]
    public class EmisorReceptorController : ControllerBase
    {
        private const int MaxSeedXmlBytes = 524_288;
        private const int MaxEcfXmlBytes = 2_097_152;
        private const string SeedCachePrefix = "er:seed:";
        private const string TokenCachePrefix = "er:token:";
        private static readonly object SeedConsumeLock = new();
        private static readonly TimeZoneInfo DominicanTimeZone = ResolveDominicanTimeZone();

        private static TimeZoneInfo ResolveDominicanTimeZone()
        {
            foreach (var id in new[] { "America/Santo_Domingo", "SA Western Standard Time" })
            {
                try
                {
                    return TimeZoneInfo.FindSystemTimeZoneById(id);
                }
                catch
                {
                }
            }
            return TimeZoneInfo.CreateCustomTimeZone("AST-DO", TimeSpan.FromHours(-4), "Atlantic Standard Time", "AST");
        }

        private static DateTimeOffset GetDominicanNow() => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, DominicanTimeZone);

        private readonly ITenantSignerResolver _signerResolver;
        private readonly IEcfXmlSigner _defaultSigner;
        private readonly IMemoryCache _memoryCache;
        private readonly ILogger<EmisorReceptorController> _logger;

        public EmisorReceptorController(
            ITenantSignerResolver signerResolver,
            IEcfXmlSigner defaultSigner,
            IMemoryCache memoryCache,
            ILogger<EmisorReceptorController> logger)
        {
            _signerResolver = signerResolver;
            _defaultSigner = defaultSigner;
            _memoryCache = memoryCache;
            _logger = logger;
        }

        [AllowAnonymous]
        [RequestSizeLimit(MaxEcfXmlBytes)]
        [HttpPost("fe/recepcion/api/ecf")]
        [Consumes("multipart/form-data")]
        public async Task<IActionResult> RecepcioneCF(IFormFile xml)
        {
            if (!IsAuthorizedEmisorReceptorRequest())
            {
                return Unauthorized("Token de autenticación requerido o inválido.");
            }

            if (xml == null || xml.Length <= 0 || xml.Length > MaxEcfXmlBytes)
            {
                return BadRequest("Archivo XML no provisto o excede el límite permitido.");
            }

            try
            {
                var rawBytes = await ReadBoundedBytesAsync(xml, MaxEcfXmlBytes);
                if (rawBytes == null || !TryLoadAndVerifySignedXml(rawBytes, MaxEcfXmlBytes, out var doc))
                {
                    return BadRequest("El XML provisto es inválido o su firma digital no pudo verificarse.");
                }

                if (!string.Equals(doc.DocumentElement?.LocalName, "ECF", StringComparison.Ordinal))
                {
                    return BadRequest("El elemento raíz debe ser ECF.");
                }

                var ns = new XmlNamespaceManager(doc.NameTable);
                var rncEmisor = doc.SelectSingleNode("//RNCEmisor", ns)?.InnerText?.Trim() ?? string.Empty;
                var rncComprador = doc.SelectSingleNode("//RNCComprador", ns)?.InnerText?.Trim() ?? string.Empty;
                var encf = doc.SelectSingleNode("//eNCF", ns)?.InnerText?.Trim() ?? string.Empty;

                if (string.IsNullOrEmpty(rncEmisor) || string.IsNullOrEmpty(encf) || string.IsNullOrEmpty(rncComprador))
                {
                    return BadRequest("El XML de e-CF provisto no contiene las etiquetas obligatorias RNCEmisor, RNCComprador o eNCF.");
                }

                if (!System.Text.RegularExpressions.Regex.IsMatch(rncEmisor, @"^\d{9,11}$") ||
                    !System.Text.RegularExpressions.Regex.IsMatch(rncComprador, @"^\d{9,11}$") ||
                    !System.Text.RegularExpressions.Regex.IsMatch(encf, @"^[EBF]\d{10,12}$"))
                {
                    return BadRequest("Formato inválido de RNCEmisor, RNCComprador o eNCF en el XML provisto.");
                }

                var signer = await _signerResolver.ResolveSignerAsync(rncComprador);
                if (signer == null || (signer == _defaultSigner && !signer.ValidateCertificateSn(rncComprador)))
                {
                    return BadRequest("No fue posible procesar el comprobante recibido.");
                }

                var arecfBuilder = new StringBuilder();
                arecfBuilder.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
                arecfBuilder.AppendLine("<ARECF>");
                arecfBuilder.AppendLine("  <DetalleAcusedeRecibo>");
                arecfBuilder.AppendLine("    <Version>1.0</Version>");
                arecfBuilder.AppendLine($"    <RNCEmisor>{System.Security.SecurityElement.Escape(rncEmisor)}</RNCEmisor>");
                arecfBuilder.AppendLine($"    <RNCComprador>{System.Security.SecurityElement.Escape(rncComprador)}</RNCComprador>");
                arecfBuilder.AppendLine($"    <eNCF>{System.Security.SecurityElement.Escape(encf)}</eNCF>");
                arecfBuilder.AppendLine("    <Estado>0</Estado>");
                var fechaHora = GetDominicanNow().ToString("dd-MM-yyyy HH:mm:ss");
                arecfBuilder.AppendLine($"    <FechaHoraAcuseRecibo>{fechaHora}</FechaHoraAcuseRecibo>");
                arecfBuilder.AppendLine("  </DetalleAcusedeRecibo>");
                arecfBuilder.AppendLine("</ARECF>");

                var unsignedArecf = arecfBuilder.ToString();
                var signedArecf = signer.SignXml(unsignedArecf, rncComprador);

                _logger.LogInformation("e-CF recibido y ARECF emitido correctamente para RNC Comprador {RncComprador}, eNCF {eNCF}, Emisor {RncEmisor}", rncComprador, encf, rncEmisor);

                return Content(signedArecf, "application/xml", Encoding.UTF8);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error al procesar la recepción de e-CF");
                return BadRequest("Error al procesar la recepción de e-CF.");
            }
        }

        [AllowAnonymous]
        [RequestSizeLimit(MaxEcfXmlBytes)]
        [HttpPost("fe/aprobacioncomercial/api/ecf")]
        [Consumes("multipart/form-data")]
        public async Task<IActionResult> AprobacionComercial(IFormFile xml)
        {
            if (!IsAuthorizedEmisorReceptorRequest())
            {
                return Unauthorized("Token de autenticación requerido o inválido.");
            }

            if (xml == null || xml.Length <= 0 || xml.Length > MaxEcfXmlBytes)
            {
                return BadRequest("Archivo XML de aprobación comercial no provisto o excede el límite permitido.");
            }

            try
            {
                var rawBytes = await ReadBoundedBytesAsync(xml, MaxEcfXmlBytes);
                if (rawBytes == null || !TryLoadAndVerifySignedXml(rawBytes, MaxEcfXmlBytes, out var doc))
                {
                    return BadRequest("Archivo XML de aprobación comercial inválido o firma digital no verificable.");
                }

                var rootName = doc.DocumentElement?.LocalName;
                if (!string.Equals(rootName, "ACECF", StringComparison.Ordinal) &&
                    !string.Equals(rootName, "AprobacionComercial", StringComparison.Ordinal))
                {
                    return BadRequest("Elemento raíz de aprobación comercial inválido.");
                }

                return Ok();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error al procesar la aprobación comercial");
                return BadRequest("Error al procesar la aprobación comercial.");
            }
        }

        [AllowAnonymous]
        [HttpGet("fe/autenticacion/api/semilla")]
        public IActionResult GetSemilla()
        {
            var seedVal = Guid.NewGuid().ToString();
            _memoryCache.Set(
                SeedCachePrefix + seedVal,
                true,
                new MemoryCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5),
                    Size = 1
                });

            var fecha = GetDominicanNow().ToString("yyyy-MM-ddTHH:mm:ss.ffffffzzz");
            var xml = $"<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
                      $"<SemillaModel xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\">\n" +
                      $"  <valor>{seedVal}</valor>\n" +
                      $"  <fecha>{fecha}</fecha>\n" +
                      $"</SemillaModel>";

            return Content(xml, "application/xml", Encoding.UTF8);
        }

        [AllowAnonymous]
        [RequestSizeLimit(MaxSeedXmlBytes)]
        [HttpPost("fe/autenticacion/api/validacioncertificado")]
        [Consumes("multipart/form-data")]
        public async Task<IActionResult> ValidarSemilla(IFormFile xml)
        {
            if (xml == null || xml.Length <= 0 || xml.Length > MaxSeedXmlBytes)
            {
                return BadRequest("Archivo XML de semilla firmada no provisto o excede el límite permitido.");
            }

            try
            {
                var rawBytes = await ReadBoundedBytesAsync(xml, MaxSeedXmlBytes);
                if (rawBytes == null || !TryLoadAndVerifySignedXml(rawBytes, MaxSeedXmlBytes, out var doc))
                {
                    return BadRequest("Fallo en validación de certificado o firma digital de semilla.");
                }

                if (!string.Equals(doc.DocumentElement?.LocalName, "SemillaModel", StringComparison.Ordinal))
                {
                    return BadRequest("El documento recibido no corresponde a un SemillaModel válido.");
                }

                var seedVal = doc.SelectSingleNode("//*[local-name()='valor']")?.InnerText?.Trim();
                if (string.IsNullOrWhiteSpace(seedVal) || !TryConsumeIssuedSeed(seedVal))
                {
                    return BadRequest("La semilla proporcionada es inválida, expiró o ya fue utilizada.");
                }

                var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
                _memoryCache.Set(
                    TokenCachePrefix + token,
                    true,
                    new MemoryCacheEntryOptions
                    {
                        AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1),
                        Size = 1
                    });

                var expira = DateTime.UtcNow.AddHours(1).ToString("yyyy-MM-ddTHH:mm:ssZ");
                var expedido = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");

                if (Request.Headers.Accept.ToString().Contains("application/json", StringComparison.OrdinalIgnoreCase))
                {
                    return Ok(new { token, expira, expedido });
                }

                var xmlResponse = $"<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
                                  $"<RespuestaAutenticacion>\n" +
                                  $"  <token>{token}</token>\n" +
                                  $"  <expira>{expira}</expira>\n" +
                                  $"  <expedido>{expedido}</expedido>\n" +
                                  $"</RespuestaAutenticacion>";

                return Content(xmlResponse, "application/xml", Encoding.UTF8);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Fallo en validación de certificado");
                return BadRequest("Fallo en validación de certificado.");
            }
        }

        private bool TryConsumeIssuedSeed(string seedVal)
        {
            var cacheKey = SeedCachePrefix + seedVal;
            lock (SeedConsumeLock)
            {
                if (!_memoryCache.TryGetValue(cacheKey, out _))
                {
                    return false;
                }
                _memoryCache.Remove(cacheKey);
                return true;
            }
        }

        private bool IsAuthorizedEmisorReceptorRequest()
        {
            if (User?.Identity?.IsAuthenticated == true)
            {
                return true;
            }

            var authHeader = Request.Headers.Authorization.ToString();
            if (string.IsNullOrWhiteSpace(authHeader))
            {
                return false;
            }

            string? token = null;
            if (authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                token = authHeader["Bearer ".Length..].Trim();
            }
            else if (authHeader.StartsWith("Apikey ", StringComparison.OrdinalIgnoreCase))
            {
                token = authHeader["Apikey ".Length..].Trim();
            }

            if (string.IsNullOrWhiteSpace(token) || token.Length > 256)
            {
                return false;
            }

            return _memoryCache.TryGetValue(TokenCachePrefix + token, out _);
        }

        private static async Task<byte[]?> ReadBoundedBytesAsync(IFormFile file, int maxBytes)
        {
            await using var stream = file.OpenReadStream();
            using var ms = new MemoryStream(Math.Min((int)Math.Max(file.Length, 1024), maxBytes));
            var buffer = ArrayPool<byte>.Shared.Rent(8192);
            try
            {
                var total = 0;
                while (true)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length));
                    if (read == 0)
                    {
                        break;
                    }
                    total += read;
                    if (total > maxBytes)
                    {
                        return null;
                    }
                    ms.Write(buffer, 0, read);
                }
                return total == 0 ? null : ms.ToArray();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private static bool TryLoadSafeXml(byte[] rawBytes, int maxChars, bool preserveWhitespace, out XmlDocument doc)
        {
            doc = new XmlDocument { PreserveWhitespace = preserveWhitespace, XmlResolver = null };
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersFromEntities = 0,
                MaxCharactersInDocument = maxChars
            };

            using var ms = new MemoryStream(rawBytes, writable: false);
            using var xmlReader = XmlReader.Create(ms, settings);
            doc.Load(xmlReader);
            return doc.DocumentElement != null;
        }

        private static bool TryLoadAndVerifySignedXml(byte[] rawBytes, int maxChars, out XmlDocument verifiedDoc)
        {
            if (TryLoadSafeXml(rawBytes, maxChars, preserveWhitespace: true, out var docPreserved) &&
                VerifyEnvelopedXmlSignature(docPreserved))
            {
                verifiedDoc = docPreserved;
                return true;
            }

            if (TryLoadSafeXml(rawBytes, maxChars, preserveWhitespace: false, out var docCompact) &&
                VerifyEnvelopedXmlSignature(docCompact))
            {
                verifiedDoc = docCompact;
                return true;
            }

            verifiedDoc = new XmlDocument { XmlResolver = null };
            return false;
        }

        private static bool VerifyEnvelopedXmlSignature(XmlDocument doc)
        {
            var signatureNodes = doc.GetElementsByTagName("Signature", SignedXml.XmlDsigNamespaceUrl);
            if (signatureNodes.Count != 1 || signatureNodes[0] is not XmlElement signatureElement)
            {
                return false;
            }

            if (!ReferenceEquals(signatureElement.ParentNode, doc.DocumentElement))
            {
                return false;
            }

            var signedXml = new SignedXml(doc);
            signedXml.LoadXml(signatureElement);

            if (signedXml.SignedInfo?.References == null || signedXml.SignedInfo.References.Count != 1)
            {
                return false;
            }

            if (signedXml.SignedInfo.References[0] is not Reference rootRef || !string.IsNullOrEmpty(rootRef.Uri))
            {
                return false;
            }

            var hasEnvelopedTransform = false;
            if (rootRef.TransformChain != null)
            {
                foreach (Transform transform in rootRef.TransformChain)
                {
                    if (string.Equals(transform.Algorithm, SignedXml.XmlDsigEnvelopedSignatureTransformUrl, StringComparison.Ordinal))
                    {
                        hasEnvelopedTransform = true;
                        break;
                    }
                }
            }
            if (!hasEnvelopedTransform)
            {
                return false;
            }

            var certNode = signatureElement.SelectSingleNode(".//*[local-name()='X509Certificate' and namespace-uri()='http://www.w3.org/2000/09/xmldsig#']");
            var rawCertBase64 = certNode?.InnerText?.Trim();
            if (string.IsNullOrWhiteSpace(rawCertBase64))
            {
                return false;
            }

            using var signingCert = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(rawCertBase64));
            var nowUtc = DateTime.UtcNow;
            if (nowUtc < signingCert.NotBefore.ToUniversalTime().AddMinutes(-5) ||
                nowUtc > signingCert.NotAfter.ToUniversalTime().AddMinutes(5))
            {
                return false;
            }

            return signedXml.CheckSignature(signingCert, verifySignatureOnly: true);
        }
    }
}
