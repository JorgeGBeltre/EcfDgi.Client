using System;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Xml;

using EcfDgii.Client.Domain.Entities;
using EcfDgii.Client.Domain.Exceptions;
using EcfDgii.Client.Domain.Interfaces;

namespace EcfDgii.Client.Infrastructure.Security
{
    public static class EcfSecurityUtils
    {
        public static string CalcularCodigoSeguridad(string signedXml)
        {
            var signatureValue = ExtractSignatureValue(signedXml);
            if (string.IsNullOrWhiteSpace(signatureValue) || signatureValue.Length < 6)
                throw new EcfException("El SignatureValue es inválido o tiene menos de 6 caracteres.");
            return signatureValue.Substring(0, 6);
        }

        public static string? ExtractFechaHoraFirma(string signedXml)
        {
            try
            {
                var doc = LoadSafeXmlDocument(signedXml, preserveWhitespace: false);
                var node = doc.SelectSingleNode("//FechaHoraFirma");
                return node?.InnerText?.Trim();
            }
            catch
            {
                return null;
            }
        }

        public static string ExtractSignatureValue(string signedXml)
        {
            var doc = LoadSafeXmlDocument(signedXml, preserveWhitespace: false);
            var ns = new XmlNamespaceManager(doc.NameTable);
            ns.AddNamespace("ds", "http://www.w3.org/2000/09/xmldsig#");
            var node = doc.SelectSingleNode("//ds:SignatureValue", ns);
            if (node == null)
                throw new EcfException("El XML no contiene un nodo SignatureValue. ¿Fue firmado correctamente?");
            return node.InnerText.Trim();
        }

        public static string? ExtractEmbeddedCertificateThumbprint(string? signedXml)
        {
            if (string.IsNullOrWhiteSpace(signedXml))
                return null;

            try
            {
                var doc = LoadSafeXmlDocument(signedXml, preserveWhitespace: false);
                var certNode = doc.SelectSingleNode("//*[local-name()='X509Certificate']");
                var rawBase64 = certNode?.InnerText?.Trim();
                if (string.IsNullOrWhiteSpace(rawBase64))
                    return null;

                var certBytes = Convert.FromBase64String(rawBase64);
                using var cert = X509CertificateLoader.LoadCertificate(certBytes);
                return cert.Thumbprint;
            }
            catch
            {
                return null;
            }
        }

        public static bool HasMismatchedEmbeddedCertificate(string? signedXml, IEcfXmlSigner? expectedSigner)
        {
            if (expectedSigner == null ||
                expectedSigner.UsesFallbackCertificate ||
                string.IsNullOrWhiteSpace(expectedSigner.Thumbprint) ||
                string.IsNullOrWhiteSpace(signedXml))
            {
                return false;
            }

            var embeddedThumbprint = ExtractEmbeddedCertificateThumbprint(signedXml);
            if (string.IsNullOrWhiteSpace(embeddedThumbprint))
                return true;

            return !string.Equals(embeddedThumbprint, expectedSigner.Thumbprint, StringComparison.OrdinalIgnoreCase);
        }

        public static string StripXmlSignature(string xml)
        {
            var doc = LoadSafeXmlDocument(xml, preserveWhitespace: false);
            var signatureNodes = doc.SelectNodes("//*[local-name()='Signature']");
            if (signatureNodes != null)
            {
                foreach (XmlNode sig in signatureNodes)
                {
                    sig.ParentNode?.RemoveChild(sig);
                }
            }

            return doc.OuterXml;
        }

        public static string StripXmlSignatureAndUpdateRfceSecurityCode(string rfceXml, string newSecurityCode)
        {
            var doc = LoadSafeXmlDocument(rfceXml, preserveWhitespace: false);
            var signatureNodes = doc.SelectNodes("//*[local-name()='Signature']");
            if (signatureNodes != null)
            {
                foreach (XmlNode sig in signatureNodes)
                {
                    sig.ParentNode?.RemoveChild(sig);
                }
            }

            var secCodeNode = doc.SelectSingleNode("//*[local-name()='CodigoSeguridadeCF']");
            if (secCodeNode != null)
            {
                secCodeNode.InnerText = newSecurityCode;
            }

            return doc.OuterXml;
        }

        private static XmlDocument LoadSafeXmlDocument(string xml, bool preserveWhitespace)
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            };
            using var stringReader = new StringReader(xml);
            using var xmlReader = XmlReader.Create(stringReader, settings);
            var doc = new XmlDocument
            {
                PreserveWhitespace = preserveWhitespace,
                XmlResolver = null
            };
            doc.Load(xmlReader);
            return doc;
        }

        public static string BuildTimbreUrl(string baseUrl, TimbreEcfRequest req) =>
            $"{baseUrl}?rncemisor={Encode(req.RncEmisor)}" +
            $"&rnccomprador={Encode(req.RncComprador ?? "")}" +
            $"&encf={Encode(req.ENcf)}" +
            $"&fechaemision={Encode(req.FechaEmision)}" +
            $"&montototal={Encode(req.MontoTotal.ToString("F2", CultureInfo.InvariantCulture))}" +
            $"&fechafirma={Encode(req.FechaFirma)}" +
            $"&codigoseguridad={Encode(req.CodigoSeguridad)}";

        public static string BuildTimbreFcUrl(string baseUrl, TimbreFcRequest req) =>
            $"{baseUrl}?rncemisor={Encode(req.RncEmisor)}" +
            $"&encf={Encode(req.ENcf)}" +
            $"&montototal={Encode(req.MontoTotal.ToString("F2", CultureInfo.InvariantCulture))}" +
            $"&codigoseguridad={Encode(req.CodigoSeguridad)}";

        private static string Encode(string value) =>
            Uri.EscapeDataString(value ?? string.Empty);
    }
}
