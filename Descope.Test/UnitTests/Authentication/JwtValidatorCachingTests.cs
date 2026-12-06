using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Descope.Test.Helpers;
using Moq;
using Moq.Protected;
using System.Net;
using System.Security.Cryptography;
using Xunit;

namespace Descope.Test.UnitTests.Authentication;

/// <summary>
/// Tests for JwtValidator JWKS caching behavior, key rotation, and TTL-based refresh.
/// These tests verify fixes for the security vulnerabilities:
/// - CRITICAL: Keys fetched once and never refreshed
/// - HIGH: No concurrent fetch deduplication
/// - HIGH: Unbounded key accumulation
/// </summary>
public class JwtValidatorCachingTests
{
    private const string TestJwt = "eyJhbGciOiJSUzI1NiIsImtpZCI6InRlc3Qta2V5IiwidHlwIjoiSldUIn0.eyJpc3MiOiJ0ZXN0IiwiZXhwIjoyMTQ3NDgzNjQ3fQ.test";

    private static Mock<HttpMessageHandler> CreateMockHttpHandler(
        Func<HttpRequestMessage, int, HttpResponseMessage> responseFactory)
    {
        var requestCount = 0;
        var mockHandler = new Mock<HttpMessageHandler>();

        mockHandler
            .Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>()
            )
            .ReturnsAsync((HttpRequestMessage request, CancellationToken ct) =>
            {
                return responseFactory(request, Interlocked.Increment(ref requestCount));
            });

        return mockHandler;
    }

    private static HttpResponseMessage CreateJwksResponse(string keyId = "test-key")
    {
        var keysResponse = new
        {
            keys = new[]
            {
                new
                {
                    alg = "RS256",
                    e = "AQAB",
                    kid = keyId,
                    kty = "RSA",
                    n = "xGOr-H7A-PWc8GG8-lJg_7Jc9J8sB1pP8tTlv3PcQzD9Kc4z_1S_h9LHPh-6fYtZ7X8_1TZY8VkBL1Rh-4tD_Y9J1tK5_5FZz4E0O8Y4y9t3y0_5sZ4E8z3t_4K9y1t5z4K1y3t8z2E4y9t5z4E1y3t8z2K4y9t5z4K1y3t8z2E4y9t5z4E1y3t8z2K4y9t",
                    use = "sig"
                }
            }
        };

        var json = System.Text.Json.JsonSerializer.Serialize(keysResponse);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
        };
    }

    [Fact]
    public async Task ValidateSession_CalledWithinTtl_ShouldNotRefetchKeys()
    {
        // Arrange
        var requestCount = 0;
        var mockHandler = CreateMockHttpHandler((request, count) =>
        {
            requestCount = count;
            return CreateJwksResponse();
        });

        var httpClient = new HttpClient(mockHandler.Object);
        var client = TestDescopeClientFactory.CreateWithHttpClient(httpClient);

        // Act
        // First call - should fetch keys
        try { await client.Auth.ValidateSessionAsync(TestJwt); } catch (DescopeException) { }
        var firstRequestCount = requestCount;

        // Second call within TTL (< 5 minutes) - should NOT fetch keys
        try { await client.Auth.ValidateSessionAsync(TestJwt); } catch (DescopeException) { }
        var secondRequestCount = requestCount;

        // Third call within TTL - should still NOT fetch keys
        try { await client.Auth.ValidateSessionAsync(TestJwt); } catch (DescopeException) { }
        var thirdRequestCount = requestCount;

        // Assert
        Assert.Equal(1, firstRequestCount);
        Assert.Equal(1, secondRequestCount); // No additional fetch
        Assert.Equal(1, thirdRequestCount); // Still no additional fetch
    }

    [Fact]
    public async Task ValidateSession_CalledConcurrently_ShouldFetchKeysOnlyOnce()
    {
        // This test verifies that the semaphore-based deduplication works correctly.
        // Multiple concurrent calls should only result in a single JWKS fetch.

        // Arrange
        var requestCount = 0;
        var fetchStartedCount = 0;

        var mockHandler = CreateMockHttpHandler((request, count) =>
        {
            Interlocked.Increment(ref fetchStartedCount);
            Interlocked.Exchange(ref requestCount, count);
            return CreateJwksResponse();
        });

        var httpClient = new HttpClient(mockHandler.Object);
        var client = TestDescopeClientFactory.CreateWithHttpClient(httpClient);

        // Act - Launch 10 concurrent validation requests
        const int concurrentCalls = 10;
        var tasks = Enumerable.Range(0, concurrentCalls).Select(async _ =>
        {
            try
            {
                await client.Auth.ValidateSessionAsync(TestJwt);
            }
            catch (DescopeException)
            {
                // Expected - invalid JWT signature
            }
        }).ToArray();

        await Task.WhenAll(tasks);

        // Assert
        // Despite 10 concurrent calls, only 1 should have fetched keys
        Assert.Equal(1, requestCount);

        // Verify that concurrent access didn't cause multiple fetch attempts
        Assert.True(fetchStartedCount <= 2,
            $"Expected at most 2 fetch attempts (due to double-check), but got {fetchStartedCount}");
    }

    [Fact]
    public async Task ValidateToken_TtlExpired_ShouldRefetchKeys()
    {
        // Arrange
        var requestCount = 0;
        var mockHandler = CreateMockHttpHandler((request, count) =>
        {
            requestCount = count;
            return CreateJwksResponse(); // always returns "test-key", matching TestJwt
        });

        var fakeNow = DateTimeOffset.UtcNow;
        var validator = new JwtValidator(
            "test_project_id",
            "https://api.descope.com",
            new HttpClient(mockHandler.Object),
            timeProvider: () => fakeNow);

        // Act: first validation — fetches keys
        try { await validator.ValidateToken(TestJwt); } catch (DescopeException) { }
        Assert.Equal(1, requestCount);

        // Within TTL — no re-fetch
        try { await validator.ValidateToken(TestJwt); } catch (DescopeException) { }
        Assert.Equal(1, requestCount);

        // Advance time past the 5-minute TTL
        fakeNow = fakeNow.AddMinutes(5).AddSeconds(1);

        // After TTL expiry — should re-fetch
        try { await validator.ValidateToken(TestJwt); } catch (DescopeException) { }
        Assert.Equal(2, requestCount);

        // Next call within new TTL window — no further re-fetch
        try { await validator.ValidateToken(TestJwt); } catch (DescopeException) { }
        Assert.Equal(2, requestCount);
    }

    [Fact]
    public async Task ValidateToken_CustomKeyRefreshInterval_ShouldRespectConfiguredTtl()
    {
        // Arrange
        var requestCount = 0;
        var mockHandler = CreateMockHttpHandler((request, count) =>
        {
            requestCount = count;
            return CreateJwksResponse(); // always returns "test-key", matching TestJwt
        });

        var fakeNow = DateTimeOffset.UtcNow;
        var validator = new JwtValidator(
            "test_project_id",
            "https://api.descope.com",
            new HttpClient(mockHandler.Object),
            keyRefreshInterval: TimeSpan.FromMinutes(30),
            timeProvider: () => fakeNow);

        // Act: first validation — fetches keys
        try { await validator.ValidateToken(TestJwt); } catch (DescopeException) { }
        Assert.Equal(1, requestCount);

        // Past the default 5-minute TTL but within the configured 30-minute TTL — no re-fetch
        fakeNow = fakeNow.AddMinutes(10);
        try { await validator.ValidateToken(TestJwt); } catch (DescopeException) { }
        Assert.Equal(1, requestCount);

        // Past the configured 30-minute TTL — should re-fetch
        fakeNow = fakeNow.AddMinutes(21);
        try { await validator.ValidateToken(TestJwt); } catch (DescopeException) { }
        Assert.Equal(2, requestCount);
    }

    [Fact]
    public async Task ValidateSession_ConcurrentCallsDuringKeyRotation_ShouldBeThreadSafe()
    {
        // This test verifies that concurrent calls during key refresh don't cause
        // race conditions, especially when keys are being cleared and repopulated.

        // Arrange
        var requestCount = 0;
        var mockHandler = CreateMockHttpHandler((request, count) =>
        {
            Interlocked.Exchange(ref requestCount, count);
            return CreateJwksResponse();
        });

        var httpClient = new HttpClient(mockHandler.Object);
        var client = TestDescopeClientFactory.CreateWithHttpClient(httpClient);

        // Act - Launch many concurrent requests
        const int concurrentCalls = 50;
        var tasks = Enumerable.Range(0, concurrentCalls).Select(async _ =>
        {
            try
            {
                await client.Auth.ValidateSessionAsync(TestJwt);
            }
            catch (DescopeException)
            {
                // Expected - invalid JWT
            }
        }).ToArray();

        // Assert - Should complete without race conditions or exceptions
        var exception = await Record.ExceptionAsync(async () => await Task.WhenAll(tasks));
        Assert.Null(exception);

        // Should have fetched keys only once despite concurrent access
        Assert.Equal(1, requestCount);
    }

    [Fact]
    public async Task ValidateSession_MultipleKeysInResponse_ShouldCacheAllKeys()
    {
        // This test verifies that when JWKS endpoint returns multiple keys,
        // all of them are cached and don't trigger cache-miss re-fetches.

        // Arrange
        var requestCount = 0;
        var mockHandler = CreateMockHttpHandler((request, count) =>
        {
            requestCount = count;
            var keysResponse = new
            {
                keys = new[]
                {
                    new
                    {
                        alg = "RS256",
                        e = "AQAB",
                        kid = "key-1",
                        kty = "RSA",
                        n = "xGOr-H7A-PWc8GG8-lJg_7Jc9J8sB1pP8tTlv3PcQzD9Kc4z_1S_h9LHPh-6fYtZ7X8_1TZY8VkBL1Rh-4tD_Y9J1tK5_5FZz4E0O8Y4y9t3y0_5sZ4E8z3t_4K9y1t5z4K1y3t8z2E4y9t5z4E1y3t8z2K4y9t5z4K1y3t8z2E4y9t5z4E1y3t8z2K4y9t",
                        use = "sig"
                    },
                    new
                    {
                        alg = "RS256",
                        e = "AQAB",
                        kid = "key-2",
                        kty = "RSA",
                        n = "xGOr-H7A-PWc8GG8-lJg_7Jc9J8sB1pP8tTlv3PcQzD9Kc4z_1S_h9LHPh-6fYtZ7X8_1TZY8VkBL1Rh-4tD_Y9J1tK5_5FZz4E0O8Y4y9t3y0_5sZ4E8z3t_4K9y1t5z4K1y3t8z2E4y9t5z4E1y3t8z2K4y9t5z4K1y3t8z2E4y9t5z4E1y3t8z2K4y9t",
                        use = "sig"
                    },
                    new
                    {
                        alg = "RS256",
                        e = "AQAB",
                        kid = "key-3",
                        kty = "RSA",
                        n = "xGOr-H7A-PWc8GG8-lJg_7Jc9J8sB1pP8tTlv3PcQzD9Kc4z_1S_h9LHPh-6fYtZ7X8_1TZY8VkBL1Rh-4tD_Y9J1tK5_5FZz4E0O8Y4y9t3y0_5sZ4E8z3t_4K9y1t5z4K1y3t8z2E4y9t5z4E1y3t8z2K4y9t5z4K1y3t8z2E4y9t5z4E1y3t8z2K4y9t",
                        use = "sig"
                    }
                }
            };

            var json = System.Text.Json.JsonSerializer.Serialize(keysResponse);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            };
        });

        var httpClient = new HttpClient(mockHandler.Object);
        var client = TestDescopeClientFactory.CreateWithHttpClient(httpClient);

        // JWTs with kid matching each key in the response
        var jwtKey1 = "eyJhbGciOiJSUzI1NiIsImtpZCI6ImtleS0xIiwidHlwIjoiSldUIn0.eyJpc3MiOiJ0ZXN0IiwiZXhwIjoyMTQ3NDgzNjQ3fQ.sig";
        var jwtKey2 = "eyJhbGciOiJSUzI1NiIsImtpZCI6ImtleS0yIiwidHlwIjoiSldUIn0.eyJpc3MiOiJ0ZXN0IiwiZXhwIjoyMTQ3NDgzNjQ3fQ.sig";
        var jwtKey3 = "eyJhbGciOiJSUzI1NiIsImtpZCI6ImtleS0zIiwidHlwIjoiSldUIn0.eyJpc3MiOiJ0ZXN0IiwiZXhwIjoyMTQ3NDgzNjQ3fQ.sig";

        // Act — first call fetches all 3 keys
        try { await client.Auth.ValidateSessionAsync(jwtKey1); } catch (DescopeException) { }
        Assert.Equal(1, requestCount);

        // Subsequent calls with different kids should NOT trigger re-fetches
        // because all keys were cached from the single JWKS response
        try { await client.Auth.ValidateSessionAsync(jwtKey2); } catch (DescopeException) { }
        Assert.Equal(1, requestCount);

        try { await client.Auth.ValidateSessionAsync(jwtKey3); } catch (DescopeException) { }
        Assert.Equal(1, requestCount);
    }

    [Fact]
    public async Task ValidateSession_EmptyKeysResponse_ShouldNotCrash()
    {
        // Arrange
        var mockHandler = CreateMockHttpHandler((request, count) =>
        {
            var keysResponse = new
            {
                keys = Array.Empty<object>()
            };

            var json = System.Text.Json.JsonSerializer.Serialize(keysResponse);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            };
        });

        var httpClient = new HttpClient(mockHandler.Object);
        var client = TestDescopeClientFactory.CreateWithHttpClient(httpClient);

        // Act & Assert - Should throw DescopeException (no keys to validate with)
        // but should NOT crash or throw unexpected exceptions
        await Assert.ThrowsAsync<DescopeException>(async () =>
        {
            await client.Auth.ValidateSessionAsync(TestJwt);
        });
    }

    [Fact]
    public async Task ValidateSession_HttpError_ShouldPropagateException()
    {
        // Arrange
        var mockHandler = CreateMockHttpHandler((request, count) =>
        {
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("Service Unavailable", System.Text.Encoding.UTF8, "text/plain")
            };
        });

        var httpClient = new HttpClient(mockHandler.Object);
        var client = TestDescopeClientFactory.CreateWithHttpClient(httpClient);

        // Act & Assert - FetchKeyIfNeeded throws HttpRequestException before try/catch in ValidateToken
        var exception = await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            await client.Auth.ValidateSessionAsync(TestJwt);
        });

        Assert.NotNull(exception);
    }

    private sealed class TestSigner
    {
        private readonly RSA _rsa = RSA.Create(2048);

        public TestSigner(string kid) => Kid = kid;

        public string Kid { get; }

        public string JwksJson()
        {
            var p = _rsa.ExportParameters(false);
            return System.Text.Json.JsonSerializer.Serialize(new
            {
                keys = new[]
                {
                    new { alg = "RS256", e = Base64UrlEncoder.Encode(p.Exponent), kid = Kid, kty = "RSA", n = Base64UrlEncoder.Encode(p.Modulus), use = "sig" }
                }
            });
        }

        public System.Text.Json.JsonElement Jwk() =>
            System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(JwksJson()).GetProperty("keys")[0];

        public string Sign(string algorithm = SecurityAlgorithms.RsaSha256) => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new SigningCredentials(new RsaSecurityKey(_rsa) { KeyId = Kid }, algorithm)
        });

        // HS256 keyed with the bytes of this signer's RSA public key (algorithm confusion)
        public string SignHs256WithPublicKey() => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(_rsa.ExportSubjectPublicKeyInfo()) { KeyId = Kid }, SecurityAlgorithms.HmacSha256)
        });
    }

    private sealed class CapturingLogger : ILogger
    {
        public ConcurrentQueue<(LogLevel Level, Exception? Error, string Message)> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue((logLevel, exception, formatter(state, exception)));
    }

    /// <summary>A validator wired to a stubbed keys endpoint and a controllable clock.</summary>
    private sealed class Harness
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public int Fetches;
        public HttpStatusCode Status = HttpStatusCode.OK;
        public string Body = "";
        public ManualResetEventSlim? Gate;
        public ConcurrentQueue<string> Paths { get; } = new();
        // Response for the v3 route, when it should differ from the v2 one
        public Func<HttpResponseMessage>? V3;
        public JwtValidator Validator { get; }

        public Harness(TestSigner served, ILogger? logger = null)
        {
            Body = served.JwksJson();
            var handler = CreateMockHttpHandler((request, _) =>
            {
                var path = request.RequestUri!.AbsolutePath;
                Paths.Enqueue(path);
                var isV3 = path.StartsWith("/v3/keys/");
                // Fetches counts key fetches: each starts on v3, and a v2 fallback is part of it
                if (isV3)
                {
                    Interlocked.Increment(ref Fetches);
                }
                Gate?.Wait();
                return isV3 && V3 != null ? V3() : new HttpResponseMessage(Status) { Content = new StringContent(Body) };
            });
            Validator = new JwtValidator("test_project_id", "https://api.descope.com", new HttpClient(handler.Object), timeProvider: () => Now, logger: logger);
        }
    }

    [Fact]
    public async Task ValidateToken_UnknownKid_FetchesAtMostOncePerCooldown()
    {
        var known = new TestSigner("known");
        var unknown = new TestSigner("unknown").Sign();
        var h = new Harness(known);

        await h.Validator.ValidateToken(known.Sign());
        Assert.Equal(1, h.Fetches);

        // Within the cooldown of the initial fetch: rejected without a network call
        await Assert.ThrowsAsync<DescopeException>(() => h.Validator.ValidateToken(unknown));
        Assert.Equal(1, h.Fetches);

        h.Now = h.Now.AddSeconds(31);
        await Assert.ThrowsAsync<DescopeException>(() => h.Validator.ValidateToken(unknown));
        Assert.Equal(2, h.Fetches);

        await Assert.ThrowsAsync<DescopeException>(() => h.Validator.ValidateToken(unknown));
        Assert.Equal(2, h.Fetches);

        h.Now = h.Now.AddSeconds(31);
        await Assert.ThrowsAsync<DescopeException>(() => h.Validator.ValidateToken(unknown));
        Assert.Equal(3, h.Fetches);
    }

    [Fact]
    public async Task ValidateToken_KeyRotation_AcceptsNewKeyAfterCooldown()
    {
        var v1 = new TestSigner("key-v1");
        var v2 = new TestSigner("key-v2");
        var h = new Harness(v1);

        await h.Validator.ValidateToken(v1.Sign());
        h.Body = v2.JwksJson();
        h.Now = h.Now.AddSeconds(31);

        // Unknown kid triggers a re-fetch inside the TTL, and validation is retried
        await h.Validator.ValidateToken(v2.Sign());
        Assert.Equal(2, h.Fetches);

        await h.Validator.ValidateToken(v2.Sign());
        Assert.Equal(2, h.Fetches);
    }

    [Fact]
    public async Task ValidateToken_TtlExpired_ReplacesCachedKeys()
    {
        var removed = new TestSigner("removed");
        var current = new TestSigner("current");
        var h = new Harness(removed);

        await h.Validator.ValidateToken(removed.Sign());
        h.Body = current.JwksJson();

        // Within the TTL the cached key is still trusted
        h.Now = h.Now.AddMinutes(1);
        await h.Validator.ValidateToken(removed.Sign());
        Assert.Equal(1, h.Fetches);

        // After the TTL the set is replaced, not merged
        h.Now = h.Now.AddMinutes(5);
        await Assert.ThrowsAsync<DescopeException>(() => h.Validator.ValidateToken(removed.Sign()));
        await h.Validator.ValidateToken(current.Sign());
        Assert.Equal(2, h.Fetches);
    }

    [Fact]
    public async Task ValidateToken_FailedRefresh_KeepsCachedKeysAndLimitsRetries()
    {
        var signer = new TestSigner("key");
        var h = new Harness(signer);

        await h.Validator.ValidateToken(signer.Sign());
        h.Status = HttpStatusCode.ServiceUnavailable;
        h.Now = h.Now.AddMinutes(6);

        // Refresh fails, the last good keys keep working
        await h.Validator.ValidateToken(signer.Sign());
        Assert.Equal(2, h.Fetches);

        // Retry is limited by the cooldown even though the keys are still past the TTL
        await h.Validator.ValidateToken(signer.Sign());
        Assert.Equal(2, h.Fetches);

        h.Now = h.Now.AddSeconds(31);
        h.Status = HttpStatusCode.OK;
        await h.Validator.ValidateToken(signer.Sign());
        Assert.Equal(3, h.Fetches);

        // Success restores the TTL window
        await h.Validator.ValidateToken(signer.Sign());
        Assert.Equal(3, h.Fetches);
    }

    [Fact]
    public async Task ValidateToken_EndpointDown_StopsUsingCachedKeysAfterOneHour()
    {
        var signer = new TestSigner("key");
        var h = new Harness(signer);

        await h.Validator.ValidateToken(signer.Sign());
        var lastSuccess = h.Now;
        h.Status = HttpStatusCode.ServiceUnavailable;

        // Cached key keeps validating while refreshes fail, up to the 1 hour bound
        h.Now = lastSuccess.AddMinutes(59).AddSeconds(59);
        await h.Validator.ValidateToken(signer.Sign());

        // Past the bound the cached set is not used: rejected while the failed-refresh
        // throttle skips the fetch, and the fetch error surfaces once it retries
        h.Now = lastSuccess.AddHours(1);
        await Assert.ThrowsAsync<DescopeException>(() => h.Validator.ValidateToken(signer.Sign()));
        Assert.Equal(2, h.Fetches);
        h.Now = h.Now.AddSeconds(31);
        await Assert.ThrowsAsync<HttpRequestException>(() => h.Validator.ValidateToken(signer.Sign()));
        Assert.Equal(3, h.Fetches);

        // Recovery restores validation
        h.Status = HttpStatusCode.OK;
        h.Now = h.Now.AddSeconds(31);
        await h.Validator.ValidateToken(signer.Sign());
    }

    [Fact]
    public async Task ValidateToken_CacheDurationAboveOneHour_RefreshesAfterOneHour()
    {
        var signer = new TestSigner("key");
        var fetches = 0;
        var now = DateTimeOffset.UtcNow;
        var handler = CreateMockHttpHandler((_, _) =>
        {
            Interlocked.Increment(ref fetches);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(signer.JwksJson()) };
        });
        var validator = new JwtValidator("test_project_id", "https://api.descope.com", new HttpClient(handler.Object), TimeSpan.FromHours(2), () => now);

        await validator.ValidateToken(signer.Sign());
        now = now.AddHours(1);
        await validator.ValidateToken(signer.Sign());
        Assert.Equal(2, fetches);
    }

    [Fact]
    public async Task ValidateToken_FailedFetch_DoesNotDelayUnknownKid()
    {
        var v1 = new TestSigner("key-v1");
        var v2 = new TestSigner("key-v2");
        var h = new Harness(v1) { Status = HttpStatusCode.ServiceUnavailable };

        // First fetch fails; the next lookup retries right away and succeeds
        await Assert.ThrowsAsync<HttpRequestException>(() => h.Validator.ValidateToken(v1.Sign()));
        h.Status = HttpStatusCode.OK;
        await h.Validator.ValidateToken(v1.Sign());
        Assert.Equal(2, h.Fetches);

        // Refresh past the TTL fails; a newly rotated kid is still fetched without waiting
        h.Now = h.Now.AddMinutes(6);
        h.Status = HttpStatusCode.ServiceUnavailable;
        await h.Validator.ValidateToken(v1.Sign());
        Assert.Equal(3, h.Fetches);
        h.Status = HttpStatusCode.OK;
        h.Body = v2.JwksJson();
        await h.Validator.ValidateToken(v2.Sign());
        Assert.Equal(4, h.Fetches);
    }

    [Theory]
    [InlineData("{\"keys\":[]}")]
    [InlineData("{}")]
    [InlineData("{\"keys\":[{\"kid\":\"okp-key\",\"kty\":\"OKP\",\"crv\":\"Ed25519\",\"x\":\"AAAA\"}]}")]
    public async Task ValidateToken_RefreshWithoutKeys_KeepsCachedKeysAndLimitsRetries(string body)
    {
        var signer = new TestSigner("key");
        var h = new Harness(signer);

        await h.Validator.ValidateToken(signer.Sign());
        h.Body = body;
        h.Now = h.Now.AddMinutes(6);

        // A response without keys is a failed fetch: the last good set keeps validating
        await h.Validator.ValidateToken(signer.Sign());
        Assert.Equal(2, h.Fetches);

        // and it is throttled like any other failed refresh
        await h.Validator.ValidateToken(signer.Sign());
        Assert.Equal(2, h.Fetches);

        h.Now = h.Now.AddSeconds(31);
        h.Body = signer.JwksJson();
        await h.Validator.ValidateToken(signer.Sign());
        Assert.Equal(3, h.Fetches);
    }

    [Fact]
    public async Task ValidateToken_ConcurrentUnknownKids_ShareOneFetch()
    {
        var known = new TestSigner("known");
        var unknown = new TestSigner("unknown").Sign();
        var h = new Harness(known);

        await h.Validator.ValidateToken(known.Sign());
        h.Now = h.Now.AddSeconds(31);

        var tasks = Enumerable.Range(0, 20).Select(_ =>
            Task.Run(() => Assert.ThrowsAsync<DescopeException>(() => h.Validator.ValidateToken(unknown))));
        await Task.WhenAll(tasks);

        Assert.Equal(2, h.Fetches);
    }

    [Fact]
    public async Task ValidateToken_ConcurrentUnknownKids_ShareFailedFetch()
    {
        var known = new TestSigner("known");
        var unknown = new TestSigner("unknown").Sign();
        var h = new Harness(known);

        await h.Validator.ValidateToken(known.Sign());
        h.Now = h.Now.AddSeconds(31);
        h.Status = HttpStatusCode.ServiceUnavailable;
        h.Gate = new ManualResetEventSlim(false);
        const int callers = 5;
        using var started = new CountdownEvent(callers);

        var tasks = Enumerable.Range(0, callers).Select(_ =>
            Task.Factory.StartNew(
                () =>
                {
                    started.Signal();
                    return Assert.ThrowsAsync<DescopeException>(() => h.Validator.ValidateToken(unknown));
                },
                TaskCreationOptions.LongRunning).Unwrap()).ToArray();
        try
        {
            // Every caller has started; give them time to queue behind the in-flight fetch
            Assert.True(started.Wait(TimeSpan.FromSeconds(30)));
            await Task.Delay(300);
        }
        finally
        {
            h.Gate.Set();
        }
        await Task.WhenAll(tasks);

        // Callers that waited on the failed fetch use its outcome instead of fetching again
        Assert.Equal(2, h.Fetches);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "")]
    [InlineData(HttpStatusCode.OK, "{}")]
    public async Task ValidateToken_FailedFetch_LogsWarning(HttpStatusCode status, string body)
    {
        var signer = new TestSigner("key");
        var logger = new CapturingLogger();
        var h = new Harness(signer, logger);

        await h.Validator.ValidateToken(signer.Sign());
        Assert.Empty(logger.Entries);

        h.Status = status;
        h.Body = body;
        h.Now = h.Now.AddMinutes(6);
        await h.Validator.ValidateToken(signer.Sign());

        // "{}" is not a key set, so the fetch also falls back to v2 (logged at debug level)
        var entry = Assert.Single(logger.Entries, e => e.Level >= LogLevel.Information);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.NotNull(entry.Error);
    }

    private static object EcJwk(ECDsa ecdsa, string kid, string crv, string alg)
    {
        var p = ecdsa.ExportParameters(false);
        return new { alg, kid, kty = "EC", crv, x = Base64UrlEncoder.Encode(p.Q.X), y = Base64UrlEncoder.Encode(p.Q.Y), use = "sig" };
    }

    private static string SignEc(ECDsa ecdsa, string kid, string algorithm) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new SigningCredentials(new ECDsaSecurityKey(ecdsa) { KeyId = kid }, algorithm)
        });

    [Theory]
    [InlineData("P-256", SecurityAlgorithms.EcdsaSha256)]
    [InlineData("P-384", SecurityAlgorithms.EcdsaSha384)]
    public async Task ValidateToken_MixedRsaAndEcKeys_ValidatesRsaAndEcTokens(string curveName, string algorithm)
    {
        var rsaSigner = new TestSigner("rsa-key");
        var curve = curveName == "P-256" ? ECCurve.NamedCurves.nistP256 : ECCurve.NamedCurves.nistP384;
        using var ecdsa = ECDsa.Create(curve);
        var h = new Harness(rsaSigner);
        h.Body = System.Text.Json.JsonSerializer.Serialize(new { keys = new object[] { rsaSigner.Jwk(), EcJwk(ecdsa, "ec-key", curveName, algorithm) } });

        await h.Validator.ValidateToken(rsaSigner.Sign());
        await h.Validator.ValidateToken(SignEc(ecdsa, "ec-key", algorithm));
        Assert.Equal(1, h.Fetches);

        using var otherEcdsa = ECDsa.Create(curve);
        await Assert.ThrowsAsync<DescopeException>(() => h.Validator.ValidateToken(SignEc(otherEcdsa, "ec-key", algorithm)));
        await Assert.ThrowsAsync<DescopeException>(() => h.Validator.ValidateToken(new TestSigner("ec-key").Sign()));
    }

    [Fact]
    public async Task ValidateToken_UnusableKeys_AreSkippedAndRsaStillValidates()
    {
        var rsaSigner = new TestSigner("rsa-key");
        var logger = new CapturingLogger();
        var h = new Harness(rsaSigner, logger);
        h.Body = System.Text.Json.JsonSerializer.Serialize(new
        {
            keys = new object[]
            {
                new { kid = "okp-key", kty = "OKP", crv = "Ed25519", x = "AAAA" },
                new { kid = "bad-ec-key", kty = "EC", crv = "P-999", x = "AAAA", y = "AAAA" },
                new { kid = "bad-point-key", kty = "EC", crv = "P-256", x = "AAAA", y = "AAAA" },
                new { kid = "mldsa65-key", kty = "AKP", alg = "ML-DSA-65", pub = "AAAA" },
                new { kid = "bad-mldsa-key", kty = "AKP", alg = "ML-DSA-44", pub = "AAAA" },
                rsaSigner.Jwk()
            }
        });

        await h.Validator.ValidateToken(rsaSigner.Sign());
        var warnings = logger.Entries.Where(entry => entry.Level == LogLevel.Warning).ToList();
        Assert.Equal(5, warnings.Count);
        Assert.Contains(warnings, warning => warning.Message.Contains("okp-key"));
        Assert.Contains(warnings, warning => warning.Message.Contains("bad-ec-key"));
        Assert.Contains(warnings, warning => warning.Message.Contains("bad-point-key"));
        Assert.Contains(warnings, warning => warning.Message.Contains("mldsa65-key"));
        Assert.Contains(warnings, warning => warning.Message.Contains("bad-mldsa-key"));
        Assert.False(h.Validator.HoldsMLDsaKey);
    }

    private static string Jwks(params object[] keys) => System.Text.Json.JsonSerializer.Serialize(new { keys });

    [Fact]
    public async Task ValidateToken_MLDsa44Token_Verifies()
    {
        var rsaSigner = new TestSigner("rsa-key");
        var mldsa = new MLDsaTestSigner("mldsa-key");
        var h = new Harness(rsaSigner) { Body = Jwks(rsaSigner.Jwk(), mldsa.Jwk()) };

        var token = await h.Validator.ValidateToken(mldsa.Sign());
        Assert.Equal("user", token.Subject);
        await h.Validator.ValidateToken(rsaSigner.Sign());
        Assert.True(h.Validator.HoldsMLDsaKey);

        // Signed by another ML-DSA-44 key under the same kid
        await Assert.ThrowsAsync<DescopeException>(() => h.Validator.ValidateToken(new MLDsaTestSigner("mldsa-key").Sign()));
        // Tampered payload
        var parts = mldsa.Sign().Split('.');
        parts[1] = Base64UrlEncoder.Encode("{\"sub\":\"admin\",\"exp\":2147483647}");
        await Assert.ThrowsAsync<DescopeException>(() => h.Validator.ValidateToken(string.Join(".", parts)));
        Assert.Equal(1, h.Fetches);
    }

    [Fact]
    public async Task ValidateToken_AlgDifferentFromKeyAlg_IsRejected()
    {
        var rsaSigner = new TestSigner("rsa-key");
        var mldsa = new MLDsaTestSigner("mldsa-key");
        var h = new Harness(rsaSigner) { Body = Jwks(rsaSigner.Jwk(), mldsa.Jwk()) };
        await h.Validator.ValidateToken(rsaSigner.Sign());

        // RS256 token naming the ML-DSA key, and an ML-DSA token naming the RSA key
        await Assert.ThrowsAsync<DescopeException>(() => h.Validator.ValidateToken(new TestSigner("mldsa-key").Sign()));
        await Assert.ThrowsAsync<DescopeException>(() => h.Validator.ValidateToken(mldsa.Sign("rsa-key")));
        // HS256 keyed with the RSA public key bytes
        await Assert.ThrowsAsync<DescopeException>(() => h.Validator.ValidateToken(rsaSigner.SignHs256WithPublicKey()));
        // Unsigned token
        var unsigned = Base64UrlEncoder.Encode("{\"alg\":\"none\",\"kid\":\"rsa-key\",\"typ\":\"JWT\"}") + "." +
            Base64UrlEncoder.Encode("{\"sub\":\"user\",\"exp\":2147483647}") + ".";
        await Assert.ThrowsAsync<DescopeException>(() => h.Validator.ValidateToken(unsigned));
        Assert.Equal(1, h.Fetches);
    }

    [Theory]
    [InlineData(SecurityAlgorithms.RsaSha512)]
    [InlineData(SecurityAlgorithms.RsaSsaPssSha256)]
    public async Task ValidateToken_SameFamilyAlgDifferentFromKeyAlg_IsRejected(string tokenAlgorithm)
    {
        var rsaSigner = new TestSigner("rsa-key");
        var h = new Harness(rsaSigner);
        await h.Validator.ValidateToken(rsaSigner.Sign());

        await Assert.ThrowsAsync<DescopeException>(() => h.Validator.ValidateToken(rsaSigner.Sign(tokenAlgorithm)));
    }

    [Fact]
    public async Task ValidateToken_KeyWithoutAlg_IsNotUsed()
    {
        var rsaSigner = new TestSigner("rsa-key");
        var jwkWithoutAlg = rsaSigner.Jwk().EnumerateObject()
            .Where(property => property.Name != "alg")
            .ToDictionary(property => property.Name, property => property.Value.GetString());
        var h = new Harness(rsaSigner) { Body = Jwks(jwkWithoutAlg) };

        await Assert.ThrowsAsync<DescopeException>(() => h.Validator.ValidateToken(rsaSigner.Sign()));
    }

    [Fact]
    public async Task FetchKeys_V3NotFound_FallsBackToV2()
    {
        var signer = new TestSigner("key");
        var h = new Harness(signer) { V3 = () => new HttpResponseMessage(HttpStatusCode.NotFound) };

        await h.Validator.ValidateToken(signer.Sign());
        Assert.Equal(new[] { "/v3/keys/test_project_id", "/v2/keys/test_project_id" }, h.Paths);
    }

    [Fact]
    public async Task FetchKeys_V3NotFoundThroughSdkPipeline_FallsBackToV2()
    {
        var signer = new TestSigner("key");
        var paths = new ConcurrentQueue<string>();
        var handler = CreateMockHttpHandler((request, _) =>
        {
            paths.Enqueue(request.RequestUri!.AbsolutePath);
            return request.RequestUri.AbsolutePath.StartsWith("/v3/")
                ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{\"errorCode\":\"E000404\",\"errorDescription\":\"Not found\"}") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(signer.JwksJson()) };
        });
        var httpClient = new HttpClient(new DescopeErrorResponseHandler { InnerHandler = handler.Object });
        var validator = new JwtValidator("test_project_id", "https://api.descope.com", httpClient);

        await validator.ValidateToken(signer.Sign());
        Assert.Equal(new[] { "/v3/keys/test_project_id", "/v2/keys/test_project_id" }, paths);
    }

    [Theory]
    [InlineData("<html><body>Not here</body></html>")]
    [InlineData("{}")]
    [InlineData("{\"keys\":\"none\"}")]
    public async Task FetchKeys_V3ServesNoKeySet_FallsBackToV2(string body)
    {
        var signer = new TestSigner("key");
        var h = new Harness(signer) { V3 = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) } };

        await h.Validator.ValidateToken(signer.Sign());
        Assert.Equal(new[] { "/v3/keys/test_project_id", "/v2/keys/test_project_id" }, h.Paths);
        Assert.False(h.Validator.HoldsMLDsaKey);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "")]
    [InlineData(HttpStatusCode.OK, "{\"keys\":[]}")]
    public async Task FetchKeys_V3ErrorOrEmptyKeys_DoesNotFallBack(HttpStatusCode status, string body)
    {
        var signer = new TestSigner("key");
        var h = new Harness(signer);
        await h.Validator.ValidateToken(signer.Sign());

        h.V3 = () => new HttpResponseMessage(status) { Content = new StringContent(body) };
        h.Now = h.Now.AddMinutes(6);

        // The failed refresh keeps the cached keys and is not retried on v2
        await h.Validator.ValidateToken(signer.Sign());
        Assert.Equal(new[] { "/v3/keys/test_project_id", "/v3/keys/test_project_id" }, h.Paths);
    }

    [Fact]
    public async Task HoldsMLDsaKey_FollowsTheCachedKeySet()
    {
        var rsaSigner = new TestSigner("rsa-key");
        var mldsa = new MLDsaTestSigner("mldsa-key");
        var h = new Harness(rsaSigner);

        await h.Validator.ValidateToken(rsaSigner.Sign());
        Assert.False(h.Validator.HoldsMLDsaKey);

        h.Body = Jwks(rsaSigner.Jwk(), mldsa.Jwk());
        h.Now = h.Now.AddMinutes(6);
        await h.Validator.ValidateToken(rsaSigner.Sign());
        Assert.True(h.Validator.HoldsMLDsaKey);

        // A failed refresh keeps the cached set, and with it the ML-DSA key
        h.Status = HttpStatusCode.ServiceUnavailable;
        h.Now = h.Now.AddMinutes(6);
        await h.Validator.ValidateToken(rsaSigner.Sign());
        Assert.True(h.Validator.HoldsMLDsaKey);

        h.Status = HttpStatusCode.OK;
        h.Body = rsaSigner.JwksJson();
        h.Now = h.Now.AddMinutes(6);
        await h.Validator.ValidateToken(rsaSigner.Sign());
        Assert.False(h.Validator.HoldsMLDsaKey);
    }
}
