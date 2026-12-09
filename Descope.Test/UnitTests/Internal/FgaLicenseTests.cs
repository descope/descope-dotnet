using System.Net;
using System.Text;
using Descope.Internal;
using Microsoft.Kiota.Abstractions;
using Xunit;

namespace Descope.Test.UnitTests.Internal;

public class FgaLicenseTests
{
    private const string BaseUrl = "https://api.descope.com";
    private const string TestProjectId = "test-project-id";
    private const string TestManagementKey = "test-management-key";
    private const string FgaLicenseHeader = "x-descope-fga-license";

    [Fact]
    public async Task GetAsync_ParsesFgaLicenseTypeFromLicenseEndpoint()
    {
        var handler = new StubHandler(HttpStatusCode.OK, "{\"rateLimitTier\":\"t1\",\"fgaLicenseType\":\"enterprise\"}");
        var license = NewLicense(handler);

        var result = await license.GetAsync();

        Assert.Equal("enterprise", result);
        Assert.Equal(HttpMethod.Get, handler.LastRequest!.Method);
        Assert.Equal($"{BaseUrl}/v1/mgmt/license", handler.LastRequest.RequestUri!.ToString());
        Assert.Equal($"Bearer {TestProjectId}:{TestManagementKey}", handler.LastRequest.Headers.Authorization!.ToString());
    }

    [Fact]
    public async Task GetAsync_FetchesOnlyOnce()
    {
        var handler = new StubHandler(HttpStatusCode.OK, "{\"fgaLicenseType\":\"enterprise\"}");
        var license = NewLicense(handler);

        await license.GetAsync();
        await license.GetAsync();

        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "{}")]
    [InlineData(HttpStatusCode.OK, "not json")]
    [InlineData(HttpStatusCode.OK, "{\"rateLimitTier\":\"t1\"}")]
    public async Task GetAsync_FailureOrMissingValue_ReturnsNull(HttpStatusCode status, string body)
    {
        var license = NewLicense(new StubHandler(status, body));

        Assert.Null(await license.GetAsync());
    }

    [Fact]
    public async Task GetAsync_TransportException_ReturnsNull()
    {
        var license = NewLicense(new StubHandler(throwOnSend: true));

        Assert.Null(await license.GetAsync());
    }

    [Theory]
    [InlineData("/v1/mgmt/fga/check")]
    [InlineData("/v1/mgmt/authz/schema/delete")]
    [InlineData("/v1/mgmt/authz/re/save")]
    public async Task AuthenticateRequestAsync_FgaOrAuthzPath_AddsLicenseHeader(string path)
    {
        var provider = NewProvider(new StubHandler(HttpStatusCode.OK, "{\"fgaLicenseType\":\"enterprise\"}"));
        var request = NewRequest(path);

        await provider.AuthenticateRequestAsync(request);

        Assert.Equal("enterprise", string.Join(",", request.Headers[FgaLicenseHeader]));
    }

    [Fact]
    public async Task AuthenticateRequestAsync_OtherPath_NoHeaderAndNoFetch()
    {
        var handler = new StubHandler(HttpStatusCode.OK, "{\"fgaLicenseType\":\"enterprise\"}");
        var provider = NewProvider(handler);
        var request = NewRequest("/v1/mgmt/user/create");

        await provider.AuthenticateRequestAsync(request);

        Assert.False(request.Headers.ContainsKey(FgaLicenseHeader));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task AuthenticateRequestAsync_EmptyLicense_NoHeader()
    {
        var provider = NewProvider(new StubHandler(HttpStatusCode.OK, "{\"fgaLicenseType\":\"\"}"));
        var request = NewRequest("/v1/mgmt/fga/check");

        await provider.AuthenticateRequestAsync(request);

        Assert.False(request.Headers.ContainsKey(FgaLicenseHeader));
    }

    [Fact]
    public async Task AuthenticateRequestAsync_LicenseFetchFails_DoesNotThrowOrAddHeader()
    {
        var provider = NewProvider(new StubHandler(throwOnSend: true));
        var request = NewRequest("/v1/mgmt/fga/check");

        await provider.AuthenticateRequestAsync(request);

        Assert.False(request.Headers.ContainsKey(FgaLicenseHeader));
        Assert.True(request.Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task AuthenticateRequestAsync_WithoutManagementKey_NoFetch()
    {
        var handler = new StubHandler(HttpStatusCode.OK, "{\"fgaLicenseType\":\"enterprise\"}");
        var provider = new DescopeAuthenticationProvider(TestProjectId) { FgaLicense = NewLicense(handler) };
        var request = NewRequest("/v1/mgmt/fga/check");

        await provider.AuthenticateRequestAsync(request);

        Assert.False(request.Headers.ContainsKey(FgaLicenseHeader));
        Assert.Equal(0, handler.Calls);
    }

    private static FgaLicense NewLicense(StubHandler handler) =>
        new(new HttpClient(handler), BaseUrl, TestProjectId, TestManagementKey);

    private static DescopeAuthenticationProvider NewProvider(StubHandler handler) =>
        new(TestProjectId, TestManagementKey) { FgaLicense = NewLicense(handler) };

    private static RequestInformation NewRequest(string path) =>
        new() { HttpMethod = Method.POST, UrlTemplate = BaseUrl + path };

    private class StubHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        private readonly string _body;
        private readonly bool _throwOnSend;

        public StubHandler(HttpStatusCode status = HttpStatusCode.OK, string body = "{}", bool throwOnSend = false)
        {
            _status = status;
            _body = body;
            _throwOnSend = throwOnSend;
        }

        public int Calls { get; private set; }
        public HttpRequestMessage? LastRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            LastRequest = request;
            if (_throwOnSend)
            {
                throw new HttpRequestException("connection refused");
            }
            return Task.FromResult(new HttpResponseMessage(_status)
            {
                Content = new StringContent(_body, Encoding.UTF8, "application/json")
            });
        }
    }
}
