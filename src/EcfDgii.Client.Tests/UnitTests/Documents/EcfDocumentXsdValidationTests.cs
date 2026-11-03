using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using EcfDgii.Client.Api.Controllers;
using EcfDgii.Client.Application.Documents.Dto;
using EcfDgii.Client.Domain.Entities;
using EcfDgii.Client.Domain.Interfaces;
using EcfDgii.Client.Infrastructure.Configuration;
using EcfDgii.Client.Infrastructure.Persistence;
using EcfDgii.Client.Infrastructure.Security;
using EcfDgii.Client.Infrastructure.Serialization;
using EcfDgii.Client.Shared.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace EcfDgii.Client.UnitTests.Documents
{
    /// <summary>
    /// Validates the ACTUAL generated e-CF XML — signed with a real EcfXmlSigner (not a mock), so the
    /// ds:Signature element lands exactly where DocumentsController.SignAndSendAsync really puts it
    /// (appended as the last child of the root &lt;ECF&gt; element, per EcfXmlSigner.SignXml) — against
    /// DGII's own published XSD schemas (checked into this repo under "Documentación Técnica (XSD)").
    ///
    /// An xs:sequence-based schema is ORDER-sensitive: if InformacionReferencia or Retencion (added
    /// this round for tipo 34/41; their placement was inferred from the spec's field-level
    /// obligatoriedad tables, not a worked XML example) are in the wrong position, this fails
    /// immediately with a precise line/element error — the only way to convert that inference into a
    /// verified fact without spending a real submission attempt against Certificación.
    ///
    /// This file now ALSO exercises the real pre-signature validation gate DocumentsController runs
    /// when EcfClientOptions:ValidateSchemasLocal/XsdDirectoryPath are configured (previously that
    /// capability existed only in EcfClient.SendEcfAsync — post-signature, and silently never
    /// activated because nothing ever set XsdDirectoryPath). The Tipo31/34/41 tests above additionally
    /// still directly call EcfSchemaValidator against the stored XML as a second, independent check.
    /// </summary>
    public class EcfDocumentXsdValidationTests
    {
        private static string FindRepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "EcfDgii.Client.slnx")))
            {
                dir = dir.Parent;
            }
            if (dir == null)
            {
                throw new InvalidOperationException(
                    $"Could not locate repo root (EcfDgii.Client.slnx) walking up from {AppContext.BaseDirectory}.");
            }
            return dir.FullName;
        }

        private static string XsdDir() =>
            Path.Combine(FindRepoRoot(), "Documentación Técnica (XSD)");

        private static string XsdPath(string fileName) =>
            Path.Combine(XsdDir(), fileName);

        private static ApplicationDbContext NewDb() =>
            new(new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

        private static (DocumentsController Controller, ApplicationDbContext Db, Mock<IEcfXmlSignerSpy> SignerSpy, Mock<IEcfClient> EcfClientMock) MakeRealController(
            string nextEncf, bool enableXsdGate = true, bool useFallbackCertificate = false)
        {
            var db = NewDb();
            var sequenceManagerMock = new Mock<IEcfSequenceManager>();
            sequenceManagerMock.Setup(s => s.GetNextEncfAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(nextEncf);
            var ecfClientMock = new Mock<IEcfClient>();
            ecfClientMock.Setup(c => c.SendEcfAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new EcfRecepcionResponse { TrackId = "TRACK-XSD" });

            // Export/reload rather than hand the ephemeral cert straight to EcfXmlSigner: the
            // in-memory cert's private-key handle is tied to the RSA instance's lifetime, which is
            // disposed when this factory method returns — well before the test actually signs a
            // document. Reloading from exported PFX bytes gives the signer its own independent handle.
            using var caRsa = RSA.Create(2048);
            var caReq = new CertificateRequest("CN=Test Root CA, O=Test CA, C=DO", caRsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            caReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: true, hasPathLengthConstraint: false, pathLengthConstraint: 0, critical: true));
            using var caCert = caReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(5));

            using var leafRsa = RSA.Create(2048);
            var leafReq = new CertificateRequest("CN=101000000, O=EXAMPLE TAXPAYER SRL, C=DO", leafRsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var serial = new byte[] { 1, 2, 3, 4 };
            using var leafCert = leafReq.Create(caCert, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1), serial);
            using var leafCertWithKey = leafCert.CopyWithPrivateKey(leafRsa);
            var certBytes = leafCertWithKey.Export(X509ContentType.Pfx, "test-pass");
            var cert = X509CertificateLoader.LoadPkcs12(certBytes, "test-pass", X509KeyStorageFlags.Exportable | X509KeyStorageFlags.EphemeralKeySet);
            var realSigner = useFallbackCertificate
                ? new EcfXmlSigner(pfxPath: "", pfxPassword: "")
                : new EcfXmlSigner(cert);

            // Spies on the real signer so a test can assert the pre-signature XSD gate short-circuits
            // BEFORE ever calling it — a structurally-broken document must never reach signing/DGII.
            var signerSpyMock = new Mock<IEcfXmlSignerSpy> { CallBase = false };
            signerSpyMock.Setup(s => s.SignXml(It.IsAny<string>(), It.IsAny<string>()))
                .Returns((string xml, string rnc) => realSigner.SignXml(xml, rnc));
            signerSpyMock.Setup(s => s.ValidateCertificateSn(It.IsAny<string>())).Returns(true);
            signerSpyMock.Setup(s => s.UsesFallbackCertificate).Returns(() => realSigner.UsesFallbackCertificate);

            var clockMock = new Mock<IClock>();
            clockMock.Setup(c => c.UtcNow).Returns(() => DateTimeOffset.UtcNow.AddDays(1));
            var emisorOptions = Options.Create(new EcfEmisorOptions { Rnc = "101000000", RazonSocial = "EXAMPLE TAXPAYER SRL" });

            var ecfClientOptions = Options.Create(new EcfClientOptions
            {
                ValidateSchemasLocal = enableXsdGate,
                XsdDirectoryPath = enableXsdGate ? XsdDir() : null,
            });

            var controller = new DocumentsController(
                db, sequenceManagerMock.Object, ecfClientMock.Object, signerSpyMock.Object,
                NullLogger<DocumentsController>.Instance, clockMock.Object, emisorOptions,
                new EcfSchemaValidator(), ecfClientOptions)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };
            return (controller, db, signerSpyMock, ecfClientMock);
        }

        /// <summary>Lets Moq spy on IEcfXmlSigner calls while delegating to a real signer underneath.</summary>
        public interface IEcfXmlSignerSpy : IEcfXmlSigner;

        [Fact]
        public async Task Tipo31_GeneratedXml_IsValidAgainstDgiiXsd()
        {
            var (controller, db, _, _) = MakeRealController("E310000000801");
            var dto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-XSD-31", EditSequence = "1" },
                TipoComprobante = "E31",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000", RazonSocialEmisor = "EXAMPLE TAXPAYER",
                    RncComprador = "130000000", RazonSocialComprador = "Cliente de Prueba",
                },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 100, MontoItbis = 18, MontoTotal = 118 },
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.True(result is AcceptedResult, (result as BadRequestObjectResult)?.Value?.ToString() ?? result.GetType().Name);

            var stored = await db.EcfDocuments.SingleAsync();
            var validation = new EcfSchemaValidator().Validate(stored.SignedXmlContent!, XsdPath("e-CF 31 v.1.0.xsd"));

            Assert.True(validation.IsValid, string.Join("\n", validation.Errors));
        }

        [Fact]
        public async Task Tipo31_WithIsoFechaEmision_AsErpConnectorActuallySendsIt_IsNormalizedAndValidAgainstDgiiXsd()
        {
            // Every other test in this file leaves Header.FechaEmision null, which falls through to
            // BuildXmlFromCanonical's own dd-MM-yyyy default — so the whole suite was green while the
            // ONE format a real caller actually sends was never exercised. ERPConnector's
            // ApiSubmitStage builds this field as IssueDate.ToString("yyyy-MM-dd") (ISO 8601), which
            // does not match DGII's FechaValidationType pattern (dd-MM-yyyy) at all.
            //
            // ISO is the right thing for a jurisdiction-neutral connector to send; converting it into
            // DGII's format is this service's job, not the connector's.
            var (controller, db, _, _) = MakeRealController("E310000000802");
            var dto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-XSD-31-ISO", EditSequence = "1" },
                TipoComprobante = "E31",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000", RazonSocialEmisor = "EXAMPLE TAXPAYER",
                    RncComprador = "130000000", RazonSocialComprador = "Cliente de Prueba",
                    FechaEmision = "2026-08-06",
                },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 100, MontoItbis = 18, MontoTotal = 118 },
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.True(result is AcceptedResult, (result as BadRequestObjectResult)?.Value?.ToString() ?? result.GetType().Name);

            var stored = await db.EcfDocuments.SingleAsync();

            // Not just "schema-valid": the same calendar day, day-first. A month/day swap (08-06-2026)
            // would also satisfy the XSD pattern while filing the document under the wrong date.
            Assert.Contains("<FechaEmision>06-08-2026</FechaEmision>", stored.SignedXmlContent!);

            var validation = new EcfSchemaValidator().Validate(stored.SignedXmlContent!, XsdPath("e-CF 31 v.1.0.xsd"));
            Assert.True(validation.IsValid, string.Join("\n", validation.Errors));
        }

        [Fact]
        public async Task Tipo31_WithExemptLines_DeclaresThemAsMontoExento_NotAsTaxedBase()
        {
            // The XSD has a MontoExento element and this builder never emitted it: every exempt peso
            // was folded into MontoGravadoTotal/MontoGravadoI1, declaring a taxed base larger than the
            // one ITBIS was actually owed on. Schema-valid the whole time — a semantic misstatement no
            // structural check can catch, which is exactly why it needs its own test.
            var (controller, db, _, _) = MakeRealController("E310000000804");
            var dto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-XSD-31-EXENTO", EditSequence = "1" },
                TipoComprobante = "E31",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000", RazonSocialEmisor = "EXAMPLE TAXPAYER",
                    RncComprador = "130000000", RazonSocialComprador = "Cliente de Prueba",
                },
                Totals = new CanonicalTotalsDto
                {
                    MontoSubtotal = 150m,        // legacy field: taxed + exempt
                    MontoGravadoTotal = 100m,
                    MontoExento = 50m,
                    MontoItbis = 18m,
                    MontoTotal = 168m,
                },
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.True(result is AcceptedResult, (result as BadRequestObjectResult)?.Value?.ToString() ?? result.GetType().Name);

            var stored = await db.EcfDocuments.SingleAsync();

            Assert.Contains("<MontoGravadoTotal>100.00</MontoGravadoTotal>", stored.SignedXmlContent!);
            Assert.Contains("<MontoGravadoI1>100.00</MontoGravadoI1>", stored.SignedXmlContent!);
            Assert.Contains("<MontoExento>50.00</MontoExento>", stored.SignedXmlContent!);

            var validation = new EcfSchemaValidator().Validate(stored.SignedXmlContent!, XsdPath("e-CF 31 v.1.0.xsd"));
            Assert.True(validation.IsValid, string.Join("\n", validation.Errors));
        }

        [Fact]
        public async Task Tipo31_WithMultipleTaxRates_DeclaresEachInItsOwnDgiiBucket()
        {
            // 18% → I1, 16% → I2, 0% → I3. Before this, every taxed peso went into I1 regardless of
            // its real rate, and ITBIS1/2/3 (the rate declarations themselves) were never emitted at
            // all — so a 16%-rated line was filed as if 18% had been charged on it.
            var (controller, db, _, _) = MakeRealController("E310000000806");
            var dto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-XSD-31-TASAS", EditSequence = "1" },
                TipoComprobante = "E31",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000", RazonSocialEmisor = "EXAMPLE TAXPAYER",
                    RncComprador = "130000000", RazonSocialComprador = "Cliente de Prueba",
                },
                Totals = new CanonicalTotalsDto
                {
                    MontoSubtotal = 400m,
                    MontoGravadoTotal = 350m,
                    MontoExento = 50m,
                    MontoItbis = 50m,
                    MontoTotal = 450m,
                    TaxBuckets =
                    [
                        new CanonicalTaxBucketDto { Rate = 18, Base = 100m, Tax = 18m },
                        new CanonicalTaxBucketDto { Rate = 16, Base = 200m, Tax = 32m },
                        new CanonicalTaxBucketDto { Rate = 0, Base = 50m, Tax = 0m },
                    ],
                },
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.True(result is AcceptedResult, (result as BadRequestObjectResult)?.Value?.ToString() ?? result.GetType().Name);

            var xml = (await db.EcfDocuments.SingleAsync()).SignedXmlContent!;

            Assert.Contains("<MontoGravadoTotal>350.00</MontoGravadoTotal>", xml);
            Assert.Contains("<MontoGravadoI1>100.00</MontoGravadoI1>", xml);
            Assert.Contains("<MontoGravadoI2>200.00</MontoGravadoI2>", xml);
            Assert.Contains("<MontoGravadoI3>50.00</MontoGravadoI3>", xml);
            Assert.Contains("<MontoExento>50.00</MontoExento>", xml);
            Assert.Contains("<ITBIS1>18</ITBIS1>", xml);
            Assert.Contains("<ITBIS2>16</ITBIS2>", xml);
            Assert.Contains("<ITBIS3>0</ITBIS3>", xml);
            Assert.Contains("<TotalITBIS>50.00</TotalITBIS>", xml);
            Assert.Contains("<TotalITBIS1>18.00</TotalITBIS1>", xml);
            Assert.Contains("<TotalITBIS2>32.00</TotalITBIS2>", xml);
            Assert.Contains("<TotalITBIS3>0.00</TotalITBIS3>", xml);

            var validation = new EcfSchemaValidator().Validate(xml, XsdPath("e-CF 31 v.1.0.xsd"));
            Assert.True(validation.IsValid, string.Join("\n", validation.Errors));
        }

        [Fact]
        public async Task Tipo31_WithARateDgiiHasNoBucketFor_IsRejectedInsteadOfFiledUnderTheNearestOne()
        {
            // DGII has exactly three ITBIS slots (18/16/0). A rate that isn't one of them cannot be
            // declared truthfully, and quietly folding it into I1 would misstate the tax charged —
            // the same class of silent-wrongness as the exempt-as-taxed bug. Fail loudly instead.
            var (controller, db, _, _) = MakeRealController("E310000000807");
            var dto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-XSD-31-TASA-RARA", EditSequence = "1" },
                TipoComprobante = "E31",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000", RazonSocialEmisor = "EXAMPLE TAXPAYER",
                    RncComprador = "130000000", RazonSocialComprador = "Cliente de Prueba",
                },
                Totals = new CanonicalTotalsDto
                {
                    MontoSubtotal = 100m, MontoGravadoTotal = 100m, MontoItbis = 10m, MontoTotal = 110m,
                    TaxBuckets = [new CanonicalTaxBucketDto { Rate = 10, Base = 100m, Tax = 10m }],
                },
            };

            var result = await controller.SubmitCanonicalDocument(dto);

            Assert.IsType<BadRequestObjectResult>(result);
            // Rejected before a sequence is spent, like every other type-specific guard here.
            Assert.False(await db.EcfDocuments.AnyAsync());
        }

        [Fact]
        public async Task Tipo31_WithOnlyLegacyMontoSubtotal_KeepsPreSplitBehaviour()
        {
            // Version-skew guard: EcfDgi.Client and ERPConnector deploy independently (container on the
            // Pi vs. Windows service). An older connector sends only MontoSubtotal — that must still
            // produce exactly what it produced before the split existed, never a silently smaller
            // taxed base.
            var (controller, db, _, _) = MakeRealController("E310000000805");
            var dto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-XSD-31-LEGACY", EditSequence = "1" },
                TipoComprobante = "E31",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000", RazonSocialEmisor = "EXAMPLE TAXPAYER",
                    RncComprador = "130000000", RazonSocialComprador = "Cliente de Prueba",
                },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 150m, MontoItbis = 18m, MontoTotal = 168m },
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.True(result is AcceptedResult, (result as BadRequestObjectResult)?.Value?.ToString() ?? result.GetType().Name);

            var stored = await db.EcfDocuments.SingleAsync();
            Assert.Contains("<MontoGravadoTotal>150.00</MontoGravadoTotal>", stored.SignedXmlContent!);
            Assert.DoesNotContain("<MontoExento>", stored.SignedXmlContent!);
        }

        [Fact]
        public async Task Tipo31_WithFechaEmisionAlreadyInDgiiFormat_PassesThroughUnchanged()
        {
            // Regression guard, not a driver — this already passed before NormalizeFechaDgii existed.
            // It exists to pin the one "improvement" that would silently corrupt data: relaxing the
            // normalizer to a lenient DateTime.TryParse. Under InvariantCulture that reads 06-08-2026
            // month-first as 8 June and re-emits 08-06-2026 — still schema-valid, wrong calendar day.
            var (controller, db, _, _) = MakeRealController("E310000000803");
            var dto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-XSD-31-DDMM", EditSequence = "1" },
                TipoComprobante = "E31",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000", RazonSocialEmisor = "EXAMPLE TAXPAYER",
                    RncComprador = "130000000", RazonSocialComprador = "Cliente de Prueba",
                    FechaEmision = "06-08-2026",
                },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 100, MontoItbis = 18, MontoTotal = 118 },
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.True(result is AcceptedResult, (result as BadRequestObjectResult)?.Value?.ToString() ?? result.GetType().Name);

            var stored = await db.EcfDocuments.SingleAsync();
            Assert.Contains("<FechaEmision>06-08-2026</FechaEmision>", stored.SignedXmlContent!);
        }

        [Fact]
        public async Task Tipo34_WithIsoFechaNcfModificado_IsNormalizedAndValidAgainstDgiiXsd()
        {
            // FechaNCFModificado is the same FechaValidationType as FechaEmision (e-CF 34 XSD line
            // 414), reached by the same "caller-supplied string written into the XML verbatim" path —
            // the identical defect, one field over. No live caller populates it today (ApiSubmitStage
            // sends only CorrectsENcf/CodigoModificacion/RazonModificacion), so this was latent rather
            // than broken in production, and it stays latent only until credit notes are wired up.
            var (controller, db, _, _) = MakeRealController("E340000000802");
            var dto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-XSD-34-ISO", EditSequence = "1" },
                TipoComprobante = "E34",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000", RazonSocialEmisor = "EXAMPLE TAXPAYER",
                    RncComprador = "130000000", RazonSocialComprador = "Cliente de Prueba",
                },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 50, MontoItbis = 9, MontoTotal = 59 },
                References = new CanonicalReferencesDto
                {
                    CorrectsENcf = "E310000000801",
                    CodigoModificacion = 3,
                    RazonModificacion = "error en precio",
                    FechaNcfModificado = "2026-08-06",
                },
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.True(result is AcceptedResult, (result as BadRequestObjectResult)?.Value?.ToString() ?? result.GetType().Name);

            var stored = await db.EcfDocuments.SingleAsync();
            Assert.Contains("<FechaNCFModificado>06-08-2026</FechaNCFModificado>", stored.SignedXmlContent!);

            var validation = new EcfSchemaValidator().Validate(stored.SignedXmlContent!, XsdPath("e-CF 34 v.1.0.xsd"));
            Assert.True(validation.IsValid, string.Join("\n", validation.Errors));
        }

        [Fact]
        public async Task Tipo34_ModifyingTipo46_WithoutBuyerRnc_GeneratesIdentificadorExtranjero_AndPassesXsd()
        {
            var (controller, db, _, _) = MakeRealController("E340000000803");
            var dto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-XSD-34-E46-MOD", EditSequence = "1" },
                TipoComprobante = "E34",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000",
                    RazonSocialEmisor = "EXAMPLE TAXPAYER SRL",
                    RncComprador = "",
                    RazonSocialComprador = "SAINT PREUX LOINES",
                    FechaEmision = "22-10-2026",
                },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 1500, MontoItbis = 0, MontoTotal = 1500 },
                References = new CanonicalReferencesDto
                {
                    CorrectsENcf = "E460000000045",
                    CodigoModificacion = 1,
                    RazonModificacion = "Anulación Total",
                    FechaNcfModificado = "2026-10-22",
                },
                Lines = [new CanonicalLineDto { LineNumber = 1, ItemName = "Item Export", Quantity = 1m, UnitPrice = 1500m, Amount = 1500m }]
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.True(result is AcceptedResult, (result as BadRequestObjectResult)?.Value?.ToString() ?? result.GetType().Name);

            var stored = await db.EcfDocuments.SingleAsync();
            Assert.Contains("<TipoeCF>34</TipoeCF>", stored.SignedXmlContent!);
            Assert.Contains("<IdentificadorExtranjero>EXTRANJERO</IdentificadorExtranjero>", stored.SignedXmlContent!);
            Assert.DoesNotContain("<RNCComprador>", stored.SignedXmlContent!);
            Assert.Contains("<NCFModificado>E460000000045</NCFModificado>", stored.SignedXmlContent!);

            var validation = new EcfSchemaValidator().Validate(stored.SignedXmlContent!, XsdPath("e-CF 34 v.1.0.xsd"));
            Assert.True(validation.IsValid, string.Join("\n", validation.Errors));
        }

        [Fact]
        public async Task Tipo32_GeneratedXml_IsValidAgainstDgiiXsd()
        {
            // Tipo 32 (Factura de Consumo) had NO test at all, and it is the type most of this
            // company's real QuickBooks traffic maps to (B02 → E32). Its IdDoc has no
            // FechaVencimientoSecuencia element whatsoever — the builder emitted one for every type
            // except 34, so every single consumo invoice failed schema validation at position 133.
            var (controller, db, _, _) = MakeRealController("E320000000801");
            var dto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-XSD-32", EditSequence = "1" },
                TipoComprobante = "E32",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000", RazonSocialEmisor = "EXAMPLE TAXPAYER",
                    RazonSocialComprador = "Consumidor Final",
                },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 100m, MontoItbis = 18m, MontoTotal = 118m },
                Lines = [new CanonicalLineDto { LineNumber = 1, ItemName = "Item", Quantity = 1m, UnitPrice = 100m, Amount = 100m }],
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.True(result is AcceptedResult, (result as BadRequestObjectResult)?.Value?.ToString() ?? result.GetType().Name);

            var xml = (await db.EcfDocuments.SingleAsync()).SignedXmlContent!;
            Assert.DoesNotContain("<FechaVencimientoSecuencia>", xml);

            var validation = new EcfSchemaValidator().Validate(xml, XsdPath("e-CF 32 v.1.0.xsd"));
            Assert.True(validation.IsValid, string.Join("\n", validation.Errors));
        }

        [Fact]
        public async Task LineWithoutQuantity_IsDeclaredAsOneUnit_BecauseDgiiForbidsZero()
        {
            // CantidadItem is Decimal18D1or2ValidationTypeMayorCero — strictly greater than zero. Real
            // QuickBooks invoices carry lines with no quantity at all (discounts, freight, service
            // charges entered as an amount only), and passing that 0 straight through failed the whole
            // document. Declaring one unit priced at the line's own amount keeps quantity × price =
            // amount coherent, which a bare 1.00 with the original unit price would not.
            var (controller, db, _, _) = MakeRealController("E310000000810");
            var dto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-XSD-CANT0", EditSequence = "1" },
                TipoComprobante = "E31",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000", RazonSocialEmisor = "EXAMPLE TAXPAYER",
                    RncComprador = "130000000", RazonSocialComprador = "Cliente de Prueba",
                },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 500m, MontoItbis = 90m, MontoTotal = 590m },
                Lines =
                [
                    new CanonicalLineDto { LineNumber = 1, ItemName = "Normal", Quantity = 2m, UnitPrice = 200m, Amount = 400m },
                    new CanonicalLineDto { LineNumber = 2, ItemName = "Flete", Quantity = 0m, UnitPrice = 0m, Amount = 100m },
                ],
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.True(result is AcceptedResult, (result as BadRequestObjectResult)?.Value?.ToString() ?? result.GetType().Name);

            var xml = (await db.EcfDocuments.SingleAsync()).SignedXmlContent!;
            Assert.DoesNotContain("<CantidadItem>0.00</CantidadItem>", xml);
            Assert.Contains("<CantidadItem>2.00</CantidadItem>", xml);   // the real quantity is untouched
            Assert.Contains("<CantidadItem>1.00</CantidadItem>", xml);
            Assert.Contains("<PrecioUnitarioItem>100.00</PrecioUnitarioItem>", xml);

            var validation = new EcfSchemaValidator().Validate(xml, XsdPath("e-CF 31 v.1.0.xsd"));
            Assert.True(validation.IsValid, string.Join("\n", validation.Errors));
        }

        [Fact]
        public async Task LinesWithZeroAmountOrZeroPrice_AreOmittedFromDgiiXml_AndXmlIsValidAgainstXsd()
        {
            var (controller, db, _, _) = MakeRealController("E310000000810");
            var dto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-ZERO-LINES", EditSequence = "1" },
                TipoComprobante = "E31",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000", RazonSocialEmisor = "EXAMPLE TAXPAYER",
                    RncComprador = "130000000", RazonSocialComprador = "Cliente de Prueba",
                },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 400m, MontoItbis = 72m, MontoTotal = 472m },
                Lines =
                [
                    new CanonicalLineDto { LineNumber = 1, ItemName = "Porcelanato 60x60", Quantity = 2m, UnitPrice = 200m, Amount = 400m },
                    new CanonicalLineDto { LineNumber = 2, ItemName = "Total Bultos", Quantity = 232.00m, UnitPrice = 0.00m, Amount = 0.00m },
                    new CanonicalLineDto { LineNumber = 3, ItemName = "P-142501", Quantity = 0.00m, UnitPrice = 0.00m, Amount = 0.00m },
                    new CanonicalLineDto { LineNumber = 4, ItemName = "TOTAL METROS", Quantity = 733.92m, UnitPrice = 0.00m, Amount = 0.00m },
                ],
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.True(result is AcceptedResult, (result as BadRequestObjectResult)?.Value?.ToString() ?? result.GetType().Name);

            var xml = (await db.EcfDocuments.SingleAsync(d => d.SourceTxnId == "TXN-ZERO-LINES")).SignedXmlContent!;
            
            // Las líneas informativas con valor 0 o precio 0 NO deben aparecer en el XML
            Assert.DoesNotContain("<NombreItem>Total Bultos</NombreItem>", xml);
            Assert.DoesNotContain("<NombreItem>P-142501</NombreItem>", xml);
            Assert.DoesNotContain("<NombreItem>TOTAL METROS</NombreItem>", xml);
            
            // La línea real sí debe estar presente y ser el único ítem
            Assert.Contains("<NombreItem>Porcelanato 60x60</NombreItem>", xml);
            Assert.Contains("<NumeroLinea>1</NumeroLinea>", xml);
            Assert.DoesNotContain("<NumeroLinea>2</NumeroLinea>", xml);

            var validation = new EcfSchemaValidator().Validate(xml, XsdPath("e-CF 31 v.1.0.xsd"));
            Assert.True(validation.IsValid, string.Join("\n", validation.Errors));
        }

        [Fact]
        public async Task Tipo31_MixedTaxableAndExemptLines_EmitsCorrectIndicadorFacturacionPerLineAndPassesXsd()
        {
            var (controller, db, _, _) = MakeRealController("E310000000811");

            var dto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { Provider = "QuickBooksDesktop", TxnId = "TXN-MIXED-LINES" },
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "130862346", RazonSocialEmisor = "Empresa de Prueba",
                    RncComprador = "130000000", RazonSocialComprador = "Cliente de Prueba",
                },
                Totals = new CanonicalTotalsDto
                {
                    MontoGravadoTotal = 1178773.90m,
                    MontoExento = 120871.72m,
                    MontoItbis = 212179.30m,
                    MontoTotal = 1511824.92m
                },
                Lines =
                [
                    new CanonicalLineDto { LineNumber = 1, ItemName = "MOTOCICLETA ZS125-76", Quantity = 14m, UnitPrice = 84198.1357m, Amount = 1178773.90m, IndicadorFacturacion = "1" },
                    new CanonicalLineDto { LineNumber = 2, ItemName = "PRIMERA PLACA", Quantity = 14m, UnitPrice = 8490.8371m, Amount = 118871.72m, IndicadorFacturacion = "4" },
                    new CanonicalLineDto { LineNumber = 3, ItemName = "ENDOSO DE MATRICULA", Quantity = 1m, UnitPrice = 2000.00m, Amount = 2000.00m, IndicadorFacturacion = "4" },
                    new CanonicalLineDto { LineNumber = 4, ItemName = "ZS125-76 AZUL CHASIS: LBMPCJL33T1607771", Quantity = 0m, UnitPrice = 0m, Amount = 0m },
                ],
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.True(result is AcceptedResult, (result as BadRequestObjectResult)?.Value?.ToString() ?? result.GetType().Name);

            var xml = (await db.EcfDocuments.SingleAsync(d => d.SourceTxnId == "TXN-MIXED-LINES")).SignedXmlContent!;

            // 0-amount chassis line is omitted from DGII XML
            Assert.DoesNotContain("LBMPCJL33T1607771", xml);

            // Items have respective IndicadorFacturacion (1 for motorcycle, 4 for placa and endoso)
            Assert.Contains("<IndicadorFacturacion>1</IndicadorFacturacion>", xml);
            Assert.Contains("<IndicadorFacturacion>4</IndicadorFacturacion>", xml);

            var validation = new EcfSchemaValidator().Validate(xml, XsdPath("e-CF 31 v.1.0.xsd"));
            Assert.True(validation.IsValid, string.Join("\n", validation.Errors));
        }

        [Fact]
        public async Task Tipo31_WithoutRncComprador_IsRejectedBeforeSpendingASequence()
        {
            // e-CF 31's Comprador has RNCComprador minOccurs="1" — a crédito fiscal cannot exist
            // without identifying the buyer. Previously the builder simply omitted the element when
            // QuickBooks had no RNC for that customer, producing a document that failed schema
            // validation AFTER an eNCF had already been allocated. Refuse before that.
            var (controller, db, _, _) = MakeRealController("E310000000811");
            var dto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-XSD-SIN-RNC", EditSequence = "1" },
                TipoComprobante = "E31",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000", RazonSocialEmisor = "EXAMPLE TAXPAYER",
                    RazonSocialComprador = "Cliente Sin RNC",
                },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 100m, MontoItbis = 18m, MontoTotal = 118m },
            };

            var result = await controller.SubmitCanonicalDocument(dto);

            Assert.IsType<BadRequestObjectResult>(result);
            Assert.False(await db.EcfDocuments.AnyAsync());
        }

        [Fact]
        public async Task Tipo32_WithNoBuyerDataAtAll_StillEmitsTheRequiredCompradorElement()
        {
            // Comprador itself is minOccurs="1" in tipo 32 even though every one of its children is
            // optional — a consumo invoice to an anonymous walk-in customer still needs the element
            // present. The builder used to omit the whole block when it had nothing to put inside.
            var (controller, db, _, _) = MakeRealController("E320000000802");
            var dto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-XSD-32-SINCOMPRADOR", EditSequence = "1" },
                TipoComprobante = "E32",
                Header = new CanonicalHeaderDto { RncEmisor = "101000000", RazonSocialEmisor = "EXAMPLE TAXPAYER" },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 100m, MontoItbis = 18m, MontoTotal = 118m },
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.True(result is AcceptedResult, (result as BadRequestObjectResult)?.Value?.ToString() ?? result.GetType().Name);

            var xml = (await db.EcfDocuments.SingleAsync()).SignedXmlContent!;
            Assert.Contains("<Comprador>", xml);

            var validation = new EcfSchemaValidator().Validate(xml, XsdPath("e-CF 32 v.1.0.xsd"));
            Assert.True(validation.IsValid, string.Join("\n", validation.Errors));
        }

        [Fact]
        public async Task Tipo34_GeneratedXml_IsValidAgainstDgiiXsd()
        {
            var (controller, db, _, _) = MakeRealController("E340000000801");
            var dto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-XSD-34", EditSequence = "1" },
                TipoComprobante = "E34",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000", RazonSocialEmisor = "EXAMPLE TAXPAYER",
                    RncComprador = "130000000", RazonSocialComprador = "Cliente de Prueba",
                },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 50, MontoItbis = 9, MontoTotal = 59 },
                References = new CanonicalReferencesDto
                {
                    CorrectsENcf = "E310000000801",
                    CodigoModificacion = 3,
                    RazonModificacion = "error en precio",
                },
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.True(result is AcceptedResult, (result as BadRequestObjectResult)?.Value?.ToString() ?? result.GetType().Name);

            var stored = await db.EcfDocuments.SingleAsync();
            var validation = new EcfSchemaValidator().Validate(stored.SignedXmlContent!, XsdPath("e-CF 34 v.1.0.xsd"));

            Assert.True(validation.IsValid, string.Join("\n", validation.Errors));
        }

        [Fact]
        public async Task Tipo41_GeneratedXml_IsValidAgainstDgiiXsd()
        {
            var (controller, db, _, _) = MakeRealController("E410000000801");
            var dto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-XSD-41", EditSequence = "1" },
                TipoComprobante = "E41",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000", RazonSocialEmisor = "EXAMPLE TAXPAYER",
                    RncComprador = "130000005", RazonSocialComprador = "Proveedor Informal SRL",
                },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 100, MontoItbis = 18, MontoTotal = 118 },
                Retention = new CanonicalRetentionDto
                {
                    IndicadorAgenteRetencionoPercepcion = 1,
                    MontoItbisRetenido = 18m,
                },
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.True(result is AcceptedResult, (result as BadRequestObjectResult)?.Value?.ToString() ?? result.GetType().Name);

            var stored = await db.EcfDocuments.SingleAsync();
            var validation = new EcfSchemaValidator().Validate(stored.SignedXmlContent!, XsdPath("e-CF 41 v.1.0.xsd"));

            Assert.True(validation.IsValid, string.Join("\n", validation.Errors));
        }

        [Fact]
        public async Task WithoutARealCertificate_DocumentIsMarkedUnsigned_AndNeverSentToDgii()
        {
            // EcfXmlSigner silently self-generates a certificate when none is configured, so a
            // document signed with it was indistinguishable from a properly signed one: state
            // "Signed", then the DGII call fails and it lands on "Uncertain" — which says "we don't
            // know if DGII got it" when the truth is "this could never have been valid".
            //
            // Unsigned states the real condition: no DGII-issued credential, so nothing was
            // transmitted. The XML is still built and signed so it can be inspected in a test
            // environment; only the transmission is skipped.
            var (controller, db, signerSpy, ecfClientMock) = MakeRealController("E310000000808", useFallbackCertificate: true);
            var dto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-SIN-CERT", EditSequence = "1" },
                TipoComprobante = "E31",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000", RazonSocialEmisor = "EXAMPLE TAXPAYER",
                    RncComprador = "130000000", RazonSocialComprador = "Cliente de Prueba",
                },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 100m, MontoItbis = 18m, MontoTotal = 118m },
            };

            var result = await controller.SubmitCanonicalDocument(dto);

            Assert.True(result is AcceptedResult, (result as BadRequestObjectResult)?.Value?.ToString() ?? result.GetType().Name);

            var stored = await db.EcfDocuments.SingleAsync();
            Assert.Equal("Unsigned", stored.State);
            Assert.False(string.IsNullOrEmpty(stored.SignedXmlContent)); // still inspectable
            signerSpy.Verify(s => s.SignXml(It.IsAny<string>(), It.IsAny<string>()), Times.Once);
            ecfClientMock.Verify(c => c.SendEcfAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public async Task WithARealCertificate_DocumentIsStillTransmitted()
        {
            // Guard for the other side of the branch: a real credential must behave exactly as before.
            var (controller, db, _, ecfClientMock) = MakeRealController("E310000000809");
            var dto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-CON-CERT", EditSequence = "1" },
                TipoComprobante = "E31",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000", RazonSocialEmisor = "EXAMPLE TAXPAYER",
                    RncComprador = "130000000", RazonSocialComprador = "Cliente de Prueba",
                },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 100m, MontoItbis = 18m, MontoTotal = 118m },
            };

            await controller.SubmitCanonicalDocument(dto);

            var stored = await db.EcfDocuments.SingleAsync();
            // DGII returned a TrackId: the signature is confirmed real, which is what "Signed" means
            // here — the counterpart to "Unsigned". Local signing alone does not earn this state.
            Assert.Equal("Signed", stored.State);
            ecfClientMock.Verify(c => c.SendEcfAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task StructurallyInvalidDocument_IsRejected_BeforeReachingDgii_WhenGateIsEnabled()
        {
            // Validates the SIGNED xml (see DocumentsController.SignAndSendAsync's own comment on
            // why: the real XSDs require a signature slot, so a pre-signature check would always
            // fail regardless of content) — signing still happens (it's a cheap, local operation),
            // but the real DGII round-trip must never happen for a document that can't pass schema.
            var (controller, db, signerSpy, ecfClientMock) = MakeRealController("E410000000900", enableXsdGate: true);

            var dto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-XSD-INVALID", EditSequence = "1" },
                TipoComprobante = "E41",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000", RazonSocialEmisor = "EXAMPLE TAXPAYER",
                    RncComprador = "130000005", RazonSocialComprador = "Proveedor Informal SRL",
                },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 100, MontoItbis = 18, MontoTotal = 118 },
                Retention = new CanonicalRetentionDto
                {
                    // 99 is not a valid IndicadorAgenteRetencionoPercepcionType value (1="R"/2="P") —
                    // a genuinely schema-invalid document that still passes SubmitCanonicalDocument's
                    // own presence-only guard (which only checks Retention is non-null).
                    IndicadorAgenteRetencionoPercepcion = 99,
                    MontoItbisRetenido = 18m,
                },
            };

            var result = await controller.SubmitCanonicalDocument(dto);

            Assert.IsType<BadRequestObjectResult>(result);
            var stored = await db.EcfDocuments.SingleAsync();
            Assert.Equal("SchemaInvalid", stored.State);
            signerSpy.Verify(s => s.SignXml(It.IsAny<string>(), It.IsAny<string>()), Times.Once); // signing IS cheap/local, still happens
            ecfClientMock.Verify(c => c.SendEcfAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never); // DGII round-trip must not happen
        }

        [Fact]
        public async Task SchemaInvalidDocument_CanBeRetried_ReusingTheSameEncf()
        {
            // SchemaInvalid and Unsigned both mean the same thing about transmission: the XSD gate or
            // the missing certificate stopped us BEFORE any DGII call, so nothing is in flight. If
            // they aren't treated as never-transmitted, a document that failed on a builder bug holds
            // its eNCF hostage forever — resubmitting the same TxnId just returns the stale bad state,
            // and the only "recovery" is burning a fresh number on a fixed build.
            var (controller, db, _, _) = MakeRealController("E410000000902", enableXsdGate: true);
            var badDto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-RECUPERABLE", EditSequence = "1" },
                TipoComprobante = "E41",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000", RazonSocialEmisor = "EXAMPLE TAXPAYER",
                    RncComprador = "130000005", RazonSocialComprador = "Proveedor Informal SRL",
                },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 100m, MontoItbis = 18m, MontoTotal = 118m },
                Retention = new CanonicalRetentionDto { IndicadorAgenteRetencionoPercepcion = 99, MontoItbisRetenido = 18m },
            };

            Assert.IsType<BadRequestObjectResult>(await controller.SubmitCanonicalDocument(badDto));
            Assert.Equal("SchemaInvalid", (await db.EcfDocuments.SingleAsync()).State);

            // Same TxnId, same EditSequence, now with a valid value — the retry a fixed build makes.
            badDto.Retention!.IndicadorAgenteRetencionoPercepcion = 1;
            var retry = await controller.SubmitCanonicalDocument(badDto);

            Assert.True(retry is AcceptedResult, (retry as BadRequestObjectResult)?.Value?.ToString() ?? retry.GetType().Name);
            var recovered = await db.EcfDocuments.SingleAsync();
            Assert.Equal("Signed", recovered.State);
            Assert.Equal("E410000000902", recovered.ENcf); // the SAME number, not a fresh one
        }

        [Fact]
        public async Task LongItemDescription_PassesXsdValidation_ByTruncatingNombreItemAndAddingDescripcionItem()
        {
            var (controller, db, _, _) = MakeRealController("E310000000821");
            var dtoLongDesc = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-LONG-DESC", EditSequence = "1" },
                TipoComprobante = "E31",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000", RazonSocialEmisor = "EXAMPLE TAXPAYER",
                    RncComprador = "130000000", RazonSocialComprador = "Cliente de Prueba",
                },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 100, MontoItbis = 18, MontoTotal = 118 },
                Lines = [new CanonicalLineDto { LineNumber = 1, ItemName = new string('A', 120), Quantity = 1m, UnitPrice = 100m, Amount = 100m }],
            };
            var res = await controller.SubmitCanonicalDocument(dtoLongDesc);
            Assert.IsType<AcceptedResult>(res);

            var doc = await db.EcfDocuments.SingleAsync();
            Assert.Contains("<NombreItem>" + new string('A', 80) + "</NombreItem>", doc.XmlContent);
            Assert.Contains("<DescripcionItem>" + new string('A', 120) + "</DescripcionItem>", doc.XmlContent);
        }

        [Fact]
        public async Task NegativeDiscountLine_PassesXsdValidation_ByFoldingIntoLineDiscount()
        {
            var (controller, db, _, _) = MakeRealController("E310000000822");
            var dtoNegLine = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-NEG-LINE", EditSequence = "1" },
                TipoComprobante = "E31",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000", RazonSocialEmisor = "EXAMPLE TAXPAYER",
                    RncComprador = "130000000", RazonSocialComprador = "Cliente de Prueba",
                },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 100, MontoItbis = 18, MontoTotal = 118 },
                Lines = [
                    new CanonicalLineDto { LineNumber = 1, ItemName = "Item Normal", Quantity = 2m, UnitPrice = 100m, Amount = 200m },
                    new CanonicalLineDto { LineNumber = 2, ItemName = "Descuento 50%", Quantity = 1m, UnitPrice = -100m, Amount = -100m },
                ],
            };
            var res = await controller.SubmitCanonicalDocument(dtoNegLine);
            Assert.IsType<AcceptedResult>(res);

            var doc = await db.EcfDocuments.SingleAsync();
            Assert.Contains("<DescuentoMonto>100.00</DescuentoMonto>", doc.XmlContent);
            Assert.Contains("<TablaSubDescuento>", doc.XmlContent);
            Assert.Contains("<MontoSubDescuento>100.00</MontoSubDescuento>", doc.XmlContent);
            Assert.DoesNotContain("<PrecioUnitarioItem>-", doc.XmlContent);
            Assert.DoesNotContain("<MontoItem>-", doc.XmlContent);
        }

        [Fact]
        public async Task LongCustomerName_PassesXsdValidation_ByTruncatingRazonSocial()
        {
            var (controller, db, _, _) = MakeRealController("E310000000824");
            var dtoLongCust = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-LONG-CUST", EditSequence = "1" },
                TipoComprobante = "E31",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000", RazonSocialEmisor = "EXAMPLE TAXPAYER",
                    RncComprador = "130000000", RazonSocialComprador = new string('B', 180),
                },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 100, MontoItbis = 18, MontoTotal = 118 },
                Lines = [new CanonicalLineDto { LineNumber = 1, ItemName = "Item Normal", Quantity = 1m, UnitPrice = 100m, Amount = 100m }],
            };
            var res = await controller.SubmitCanonicalDocument(dtoLongCust);
            Assert.IsType<AcceptedResult>(res);

            var doc = await db.EcfDocuments.SingleAsync();
            Assert.Contains("<RazonSocialComprador>" + new string('B', 150) + "</RazonSocialComprador>", doc.XmlContent);
        }

        [Fact]
        public async Task Tipo46_WithoutBuyerRnc_GeneratesIdentificadorExtranjero_AndPassesXsd()
        {
            var (controller, db, _, _) = MakeRealController("E460000000028");
            var dto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-E46-FOREIGN", EditSequence = "1" },
                TipoComprobante = "E46",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000",
                    RazonSocialEmisor = "EXAMPLE TAXPAYER",
                    RncComprador = "", // Sin RNC Dominicano
                    RazonSocialComprador = "Foreign Client Corp",
                },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 500, MontoTotal = 500 },
                Lines = [new CanonicalLineDto { LineNumber = 1, ItemName = "Export Item", Quantity = 1m, UnitPrice = 500m, Amount = 500m }],
            };

            var res = await controller.SubmitCanonicalDocument(dto);
            Assert.IsType<AcceptedResult>(res);

            var doc = await db.EcfDocuments.SingleAsync();
            Assert.Contains("<IdentificadorExtranjero>EXTRANJERO</IdentificadorExtranjero>", doc.XmlContent);
            Assert.DoesNotContain("<RNCComprador>", doc.XmlContent);
        }

        [Fact]
        public async Task Tipo33_GeneratedXml_IsValidAgainstDgiiXsd()
        {
            var (controller, db, _, _) = MakeRealController("E330000000801");
            var dto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-XSD-33", EditSequence = "1" },
                TipoComprobante = "E33",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000", RazonSocialEmisor = "EXAMPLE TAXPAYER",
                    RncComprador = "130000000", RazonSocialComprador = "Cliente de Prueba",
                },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 100, MontoItbis = 18, MontoTotal = 118 },
                References = new CanonicalReferencesDto
                {
                    CorrectsENcf = "E310000000801",
                    CodigoModificacion = 1,
                    RazonModificacion = "Cargo adicional por mora",
                    FechaNcfModificado = "2026-08-06",
                },
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.True(result is AcceptedResult, (result as BadRequestObjectResult)?.Value?.ToString() ?? result.GetType().Name);

            var stored = await db.EcfDocuments.SingleAsync();
            Assert.Contains("<TipoeCF>33</TipoeCF>", stored.SignedXmlContent!);
            Assert.Contains("<InformacionReferencia>", stored.SignedXmlContent!);
            Assert.Contains("<NCFModificado>E310000000801</NCFModificado>", stored.SignedXmlContent!);

            var validation = new EcfSchemaValidator().Validate(stored.SignedXmlContent!, XsdPath("e-CF 33 v.1.0.xsd"));
            Assert.True(validation.IsValid, string.Join("\n", validation.Errors));
        }

        [Fact]
        public async Task Tipo33_WithoutReferences_IsRejectedBeforeSpendingASequence()
        {
            var (controller, db, _, _) = MakeRealController("E330000000802");
            var dto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-XSD-33-NOREF", EditSequence = "1" },
                TipoComprobante = "E33",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000", RazonSocialEmisor = "EXAMPLE TAXPAYER",
                    RncComprador = "130000000", RazonSocialComprador = "Cliente de Prueba",
                },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 100, MontoItbis = 18, MontoTotal = 118 },
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.IsType<BadRequestObjectResult>(result);
            Assert.False(await db.EcfDocuments.AnyAsync());
        }

        [Fact]
        public async Task Tipo43_GeneratedXml_IsValidAgainstDgiiXsd()
        {
            var (controller, db, _, _) = MakeRealController("E430000000801");
            var dto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-XSD-43", EditSequence = "1" },
                TipoComprobante = "E43",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000", RazonSocialEmisor = "EXAMPLE TAXPAYER",
                },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 500m, MontoItbis = 0m, MontoTotal = 500m },
                Lines = [new CanonicalLineDto { LineNumber = 1, ItemName = "Café y azúcar para oficina", Quantity = 1m, UnitPrice = 500m, Amount = 500m }],
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.True(result is AcceptedResult, (result as BadRequestObjectResult)?.Value?.ToString() ?? result.GetType().Name);

            var stored = await db.EcfDocuments.SingleAsync();
            var xml = stored.SignedXmlContent!;

            Assert.Contains("<TipoeCF>43</TipoeCF>", xml);
            Assert.DoesNotContain("<Comprador>", xml);
            Assert.DoesNotContain("<TipoIngresos>", xml);
            Assert.DoesNotContain("<MontoGravadoTotal>", xml);
            Assert.Contains("<MontoExento>500.00</MontoExento>", xml);
            Assert.Contains("<MontoTotal>500.00</MontoTotal>", xml);

            var validation = new EcfSchemaValidator().Validate(xml, XsdPath("e-CF 43 v.1.0.xsd"));
            Assert.True(validation.IsValid, string.Join("\n", validation.Errors));
        }

        [Fact]
        public async Task Tipo44_GeneratedXml_IsValidAgainstDgiiXsd()
        {
            var (controller, db, _, _) = MakeRealController("E440000000801");
            var dto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-XSD-44", EditSequence = "1" },
                TipoComprobante = "E44",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000", RazonSocialEmisor = "EXAMPLE TAXPAYER",
                    RncComprador = "130000000", RazonSocialComprador = "Zona Franca del Norte SAS",
                },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 1000m, MontoItbis = 0m, MontoTotal = 1000m },
                Lines = [new CanonicalLineDto { LineNumber = 1, ItemName = "Prendas de vestir zona franca", Quantity = 10m, UnitPrice = 100m, Amount = 1000m }],
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.True(result is AcceptedResult, (result as BadRequestObjectResult)?.Value?.ToString() ?? result.GetType().Name);

            var stored = await db.EcfDocuments.SingleAsync();
            var xml = stored.SignedXmlContent!;

            Assert.Contains("<TipoeCF>44</TipoeCF>", xml);
            Assert.Contains("<Comprador>", xml);
            Assert.Contains("<MontoExento>1000.00</MontoExento>", xml);
            Assert.Contains("<MontoTotal>1000.00</MontoTotal>", xml);
            Assert.DoesNotContain("<TotalITBIS>", xml);

            var validation = new EcfSchemaValidator().Validate(xml, XsdPath("e-CF 44 v.1.0.xsd"));
            Assert.True(validation.IsValid, string.Join("\n", validation.Errors));
        }

        [Fact]
        public async Task Tipo45_GeneratedXml_IsValidAgainstDgiiXsd()
        {
            var (controller, db, _, _) = MakeRealController("E450000000801");
            var dto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-XSD-45", EditSequence = "1" },
                TipoComprobante = "E45",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000", RazonSocialEmisor = "EXAMPLE TAXPAYER",
                    RncComprador = "401007421", RazonSocialComprador = "Ministerio de Hacienda",
                },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 1000m, MontoItbis = 180m, MontoTotal = 1180m },
                Lines = [new CanonicalLineDto { LineNumber = 1, ItemName = "Servicio Institucional", Quantity = 1m, UnitPrice = 1000m, Amount = 1000m }],
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.True(result is AcceptedResult, (result as BadRequestObjectResult)?.Value?.ToString() ?? result.GetType().Name);

            var stored = await db.EcfDocuments.SingleAsync();
            var xml = stored.SignedXmlContent!;

            Assert.Contains("<TipoeCF>45</TipoeCF>", xml);
            Assert.Contains("<RNCComprador>401007421</RNCComprador>", xml);
            Assert.Contains("<MontoGravadoTotal>1000.00</MontoGravadoTotal>", xml);
            Assert.Contains("<TotalITBIS>180.00</TotalITBIS>", xml);

            var validation = new EcfSchemaValidator().Validate(xml, XsdPath("e-CF 45 v.1.0.xsd"));
            Assert.True(validation.IsValid, string.Join("\n", validation.Errors));
        }

        [Fact]
        public async Task Tipo45_WithoutRncComprador_IsRejectedBeforeSpendingASequence()
        {
            var (controller, db, _, _) = MakeRealController("E450000000802");
            var dto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-XSD-45-NORNC", EditSequence = "1" },
                TipoComprobante = "E45",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000", RazonSocialEmisor = "EXAMPLE TAXPAYER",
                    RazonSocialComprador = "Institucion Sin RNC",
                },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 1000m, MontoItbis = 180m, MontoTotal = 1180m },
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.IsType<BadRequestObjectResult>(result);
            Assert.False(await db.EcfDocuments.AnyAsync());
        }

        [Fact]
        public async Task Tipo46_GeneratedXml_IsValidAgainstDgiiXsd()
        {
            var (controller, db, _, _) = MakeRealController("E460000000801");
            var dto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-XSD-46", EditSequence = "1" },
                TipoComprobante = "E46",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000", RazonSocialEmisor = "EXAMPLE TAXPAYER",
                    RncComprador = "US-987654321", RazonSocialComprador = "Miami Apparel Imports LLC",
                },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 2500m, MontoItbis = 0m, MontoTotal = 2500m },
                Lines = [new CanonicalLineDto { LineNumber = 1, ItemName = "Exportación Lote Textiles", Quantity = 25m, UnitPrice = 100m, Amount = 2500m }],
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.True(result is AcceptedResult, (result as BadRequestObjectResult)?.Value?.ToString() ?? result.GetType().Name);

            var stored = await db.EcfDocuments.SingleAsync();
            var xml = stored.SignedXmlContent!;

            Assert.Contains("<TipoeCF>46</TipoeCF>", xml);
            Assert.Contains("<IdentificadorExtranjero>US-987654321</IdentificadorExtranjero>", xml);
            Assert.Contains("<MontoGravadoTotal>2500.00</MontoGravadoTotal>", xml);
            Assert.Contains("<MontoGravadoI3>2500.00</MontoGravadoI3>", xml);
            Assert.Contains("<ITBIS3>0</ITBIS3>", xml);
            Assert.Contains("<TotalITBIS>0.00</TotalITBIS>", xml);
            Assert.Contains("<TotalITBIS3>0.00</TotalITBIS3>", xml);
            Assert.Contains("<MontoTotal>2500.00</MontoTotal>", xml);

            var validation = new EcfSchemaValidator().Validate(xml, XsdPath("e-CF 46 v.1.0.xsd"));
            Assert.True(validation.IsValid, string.Join("\n", validation.Errors));
        }

        [Fact]
        public async Task Tipo46_WhenLineItemHasTaxRate18_ForcesIndicadorFacturacionTo3_AndPassesXsd()
        {
            var (controller, db, _, _) = MakeRealController("E460000000802");
            var dto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-XSD-46-RULE244", EditSequence = "1" },
                TipoComprobante = "E46",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000", RazonSocialEmisor = "EXAMPLE TAXPAYER",
                    RncComprador = "US-987654321", RazonSocialComprador = "Miami Apparel Imports LLC",
                },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 176000m, MontoItbis = 0m, MontoTotal = 176000m },
                Lines = [new CanonicalLineDto
                {
                    LineNumber = 1,
                    ItemName = "WILLY TIPO CLUB 24X9X34GRS",
                    Quantity = 200m,
                    UnitPrice = 880m,
                    Amount = 176000m,
                    IndicadorFacturacion = "1" // ERP erroneously sent 1 (18% tax)
                }],
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.True(result is AcceptedResult, (result as BadRequestObjectResult)?.Value?.ToString() ?? result.GetType().Name);

            var stored = await db.EcfDocuments.SingleAsync(d => d.ENcf == "E460000000802");
            var xml = stored.SignedXmlContent!;

            // Verify DGII Rule 244: Line IndicadorFacturacion must be forced to 3 (Zero Rate), not 1
            Assert.Contains("<IndicadorFacturacion>3</IndicadorFacturacion>", xml);
            Assert.DoesNotContain("<IndicadorFacturacion>1</IndicadorFacturacion>", xml);

            var validation = new EcfSchemaValidator().Validate(xml, XsdPath("e-CF 46 v.1.0.xsd"));
            Assert.True(validation.IsValid, string.Join("\n", validation.Errors));
        }

        [Fact]
        public async Task Tipo46_WhenLineItemHasTaxRateExempt4_ForcesIndicadorFacturacionTo3_AndPassesXsd()
        {
            var (controller, db, _, _) = MakeRealController("E460000000803");
            var dto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-XSD-46-RULE244-EXEMPT", EditSequence = "1" },
                TipoComprobante = "E46",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000", RazonSocialEmisor = "EXAMPLE TAXPAYER",
                    RncComprador = "US-987654321", RazonSocialComprador = "Miami Apparel Imports LLC",
                },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 176000m, MontoItbis = 0m, MontoTotal = 176000m },
                Lines = [new CanonicalLineDto
                {
                    LineNumber = 1,
                    ItemName = "WILLY TIPO CLUB 24X9X34GRS",
                    Quantity = 200m,
                    UnitPrice = 880m,
                    Amount = 176000m,
                    IndicadorFacturacion = "4" // ERP erroneously sent 4 (Exempt)
                }],
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.True(result is AcceptedResult, (result as BadRequestObjectResult)?.Value?.ToString() ?? result.GetType().Name);

            var stored = await db.EcfDocuments.SingleAsync(d => d.ENcf == "E460000000803");
            var xml = stored.SignedXmlContent!;

            // Verify DGII Rule 244: Line IndicadorFacturacion must be forced to 3 (Zero Rate), never 4 (Exempt)
            Assert.Contains("<IndicadorFacturacion>3</IndicadorFacturacion>", xml);
            Assert.DoesNotContain("<IndicadorFacturacion>4</IndicadorFacturacion>", xml);

            var validation = new EcfSchemaValidator().Validate(xml, XsdPath("e-CF 46 v.1.0.xsd"));
            Assert.True(validation.IsValid, string.Join("\n", validation.Errors));
        }

        [Fact]
        public async Task Tipo47_GeneratedXml_IsValidAgainstDgiiXsd()
        {
            var (controller, db, _, _) = MakeRealController("E470000000801");
            var dto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-XSD-47", EditSequence = "1" },
                TipoComprobante = "E47",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000", RazonSocialEmisor = "EXAMPLE TAXPAYER",
                    RncComprador = "DE-123456789", RazonSocialComprador = "Software Cloud GmbH",
                },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 3000m, MontoItbis = 0m, MontoTotal = 3000m },
                Lines = [new CanonicalLineDto { LineNumber = 1, ItemName = "Licencia de Software Extranjero", Quantity = 1m, UnitPrice = 3000m, Amount = 3000m }],
                Retention = new CanonicalRetentionDto
                {
                    IndicadorAgenteRetencionoPercepcion = 1,
                    MontoIsrRetenido = 300m,
                },
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.True(result is AcceptedResult, (result as BadRequestObjectResult)?.Value?.ToString() ?? result.GetType().Name);

            var stored = await db.EcfDocuments.SingleAsync();
            var xml = stored.SignedXmlContent!;

            Assert.Contains("<TipoeCF>47</TipoeCF>", xml);
            Assert.DoesNotContain("<TipoIngresos>", xml);
            Assert.DoesNotContain("<RNCComprador>", xml);
            Assert.Contains("<IdentificadorExtranjero>DE-123456789</IdentificadorExtranjero>", xml);
            Assert.Contains("<MontoExento>3000.00</MontoExento>", xml);
            Assert.Contains("<TotalISRRetencion>300.00</TotalISRRetencion>", xml);
            Assert.Contains("<MontoISRRetenido>300.00</MontoISRRetenido>", xml);
            Assert.DoesNotContain("<MontoITBISRetenido>", xml);

            var validation = new EcfSchemaValidator().Validate(xml, XsdPath("e-CF 47 v.1.0.xsd"));
            Assert.True(validation.IsValid, string.Join("\n", validation.Errors));
        }

        [Fact]
        public void Arecf_GeneratedXml_IsValidAgainstDgiiXsd()
        {
            var unsignedArecf = @"<?xml version=""1.0"" encoding=""utf-8""?>
<ARECF>
  <DetalleAcusedeRecibo>
    <Version>1.0</Version>
    <RNCEmisor>101000000</RNCEmisor>
    <RNCComprador>130000000</RNCComprador>
    <eNCF>E310000000801</eNCF>
    <Estado>0</Estado>
    <FechaHoraAcuseRecibo>10-09-2026 21:00:00</FechaHoraAcuseRecibo>
  </DetalleAcusedeRecibo>
</ARECF>";

            using var arecfRsa = RSA.Create(2048);
            var arecfReq = new CertificateRequest("CN=130000000, O=Test Comprador, C=DO", arecfRsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var arecfCert = arecfReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
            var signer = new EcfXmlSigner(arecfCert);
            var signedArecf = signer.SignXml(unsignedArecf, "130000000");

            var validation = new EcfSchemaValidator().Validate(signedArecf, XsdPath("ARECF v1.0.xsd"));
            Assert.True(validation.IsValid, string.Join("\n", validation.Errors));
        }

        [Fact]
        public async Task SubmitCanonicalDocument_Tipo32_GeneratesXmlPassingDgiiXsd()
        {
            var (controller, db, _, _) = MakeRealController("E320000000101");
            var dto = new CanonicalDocumentDto
            {
                TipoComprobante = "E32",
                SourceReference = new SourceReferenceDto { TxnId = "TXN-32" },
                Header = new CanonicalHeaderDto
                {
                    FechaEmision = "2026-09-10",
                    RncComprador = "101000000",
                    RazonSocialComprador = "Juan Pérez Consumidor",
                },
                Totals = new CanonicalTotalsDto
                {
                    MontoSubtotal = 500m,
                    MontoGravadoTotal = 500m,
                    MontoItbis = 90m,
                    MontoTotal = 590m,
                    TaxBuckets = new List<CanonicalTaxBucketDto>
                    {
                        new() { Rate = 18, Base = 500m, Tax = 90m },
                    },
                },
                Lines = new List<CanonicalLineDto>
                {
                    new()
                    {
                        LineNumber = 1,
                        ItemName = "Producto Consumo",
                        Quantity = 1m,
                        UnitPrice = 500m,
                        Amount = 500m,
                    },
                },
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.True(result is AcceptedResult, (result as BadRequestObjectResult)?.Value?.ToString() ?? result.GetType().Name);

            var stored = await db.EcfDocuments.SingleAsync();
            var xml = stored.SignedXmlContent!;

            Assert.Contains("<TipoeCF>32</TipoeCF>", xml);
            Assert.Contains("<TipoIngresos>01</TipoIngresos>", xml);
            Assert.DoesNotContain("<FechaVencimientoSecuencia>", xml);
            Assert.Contains("<MontoTotal>590.00</MontoTotal>", xml);

            var validation = new EcfSchemaValidator().Validate(xml, XsdPath("e-CF 32 v.1.0.xsd"));
            Assert.True(validation.IsValid, string.Join("\n", validation.Errors));
        }

        [Fact]
        public async Task SubmitCanonicalDocument_Tipo32_Over250k_WithoutRnc_ReturnsBadRequest()
        {
            var (controller, _, _, _) = MakeRealController("E320000000002");
            var dto = new CanonicalDocumentDto
            {
                TipoComprobante = "E32",
                SourceReference = new SourceReferenceDto { TxnId = "TXN-32-OVER250K-FAIL" },
                Header = new CanonicalHeaderDto
                {
                    FechaEmision = "2026-09-10",
                    RncComprador = "",
                    RazonSocialComprador = "Consumidor Grande",
                },
                Totals = new CanonicalTotalsDto
                {
                    MontoSubtotal = 250000m,
                    MontoTotal = 295000m,
                },
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.IsType<BadRequestObjectResult>(result);
        }

        [Fact]
        public async Task SubmitCanonicalDocument_Tipo32_Over250k_WithForeignPassport_GeneratesXmlPassingDgiiXsd()
        {
            var (controller, db, _, _) = MakeRealController("E320000000003");
            var dto = new CanonicalDocumentDto
            {
                TipoComprobante = "E32",
                SourceReference = new SourceReferenceDto { TxnId = "TXN-32-PASSPORT" },
                Header = new CanonicalHeaderDto
                {
                    FechaEmision = "10/09/2026", // tests slash delimiter normalization
                    RncComprador = "PASSPORT-A987654",
                    RazonSocialComprador = "Turista Extranjero",
                },
                Totals = new CanonicalTotalsDto
                {
                    MontoSubtotal = 260000m,
                    MontoGravadoTotal = 260000m,
                    MontoItbis = 46800m,
                    MontoTotal = 306800m,
                    TaxBuckets = new List<CanonicalTaxBucketDto>
                    {
                        new() { Rate = 18, Base = 260000m, Tax = 46800m },
                    },
                },
                Lines = new List<CanonicalLineDto>
                {
                    new()
                    {
                        LineNumber = 1,
                        ItemName = "Joyería Fina",
                        Quantity = 1m,
                        UnitPrice = 260000m,
                        Amount = 260000m,
                    },
                },
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.True(result is AcceptedResult, (result as BadRequestObjectResult)?.Value?.ToString() ?? result.GetType().Name);

            var stored = await db.EcfDocuments.SingleAsync();
            var xml = stored.SignedXmlContent!;

            Assert.Contains("<IdentificadorExtranjero>PASSPORT-A987654</IdentificadorExtranjero>", xml);
            Assert.Contains("<FechaEmision>10-09-2026</FechaEmision>", xml);

            var validation = new EcfSchemaValidator().Validate(xml, XsdPath("e-CF 32 v.1.0.xsd"));
            Assert.True(validation.IsValid, string.Join("\n", validation.Errors));
        }

        [Fact]
        public async Task SubmitCanonicalDocument_Tipo41_WithRetention_EmitsTotalsRetencionAndPassesXsd()
        {
            var (controller, db, _, _) = MakeRealController("E410000000802");
            var dto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-41-RET-TOTALS" },
                TipoComprobante = "E41",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000",
                    RazonSocialEmisor = "EXAMPLE TAXPAYER",
                    RncComprador = "130000005",
                    RazonSocialComprador = "Proveedor Informal SRL",
                    FechaEmision = "2026-09-10",
                },
                Totals = new CanonicalTotalsDto
                {
                    MontoSubtotal = 1000m,
                    MontoGravadoTotal = 1000m,
                    MontoItbis = 180m,
                    MontoTotal = 1180m,
                    TaxBuckets = new List<CanonicalTaxBucketDto>
                    {
                        new() { Rate = 18, Base = 1000m, Tax = 180m },
                    },
                },
                Retention = new CanonicalRetentionDto
                {
                    IndicadorAgenteRetencionoPercepcion = 1,
                    MontoItbisRetenido = 180m,
                    MontoIsrRetenido = 100m,
                },
                Lines = new List<CanonicalLineDto>
                {
                    new()
                    {
                        LineNumber = 1,
                        ItemName = "Servicio Técnico Informal",
                        Quantity = 1m,
                        UnitPrice = 1000m,
                        Amount = 1000m,
                    },
                },
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.True(result is AcceptedResult, (result as BadRequestObjectResult)?.Value?.ToString() ?? result.GetType().Name);

            var stored = await db.EcfDocuments.SingleAsync();
            var xml = stored.SignedXmlContent!;

            Assert.Contains("<TotalITBISRetenido>180.00</TotalITBISRetenido>", xml);
            Assert.Contains("<TotalISRRetencion>100.00</TotalISRRetencion>", xml);

            var validation = new EcfSchemaValidator().Validate(xml, XsdPath("e-CF 41 v.1.0.xsd"));
            Assert.True(validation.IsValid, string.Join("\n", validation.Errors));
        }

        [Fact]
        public async Task SubmitCanonicalDocument_Tipo41_WithOnlyIsrRetention_EmitsZeroTotalITBISRetenido_AndPassesXsd()
        {
            var (controller, db, _, _) = MakeRealController("E410000000803");
            var dto = new CanonicalDocumentDto
            {
                SourceReference = new SourceReferenceDto { TxnId = "TXN-41-ISR-ONLY" },
                TipoComprobante = "E41",
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000",
                    RazonSocialEmisor = "EXAMPLE TAXPAYER",
                    RncComprador = "130000005",
                    RazonSocialComprador = "Vicente Maldonado",
                    FechaEmision = "2026-10-20",
                },
                Totals = new CanonicalTotalsDto
                {
                    MontoSubtotal = 122000m,
                    MontoExento = 122000m,
                    MontoItbis = 0m,
                    MontoTotal = 122000m,
                },
                Retention = new CanonicalRetentionDto
                {
                    IndicadorAgenteRetencionoPercepcion = 1,
                    MontoItbisRetenido = null,
                    MontoIsrRetenido = 3660m,
                },
                Lines = new List<CanonicalLineDto>
                {
                    new()
                    {
                        LineNumber = 1,
                        ItemName = "Transporte y Envios",
                        Quantity = 1m,
                        UnitPrice = 122000m,
                        Amount = 122000m,
                        IndicadorFacturacion = "4",
                    },
                },
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.True(result is AcceptedResult, (result as BadRequestObjectResult)?.Value?.ToString() ?? result.GetType().Name);

            var stored = await db.EcfDocuments.SingleAsync();
            var xml = stored.SignedXmlContent!;

            // DGII rule 11160 requires TotalITBISRetenido and MontoITBISRetenido to be emitted as 0.00 when withholding applies
            Assert.Contains("<TotalITBISRetenido>0.00</TotalITBISRetenido>", xml);
            Assert.Contains("<MontoITBISRetenido>0.00</MontoITBISRetenido>", xml);

            // ISR retention must be emitted
            Assert.Contains("<TotalISRRetencion>3660.00</TotalISRRetencion>", xml);
            Assert.Contains("<MontoISRRetenido>3660.00</MontoISRRetenido>", xml);

            var validation = new EcfSchemaValidator().Validate(xml, XsdPath("e-CF 41 v.1.0.xsd"));
            Assert.True(validation.IsValid, string.Join("\n", validation.Errors));
        }

        [Fact]
        public async Task Tipo31_And_Tipo32_WithCorreoComprador_IsValidAgainstDgiiXsd()
        {
            var (controller, db, _, _) = MakeRealController("E310000000301");

            var dto = new CanonicalDocumentDto
            {
                DocumentKind = "Invoice",
                TipoComprobante = "E31",
                SourceReference = new SourceReferenceDto
                {
                    TxnId = "TXN-EMAIL-31",
                    EditSequence = "1",
                },
                Header = new CanonicalHeaderDto
                {
                    RncComprador = "101010101",
                    RazonSocialComprador = "COMPRADOR CORP SRL",
                    CorreoComprador = "facturacion@comprador.com",
                    FechaEmision = "2026-04-15",
                },
                Totals = new CanonicalTotalsDto
                {
                    MontoGravadoTotal = 1000m,
                    MontoExento = 0m,
                    MontoItbis = 180m,
                    MontoTotal = 1180m,
                    TaxBuckets =
                    [
                        new() { Rate = 18, Base = 1000m, Tax = 180m }
                    ],
                },
                Lines =
                [
                    new()
                    {
                        LineNumber = 1,
                        ItemName = "Licencia de Software",
                        Quantity = 1m,
                        UnitPrice = 1000m,
                        Amount = 1000m,
                    },
                ],
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.True(result is AcceptedResult, (result as BadRequestObjectResult)?.Value?.ToString() ?? result.GetType().Name);

            var stored = await db.EcfDocuments.SingleAsync();
            var xml = stored.SignedXmlContent!;

            Assert.Contains("<CorreoComprador>facturacion@comprador.com</CorreoComprador>", xml);

            var validation = new EcfSchemaValidator().Validate(xml, XsdPath("e-CF 31 v.1.0.xsd"));
            Assert.True(validation.IsValid, string.Join("\n", validation.Errors));
        }

        [Fact]
        public async Task Tipo43_UsdForeignCurrency_Bill_EmitsDopTotals_OtraMoneda_And_PassesDgiiXsd()
        {
            var (controller, db, _, _) = MakeRealController("E430000000014");

            var dto = new CanonicalDocumentDto
            {
                DocumentKind = "Bill",
                TipoComprobante = "E43",
                Ncf = "B1300002709",
                SourceReference = new SourceReferenceDto
                {
                    TxnId = "AE1AE7-1793636542",
                    EditSequence = "B1300002709",
                },
                Header = new CanonicalHeaderDto
                {
                    FechaEmision = "2026-10-30",
                    RazonSocialComprador = "EXAMPLE TAXPAYER DOLAR",
                },
                Currency = new CanonicalCurrencyDto
                {
                    Code = "USD",
                    ExchangeRate = 60.16m,
                },
                Totals = new CanonicalTotalsDto
                {
                    MontoSubtotal = 10807.02m,
                    MontoExento = 10807.02m,
                    MontoItbis = 0m,
                    MontoTotal = 10807.02m,
                },
                Lines =
                [
                    new()
                    {
                        LineNumber = 1,
                        ItemName = "6215 · Servicios de Informatica",
                        Quantity = 1m,
                        UnitPrice = 10807.02m,
                        Amount = 10807.02m,
                        IndicadorFacturacion = "4",
                    },
                ],
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.True(result is AcceptedResult, (result as BadRequestObjectResult)?.Value?.ToString() ?? result.GetType().Name);

            var stored = await db.EcfDocuments.SingleAsync();
            Assert.Equal(650150.32m, stored.TotalAmount);
            Assert.Equal(0m, stored.ItbisAmount);

            var xml = stored.SignedXmlContent!;
            Assert.Contains("<MontoExento>650150.32</MontoExento>", xml);
            Assert.Contains("<MontoTotal>650150.32</MontoTotal>", xml);
            Assert.Contains("<TipoMoneda>USD</TipoMoneda>", xml);
            Assert.Contains("<TipoCambio>60.16</TipoCambio>", xml);
            Assert.Contains("<MontoExentoOtraMoneda>10807.02</MontoExentoOtraMoneda>", xml);
            Assert.Contains("<MontoTotalOtraMoneda>10807.02</MontoTotalOtraMoneda>", xml);
            Assert.Contains("<PrecioUnitarioItem>650150.32</PrecioUnitarioItem>", xml);
            Assert.Contains("<PrecioOtraMoneda>10807.02</PrecioOtraMoneda>", xml);
            Assert.Contains("<MontoItemOtraMoneda>10807.02</MontoItemOtraMoneda>", xml);
            Assert.Contains("<MontoItem>650150.32</MontoItem>", xml);

            var validation = new EcfSchemaValidator().Validate(xml, XsdPath("e-CF 43 v.1.0.xsd"));
            Assert.True(validation.IsValid, string.Join("\n", validation.Errors));
        }

        [Fact]
        public async Task Tipo31_UsdForeignCurrency_TaxedAndExemptLines_PassesDgiiXsd()
        {
            var (controller, db, _, _) = MakeRealController("E310000000401");

            var dto = new CanonicalDocumentDto
            {
                DocumentKind = "Invoice",
                TipoComprobante = "E31",
                SourceReference = new SourceReferenceDto
                {
                    TxnId = "TXN-USD-31",
                    EditSequence = "1",
                },
                Header = new CanonicalHeaderDto
                {
                    RncComprador = "101010101",
                    RazonSocialComprador = "COMPRADOR USD SRL",
                    FechaEmision = "2026-10-30",
                },
                Currency = new CanonicalCurrencyDto
                {
                    Code = "USD",
                    ExchangeRate = 60.16m,
                },
                Totals = new CanonicalTotalsDto
                {
                    MontoSubtotal = 150m,
                    MontoGravadoTotal = 100m,
                    MontoExento = 50m,
                    MontoItbis = 18m,
                    MontoTotal = 168m,
                    TaxBuckets =
                    [
                        new() { Rate = 18, Base = 100m, Tax = 18m }
                    ],
                },
                Lines =
                [
                    new()
                    {
                        LineNumber = 1,
                        ItemName = "Consultoría Técnica",
                        Quantity = 2m,
                        UnitPrice = 50m,
                        Amount = 100m,
                        IndicadorFacturacion = "1",
                    },
                    new()
                    {
                        LineNumber = 2,
                        ItemName = "Servicio Exento",
                        Quantity = 1m,
                        UnitPrice = 50m,
                        Amount = 50m,
                        IndicadorFacturacion = "4",
                    },
                ],
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.True(result is AcceptedResult, (result as BadRequestObjectResult)?.Value?.ToString() ?? result.GetType().Name);

            var stored = await db.EcfDocuments.SingleAsync();
            // Gravado DOP = 6016.00, Exento DOP = 3008.00, ITBIS DOP = round(6016 * 0.18, 2) = 1082.88 => Total = 10106.88
            Assert.Equal(10106.88m, stored.TotalAmount);
            Assert.Equal(1082.88m, stored.ItbisAmount);

            var xml = stored.SignedXmlContent!;
            Assert.Contains("<MontoGravadoTotal>6016.00</MontoGravadoTotal>", xml);
            Assert.Contains("<MontoExento>3008.00</MontoExento>", xml);
            Assert.Contains("<TotalITBIS>1082.88</TotalITBIS>", xml);
            Assert.Contains("<MontoTotal>10106.88</MontoTotal>", xml);
            Assert.Contains("<MontoGravadoTotalOtraMoneda>100.00</MontoGravadoTotalOtraMoneda>", xml);
            Assert.Contains("<MontoExentoOtraMoneda>50.00</MontoExentoOtraMoneda>", xml);
            Assert.Contains("<TotalITBISOtraMoneda>18.00</TotalITBISOtraMoneda>", xml);
            Assert.Contains("<MontoTotalOtraMoneda>168.00</MontoTotalOtraMoneda>", xml);

            var validation = new EcfSchemaValidator().Validate(xml, XsdPath("e-CF 31 v.1.0.xsd"));
            Assert.True(validation.IsValid, string.Join("\n", validation.Errors));
        }

        [Fact]
        public async Task Tipo46_And_Tipo47_UsdForeignCurrency_PassRespectiveDgiiXsds()
        {
            // 1. E46 Exportación in USD
            var (c46, db46, _, _) = MakeRealController("E460000000099");
            var dto46 = new CanonicalDocumentDto
            {
                DocumentKind = "Invoice",
                TipoComprobante = "E46",
                SourceReference = new SourceReferenceDto { TxnId = "TXN-USD-46", EditSequence = "1" },
                Header = new CanonicalHeaderDto
                {
                    IdentificadorExtranjero = "EXTRANJERO",
                    RazonSocialComprador = "FOREIGN BUYER LLC",
                    FechaEmision = "2026-10-30",
                },
                Currency = new CanonicalCurrencyDto { Code = "USD", ExchangeRate = 60.16m },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 1000m, MontoGravadoTotal = 1000m, MontoItbis = 0m, MontoTotal = 1000m },
                Lines = [new() { LineNumber = 1, ItemName = "Export Mercancía", Quantity = 10m, UnitPrice = 100m, Amount = 1000m, IndicadorFacturacion = "3" }],
            };

            var res46 = await c46.SubmitCanonicalDocument(dto46);
            Assert.True(res46 is AcceptedResult, (res46 as BadRequestObjectResult)?.Value?.ToString() ?? res46.GetType().Name);
            var xml46 = (await db46.EcfDocuments.SingleAsync()).SignedXmlContent!;
            Assert.Contains("<MontoGravado3OtraMoneda>1000.00</MontoGravado3OtraMoneda>", xml46);
            Assert.Contains("<MontoTotal>60160.00</MontoTotal>", xml46);
            var val46 = new EcfSchemaValidator().Validate(xml46, XsdPath("e-CF 46 v.1.0.xsd"));
            Assert.True(val46.IsValid, string.Join("\n", val46.Errors));

            // 2. E47 Pagos al Exterior in USD with 27% ISR retention
            var (c47, db47, _, _) = MakeRealController("E470000000099");
            var dto47 = new CanonicalDocumentDto
            {
                DocumentKind = "Bill",
                TipoComprobante = "E47",
                SourceReference = new SourceReferenceDto { TxnId = "TXN-USD-47", EditSequence = "1" },
                Header = new CanonicalHeaderDto
                {
                    IdentificadorExtranjero = "US-99887766",
                    RazonSocialComprador = "SAAS VENDOR INC",
                    FechaEmision = "2026-10-30",
                },
                Currency = new CanonicalCurrencyDto { Code = "USD", ExchangeRate = 60.16m },
                Retention = new CanonicalRetentionDto { IndicadorAgenteRetencionoPercepcion = 1, MontoIsrRetenido = 270m },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 1000m, MontoExento = 1000m, MontoTotal = 1000m },
                Lines = [new() { LineNumber = 1, ItemName = "Suscripción Anual Cloud", Quantity = 1m, UnitPrice = 1000m, Amount = 1000m, IndicadorFacturacion = "4" }],
            };

            var res47 = await c47.SubmitCanonicalDocument(dto47);
            Assert.True(res47 is AcceptedResult, (res47 as BadRequestObjectResult)?.Value?.ToString() ?? res47.GetType().Name);
            var xml47 = (await db47.EcfDocuments.SingleAsync()).SignedXmlContent!;
            Assert.Contains("<TotalISRRetencion>16243.20</TotalISRRetencion>", xml47);
            Assert.Contains("<MontoISRRetenido>16243.20</MontoISRRetenido>", xml47);
            Assert.Contains("<MontoExentoOtraMoneda>1000.00</MontoExentoOtraMoneda>", xml47);
            var val47 = new EcfSchemaValidator().Validate(xml47, XsdPath("e-CF 47 v.1.0.xsd"));
            Assert.True(val47.IsValid, string.Join("\n", val47.Errors));
        }

        [Fact]
        public async Task Tipo32_UsdForeignCurrency_Over250kDopEquivalent_RequiresRncComprador()
        {
            var (controller, _, _, _) = MakeRealController("E320000000999");
            var dto = new CanonicalDocumentDto
            {
                DocumentKind = "Invoice",
                TipoComprobante = "E32",
                SourceReference = new SourceReferenceDto { TxnId = "TXN-USD-32-HIGH", EditSequence = "1" },
                Header = new CanonicalHeaderDto
                {
                    RazonSocialComprador = "CONSUMIDOR FINAL",
                    FechaEmision = "2026-10-30",
                },
                Currency = new CanonicalCurrencyDto { Code = "USD", ExchangeRate = 60.16m },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 5000m, MontoExento = 5000m, MontoTotal = 5000m },
                Lines = [new() { LineNumber = 1, ItemName = "Equipo Industrial", Quantity = 1m, UnitPrice = 5000m, Amount = 5000m, IndicadorFacturacion = "4" }],
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.IsType<BadRequestObjectResult>(result);
        }

        [Fact]
        public async Task InvalidForeignCurrencyOrZeroRate_ReturnsBadRequest()
        {
            var (controller, db, _, _) = MakeRealController("E430000000999");
            var dto = new CanonicalDocumentDto
            {
                DocumentKind = "Bill",
                TipoComprobante = "E43",
                SourceReference = new SourceReferenceDto { TxnId = "TXN-BAD-CURR", EditSequence = "1" },
                Header = new CanonicalHeaderDto { FechaEmision = "2026-10-30" },
                Currency = new CanonicalCurrencyDto { Code = "USD", ExchangeRate = 0m },
                Totals = new CanonicalTotalsDto { MontoSubtotal = 100m, MontoExento = 100m, MontoTotal = 100m },
                Lines = [new() { LineNumber = 1, ItemName = "Gasto", Quantity = 1m, UnitPrice = 100m, Amount = 100m }],
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            Assert.IsType<BadRequestObjectResult>(result);
            Assert.Empty(await db.EcfDocuments.ToListAsync());
        }

        [Fact]
        public async Task Tipo31_WithCodigoModificacion3_ReturnsBadRequestBeforeSequenceAllocation_DgiiRule613()
        {
            var (controller, db, _, _) = MakeRealController("E310000000293");
            var dto = new CanonicalDocumentDto
            {
                DocumentKind = "Invoice",
                TipoComprobante = "E31",
                SourceReference = new SourceReferenceDto { TxnId = "CFB4A-1793645147", EditSequence = "1" },
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000",
                    RazonSocialEmisor = "EXAMPLE TAXPAYER SRL",
                    RncComprador = "101812761",
                    RazonSocialComprador = "EDESSA SA",
                    FechaEmision = "2026-11-02"
                },
                Totals = new CanonicalTotalsDto
                {
                    MontoSubtotal = 870472.70m,
                    MontoGravadoTotal = 870472.70m,
                    MontoItbis = 156685.09m,
                    MontoTotal = 1027157.79m
                },
                Lines = [new() { LineNumber = 1, ItemName = "CREMICA", Quantity = 1m, UnitPrice = 870472.70m, Amount = 870472.70m, IndicadorFacturacion = "1" }],
                References = new CanonicalReferencesDto
                {
                    CorrectsENcf = "B0400022008",
                    CodigoModificacion = 3,
                    RazonModificacion = "Corrección de Montos",
                    FechaNcfModificado = "2026-11-02"
                }
            };

            var result = await controller.SubmitCanonicalDocument(dto);
            var badReq = Assert.IsType<BadRequestObjectResult>(result);
            Assert.Contains("613", badReq.Value?.ToString() ?? string.Empty);
            Assert.Empty(await db.EcfDocuments.ToListAsync());
        }

        [Fact]
        public async Task PreFoldedNetDiscountLines_ReconstructGrossUnitPriceAndPassXsdValidation()
        {
            // Production scenario 100082607 (SURTICRISS): Qty=25, Net UnitPrice=807.324, Net Amount=20183.10, DiscountAmount=411.90
            var (controller31, db31, _, _) = MakeRealController("E310000000907");
            var dto31 = new CanonicalDocumentDto
            {
                DocumentKind = "Invoice",
                TipoComprobante = "E31",
                SourceReference = new SourceReferenceDto { TxnId = "CFB68-1793645512", EditSequence = "1" },
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000",
                    RazonSocialEmisor = "EXAMPLE TAXPAYER SRL",
                    RncComprador = "130388318",
                    RazonSocialComprador = "SURTICRISS",
                    FechaEmision = "2026-11-02"
                },
                Totals = new CanonicalTotalsDto
                {
                    MontoSubtotal = 20183.10m,
                    MontoGravadoTotal = 20183.10m,
                    MontoItbis = 3632.96m,
                    MontoTotal = 23816.06m,
                    TaxBuckets = [new() { Rate = 18, Base = 20183.10m, Tax = 3632.96m }]
                },
                Lines =
                [
                    new()
                    {
                        LineNumber = 1,
                        ItemName = "CREMICA QUESO 12X12X36GR",
                        Quantity = 25m,
                        UnitPrice = 807.324m,
                        Amount = 20183.10m,
                        DiscountAmount = 411.90m,
                        IndicadorFacturacion = "1"
                    }
                ]
            };

            var res31 = await controller31.SubmitCanonicalDocument(dto31);
            Assert.IsType<AcceptedResult>(res31);
            var doc31 = await db31.EcfDocuments.SingleAsync();
            Assert.Contains("<PrecioUnitarioItem>823.80</PrecioUnitarioItem>", doc31.XmlContent);
            Assert.Contains("<DescuentoMonto>411.90</DescuentoMonto>", doc31.XmlContent);
            Assert.Contains("<MontoItem>20183.10</MontoItem>", doc31.XmlContent);
            var val31 = new EcfSchemaValidator().Validate(doc31.SignedXmlContent!, XsdPath("e-CF 31 v.1.0.xsd"));
            Assert.True(val31.IsValid, string.Join("\n", val31.Errors));

            // Production scenario 200120316 (VENTAS DE OFICINA EMPLEADOS): 3 fractional lines with pre-folded discounts
            var (controller32, db32, _, _) = MakeRealController("E320000000316");
            var dto32 = new CanonicalDocumentDto
            {
                DocumentKind = "Invoice",
                TipoComprobante = "E32",
                SourceReference = new SourceReferenceDto { TxnId = "CFC46-1793654457", EditSequence = "1" },
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000",
                    RazonSocialEmisor = "EXAMPLE TAXPAYER SRL",
                    RazonSocialComprador = "VENTAS DE OFICINA EMPLEADOS",
                    FechaEmision = "2026-11-02"
                },
                Totals = new CanonicalTotalsDto
                {
                    MontoSubtotal = 246.33m,
                    MontoGravadoTotal = 246.33m,
                    MontoItbis = 44.34m,
                    MontoTotal = 290.67m,
                    TaxBuckets = [new() { Rate = 18, Base = 246.33m, Tax = 44.34m }]
                },
                Lines =
                [
                    new() { LineNumber = 1, ItemName = "CREMICA LECHE 10X24X18GR", Quantity = 0.1m, UnitPrice = 625.4m, Amount = 62.54m, DiscountAmount = 6.95m, IndicadorFacturacion = "1" },
                    new() { LineNumber = 2, ItemName = "CREMICA MANTEQUILLA 12X12X36GR", Quantity = 0.0833m, UnitPrice = 741.42m, Amount = 61.76m, DiscountAmount = 6.86m, IndicadorFacturacion = "1" },
                    new() { LineNumber = 3, ItemName = "GOZADERA CHOCOLATE BLANCO 6X200UND", Quantity = 0.16666m, UnitPrice = 732.21m, Amount = 122.03m, DiscountAmount = 13.56m, IndicadorFacturacion = "1" }
                ]
            };

            var res32 = await controller32.SubmitCanonicalDocument(dto32);
            Assert.IsType<AcceptedResult>(res32);
            var doc32 = await db32.EcfDocuments.SingleAsync();
            Assert.Contains("<DescuentoMonto>6.95</DescuentoMonto>", doc32.XmlContent);
            Assert.Contains("<DescuentoMonto>6.86</DescuentoMonto>", doc32.XmlContent);
            Assert.Contains("<DescuentoMonto>13.56</DescuentoMonto>", doc32.XmlContent);
            var val32 = new EcfSchemaValidator().Validate(doc32.SignedXmlContent!, XsdPath("e-CF 32 v.1.0.xsd"));
            Assert.True(val32.IsValid, string.Join("\n", val32.Errors));
        }

        [Fact]
        public async Task Tipo34_CancellingTipo43InDop_AndReissuingTipo43InUsd_PassDgiiXsd()
        {
            // Step 1: E34 (CodigoModificacion = 1) annulling E430000000014 in DOP (10,807.02)
            var (controller34, db34, _, _) = MakeRealController("E340000000364");
            var dto34 = new CanonicalDocumentDto
            {
                DocumentKind = "CreditNote",
                TipoComprobante = "E34",
                SourceReference = new SourceReferenceDto { TxnId = "NC-ANULA-E430000000014", EditSequence = "1" },
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000",
                    RazonSocialEmisor = "EXAMPLE TAXPAYER SRL",
                    RazonSocialComprador = "EXAMPLE TAXPAYER DOLAR",
                    FechaEmision = "2026-11-02"
                },
                Currency = new CanonicalCurrencyDto { Code = "DOP", ExchangeRate = 1m },
                Totals = new CanonicalTotalsDto
                {
                    MontoSubtotal = 10807.02m,
                    MontoExento = 10807.02m,
                    MontoGravadoTotal = 0m,
                    MontoItbis = 0m,
                    MontoTotal = 10807.02m
                },
                References = new CanonicalReferencesDto
                {
                    CorrectsENcf = "E430000000014",
                    CodigoModificacion = 1,
                    RazonModificacion = "Anulación de comprobante por corrección de moneda",
                    FechaNcfModificado = "2026-10-30"
                },
                Lines =
                [
                    new()
                    {
                        LineNumber = 1,
                        ItemName = "6215 · Servicios de Informatica",
                        Quantity = 1m,
                        UnitPrice = 10807.02m,
                        Amount = 10807.02m,
                        IndicadorFacturacion = "4"
                    }
                ]
            };

            var res34 = await controller34.SubmitCanonicalDocument(dto34);
            Assert.IsType<AcceptedResult>(res34);
            var doc34 = await db34.EcfDocuments.SingleAsync();
            var xml34 = doc34.SignedXmlContent!;

            Assert.Contains("<TipoeCF>34</TipoeCF>", xml34);
            Assert.DoesNotContain("<Comprador>", xml34);
            Assert.DoesNotContain("<TipoIngresos>", xml34);
            Assert.DoesNotContain("<IndicadorMontoGravado>", xml34);
            Assert.DoesNotContain("<TotalITBIS>", xml34);
            Assert.Contains("<MontoExento>10807.02</MontoExento>", xml34);
            Assert.Contains("<MontoTotal>10807.02</MontoTotal>", xml34);
            Assert.Contains("<IndicadorFacturacion>4</IndicadorFacturacion>", xml34);
            Assert.Contains("<NCFModificado>E430000000014</NCFModificado>", xml34);
            Assert.Contains("<CodigoModificacion>1</CodigoModificacion>", xml34);

            var val34 = new EcfSchemaValidator().Validate(xml34, XsdPath("e-CF 34 v.1.0.xsd"));
            Assert.True(val34.IsValid, string.Join("\n", val34.Errors));

            // Step 2: Replacement E43 emitted in USD @ 60.16 (USD 10,807.02 -> DOP 650,150.32)
            var (controller43, db43, _, _) = MakeRealController("E430000000015");
            var dto43 = new CanonicalDocumentDto
            {
                DocumentKind = "MinorExpense",
                TipoComprobante = "E43",
                SourceReference = new SourceReferenceDto { TxnId = "BILL-B1300002709-REISSUE", EditSequence = "1" },
                Header = new CanonicalHeaderDto
                {
                    RncEmisor = "101000000",
                    RazonSocialEmisor = "EXAMPLE TAXPAYER SRL",
                    FechaEmision = "2026-11-02"
                },
                Currency = new CanonicalCurrencyDto { Code = "USD", ExchangeRate = 60.16m },
                Totals = new CanonicalTotalsDto
                {
                    MontoSubtotal = 10807.02m,
                    MontoExento = 10807.02m,
                    MontoItbis = 0m,
                    MontoTotal = 10807.02m
                },
                Lines =
                [
                    new()
                    {
                        LineNumber = 1,
                        ItemName = "6215 · Servicios de Informatica",
                        Quantity = 1m,
                        UnitPrice = 10807.02m,
                        Amount = 10807.02m,
                        IndicadorFacturacion = "4"
                    }
                ]
            };

            var res43 = await controller43.SubmitCanonicalDocument(dto43);
            Assert.IsType<AcceptedResult>(res43);
            var doc43 = await db43.EcfDocuments.SingleAsync();
            var xml43 = doc43.SignedXmlContent!;

            Assert.Equal(650150.32m, doc43.TotalAmount);
            Assert.DoesNotContain("<Comprador>", xml43);
            Assert.Contains("<MontoExento>650150.32</MontoExento>", xml43);
            Assert.Contains("<MontoTotal>650150.32</MontoTotal>", xml43);
            Assert.Contains("<TipoMoneda>USD</TipoMoneda>", xml43);
            Assert.Contains("<TipoCambio>60.16</TipoCambio>", xml43);
            Assert.Contains("<MontoExentoOtraMoneda>10807.02</MontoExentoOtraMoneda>", xml43);
            Assert.Contains("<MontoTotalOtraMoneda>10807.02</MontoTotalOtraMoneda>", xml43);

            var val43 = new EcfSchemaValidator().Validate(xml43, XsdPath("e-CF 43 v.1.0.xsd"));
            Assert.True(val43.IsValid, string.Join("\n", val43.Errors));
        }
    }
}
