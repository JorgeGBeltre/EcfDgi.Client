using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using EcfDgii.Client.Api.Infrastructure.Security;
using EcfDgii.Client.Infrastructure.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace UnitTests.Security
{
    public class WorkerAuthenticationHandlerTests
    {
        private readonly Mock<IOptionsMonitor<AuthenticationSchemeOptions>> _optionsMock;
        private readonly Mock<ILoggerFactory> _loggerFactoryMock;
        private readonly Mock<UrlEncoder> _encoderMock;
        private readonly Mock<IWorkerKeyResolver> _keyResolverMock;
        private readonly MemoryNonceCache _nonceCache;

        public WorkerAuthenticationHandlerTests()
        {
            _optionsMock = new Mock<IOptionsMonitor<AuthenticationSchemeOptions>>();
            _optionsMock.Setup(o => o.Get(It.IsAny<string>())).Returns(new AuthenticationSchemeOptions());
            _loggerFactoryMock = new Mock<ILoggerFactory>();
            _loggerFactoryMock.Setup(l => l.CreateLogger(It.IsAny<string>())).Returns(new Mock<ILogger>().Object);
            _encoderMock = new Mock<UrlEncoder>();

            _keyResolverMock = new Mock<IWorkerKeyResolver>();
            _keyResolverMock.Setup(r => r.GetKeyInfoAsync("worker-key-1"))
                .ReturnsAsync(new WorkerKeyInfo
                {
                    KeyId = "worker-key-1",
                    Secret = "SuperSecretKey123!",
                    TenantId = "tenant-abc",
                    AllowedRncs = new List<string> { "101010101" },
                    IsActive = true
                });

            var memoryCache = new MemoryCache(new MemoryCacheOptions());
            _nonceCache = new MemoryNonceCache(memoryCache);
        }

        [Fact]
        public async Task MissingHeaders_ReturnsFail()
        {
            var context = new DefaultHttpContext();
            var handler = CreateHandler(context);

            var result = await handler.AuthenticateAsync();

            Assert.False(result.Succeeded);
            Assert.Contains("Missing required authentication headers", result.Failure?.Message);
        }

        [Fact]
        public async Task ExpiredTimestamp_ReturnsFailWithDriftCode()
        {
            var context = new DefaultHttpContext();
            context.Request.Headers[WorkerAuthenticationHandler.KeyIdHeader] = "worker-key-1";
            context.Request.Headers[WorkerAuthenticationHandler.TimestampHeader] = (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 400).ToString();
            context.Request.Headers[WorkerAuthenticationHandler.NonceHeader] = Guid.NewGuid().ToString("N");
            context.Request.Headers[WorkerAuthenticationHandler.SignatureHeader] = "dummy-signature";

            var handler = CreateHandler(context);
            var result = await handler.AuthenticateAsync();

            Assert.False(result.Succeeded);
            Assert.Contains("timestamp_drift", result.Failure?.Message);
        }

        [Fact]
        public async Task ReplayedNonce_ReturnsFailWithNonceCode()
        {
            var nonce = Guid.NewGuid().ToString("N");
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
            var keyId = "worker-key-1";
            var secret = "SuperSecretKey123!";

            _nonceCache.TryAddNonce(keyId, nonce, TimeSpan.FromMinutes(5));

            var canonicalString = CanonicalRequestHelper.BuildCanonicalString("GET", "/api/test", timestamp, nonce, string.Empty);
            var signature = CanonicalRequestHelper.ComputeHmacSha256(secret, canonicalString);

            var context = new DefaultHttpContext();
            context.Request.Method = "GET";
            context.Request.Path = "/api/test";

            context.Request.Headers[WorkerAuthenticationHandler.KeyIdHeader] = keyId;
            context.Request.Headers[WorkerAuthenticationHandler.TimestampHeader] = timestamp;
            context.Request.Headers[WorkerAuthenticationHandler.NonceHeader] = nonce;
            context.Request.Headers[WorkerAuthenticationHandler.SignatureHeader] = signature;

            var handler = CreateHandler(context);
            var result = await handler.AuthenticateAsync();

            Assert.False(result.Succeeded);
            Assert.Contains("nonce_replayed", result.Failure?.Message);
        }

        [Fact]
        public async Task ValidCanonicalSignature_ReturnsSuccessWithClaims()
        {
            var keyId = "worker-key-1";
            var secret = "SuperSecretKey123!";
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
            var nonce = Guid.NewGuid().ToString("N");
            var bodyStr = "{\"test\":true}";

            var canonicalString = CanonicalRequestHelper.BuildCanonicalString("POST", "/api/test", timestamp, nonce, bodyStr);
            var signature = CanonicalRequestHelper.ComputeHmacSha256(secret, canonicalString);

            var context = new DefaultHttpContext();
            context.Request.Method = "POST";
            context.Request.Path = "/api/test";
            context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(bodyStr));

            context.Request.Headers[WorkerAuthenticationHandler.KeyIdHeader] = keyId;
            context.Request.Headers[WorkerAuthenticationHandler.TimestampHeader] = timestamp;
            context.Request.Headers[WorkerAuthenticationHandler.NonceHeader] = nonce;
            context.Request.Headers[WorkerAuthenticationHandler.SignatureHeader] = signature;

            var handler = CreateHandler(context);
            var result = await handler.AuthenticateAsync();

            Assert.True(result.Succeeded);
            Assert.NotNull(result.Principal);
            Assert.Equal("worker", result.Principal.FindFirst("client_type")?.Value);
            Assert.Equal("worker-key-1", result.Principal.FindFirst("worker_key_id")?.Value);
            Assert.Equal("tenant-abc", result.Principal.FindFirst("tenant_id")?.Value);
            Assert.Equal("101010101", result.Principal.FindFirst("allowed_rncs")?.Value);
        }

        [Fact]
        public async Task WorkerAuth_WildcardAllowedRncs_EmitsWildcardClaim()
        {
            _keyResolverMock.Setup(r => r.GetKeyInfoAsync("worker-wildcard"))
                .ReturnsAsync(new WorkerKeyInfo
                {
                    KeyId = "worker-wildcard",
                    Secret = "SuperSecretKey123!",
                    TenantId = "tenant-wildcard",
                    AllowedRncs = new List<string> { "*" },
                    IsActive = true
                });

            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
            var nonce = Guid.NewGuid().ToString("N");
            var bodyStr = "{}";
            var canonicalString = CanonicalRequestHelper.BuildCanonicalString("GET", "/api/test", timestamp, nonce, bodyStr);
            var signature = CanonicalRequestHelper.ComputeHmacSha256("SuperSecretKey123!", canonicalString);

            var context = new DefaultHttpContext();
            context.Request.Method = "GET";
            context.Request.Path = "/api/test";
            context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(bodyStr));

            context.Request.Headers[WorkerAuthenticationHandler.KeyIdHeader] = "worker-wildcard";
            context.Request.Headers[WorkerAuthenticationHandler.TimestampHeader] = timestamp;
            context.Request.Headers[WorkerAuthenticationHandler.NonceHeader] = nonce;
            context.Request.Headers[WorkerAuthenticationHandler.SignatureHeader] = signature;

            var handler = CreateHandler(context);
            var result = await handler.AuthenticateAsync();

            Assert.True(result.Succeeded);
            Assert.Equal("*", result.Principal?.FindFirst("allowed_rncs")?.Value);
        }

        [Fact]
        public async Task ChunkedBodyExceedingMaxLimit_WithoutContentLengthHeader_ReturnsFail()
        {
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
            var nonce = Guid.NewGuid().ToString("N");
            var oversizedBytes = new byte[(10 * 1024 * 1024) + 128];
            Array.Fill(oversizedBytes, (byte)'A');

            var context = new DefaultHttpContext();
            context.Request.Method = "POST";
            context.Request.Path = "/api/test";
            context.Request.Body = new NonLengthReportingStream(oversizedBytes);
            context.Request.ContentLength = null;

            context.Request.Headers[WorkerAuthenticationHandler.KeyIdHeader] = "worker-key-1";
            context.Request.Headers[WorkerAuthenticationHandler.TimestampHeader] = timestamp;
            context.Request.Headers[WorkerAuthenticationHandler.NonceHeader] = nonce;
            context.Request.Headers[WorkerAuthenticationHandler.SignatureHeader] = "dummy-signature";

            var handler = CreateHandler(context);
            var result = await handler.AuthenticateAsync();

            Assert.False(result.Succeeded);
            Assert.Contains("exceeds max allowed size", result.Failure?.Message);
        }

        [Fact]
        public async Task RawBytesBody_WithNonUtf8OrBomBytes_HashesExactWireBytes()
        {
            var keyId = "worker-key-1";
            var secret = "SuperSecretKey123!";
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
            var nonce = Guid.NewGuid().ToString("N");

            var bomPrefixedBytes = new byte[] { 0xEF, 0xBB, 0xBF, (byte)'{', (byte)'}' };
            var unprefixedCanonical = CanonicalRequestHelper.BuildCanonicalString("POST", "/api/test", timestamp, nonce, "{}");
            var forgedBomSignature = CanonicalRequestHelper.ComputeHmacSha256(secret, unprefixedCanonical);

            var context1 = new DefaultHttpContext();
            context1.Request.Method = "POST";
            context1.Request.Path = "/api/test";
            context1.Request.Body = new MemoryStream(bomPrefixedBytes);
            context1.Request.Headers[WorkerAuthenticationHandler.KeyIdHeader] = keyId;
            context1.Request.Headers[WorkerAuthenticationHandler.TimestampHeader] = timestamp;
            context1.Request.Headers[WorkerAuthenticationHandler.NonceHeader] = nonce;
            context1.Request.Headers[WorkerAuthenticationHandler.SignatureHeader] = forgedBomSignature;

            var result1 = await CreateHandler(context1).AuthenticateAsync();
            Assert.False(result1.Succeeded);

            var nonce2 = Guid.NewGuid().ToString("N");
            var exactRawCanonical = CanonicalRequestHelper.BuildCanonicalString("POST", "/api/test", timestamp, nonce2, bomPrefixedBytes);
            var validRawSignature = CanonicalRequestHelper.ComputeHmacSha256(secret, exactRawCanonical);

            var context2 = new DefaultHttpContext();
            context2.Request.Method = "POST";
            context2.Request.Path = "/api/test";
            context2.Request.Body = new MemoryStream(bomPrefixedBytes);
            context2.Request.Headers[WorkerAuthenticationHandler.KeyIdHeader] = keyId;
            context2.Request.Headers[WorkerAuthenticationHandler.TimestampHeader] = timestamp;
            context2.Request.Headers[WorkerAuthenticationHandler.NonceHeader] = nonce2;
            context2.Request.Headers[WorkerAuthenticationHandler.SignatureHeader] = validRawSignature;

            var result2 = await CreateHandler(context2).AuthenticateAsync();
            Assert.True(result2.Succeeded);
        }

        private sealed class NonLengthReportingStream : Stream
        {
            private readonly MemoryStream _inner;
            public NonLengthReportingStream(byte[] data) => _inner = new MemoryStream(data);
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _inner.ReadAsync(buffer, cancellationToken);
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => _inner.ReadAsync(buffer, offset, count, cancellationToken);
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        private WorkerAuthenticationHandler CreateHandler(HttpContext context)
        {
            var handler = new WorkerAuthenticationHandler(
                _optionsMock.Object,
                _loggerFactoryMock.Object,
                _encoderMock.Object,
                _keyResolverMock.Object,
                _nonceCache);

            handler.InitializeAsync(new AuthenticationScheme("WorkerAuth", "WorkerAuth", typeof(WorkerAuthenticationHandler)), context).Wait();
            return handler;
        }
    }
}
