using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Descope.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Kiota.Abstractions;
using Xunit;

namespace Descope.Test.UnitTests.Internal;

public class LicenseHandshakeTests
{
    private const string BothLicenses = "{\"rateLimitTier\":\"tier4\",\"fgaLicenseType\":\"fga-enterprise\"}";
    private const string LicensePath = "/v1/mgmt/license";
    private const string LicenseHeader = "x-descope-license";
    private const string FgaLicenseHeader = "x-descope-fga-license";

    [Fact]
    public async Task AddDescopeClient_FetchesLicenseOnceOnInit_AndSendsHeaders()
    {
        var handler = new StubHandler(BothLicenses);
        var services = new ServiceCollection();
        services.AddDescopeClient(Options());
        services.AddHttpClient("DescopeClient").ConfigurePrimaryHttpMessageHandler(() => handler);

        var client = services.BuildServiceProvider().GetRequiredService<IDescopeClient>();

        // Fetched by construction alone, before any API call
        var handshake = Assert.Single(handler.Requests);
        Assert.Equal((HttpMethod.Get, LicensePath), (handshake.Method, handshake.RequestUri!.AbsolutePath));
        Assert.Equal("Bearer test_project_id:test_management_key", handshake.Headers.Authorization!.ToString());

        await client.Mgmt.V1.Tenant.All.GetAsync();
        await client.Mgmt.V1.Fga.Schema.GetAsync();
        await client.Auth.V1.Me.GetWithJwtAsync("refresh-jwt");

        var sent = handler.Requests.Skip(1).Select(r => (Header(r, LicenseHeader), Header(r, FgaLicenseHeader)));
        Assert.Equal(new[] { ("tier4", null), ("tier4", "fga-enterprise"), ((string?)null, (string?)null) }, sent);
    }

    // Create builds its own handlers, so only a real local server can observe its handshake
    [Fact]
    public async Task Create_FetchesLicenseOnInit()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var served = Task.Run(async () =>
        {
            using var connection = await listener.AcceptTcpClientAsync();
            using var stream = connection.GetStream();
            using var reader = new StreamReader(stream);
            var requestLine = await reader.ReadLineAsync();
            // Closing with unread headers could reset the connection before the client reads the response
            while (!string.IsNullOrEmpty(await reader.ReadLineAsync())) { }
            var response = $"HTTP/1.1 200 OK\r\nContent-Length: {BothLicenses.Length}\r\nConnection: close\r\n\r\n{BothLicenses}";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(response));
            return requestLine;
        });

        DescopeManagementClientFactory.Create(Options($"http://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}"));

        // Create returns only after the handshake, so the request was already served
        Assert.Same(served, await Task.WhenAny(served, Task.Delay(1000)));
        Assert.Equal($"GET {LicensePath} HTTP/1.1", await served);
        listener.Stop();
    }

    [Theory]
    [InlineData("/v1/mgmt/fga/check", "fga-enterprise")]
    [InlineData("/v1/mgmt/authz/schema/delete", "fga-enterprise")]
    [InlineData("/v1/mgmt/authz/re/save", "fga-enterprise")]
    [InlineData("/v1/mgmt/user/create", null)]
    public async Task Run_SendsFgaLicenseOnlyOnFgaAndAuthzPaths(string path, string? expectedFga)
    {
        var headers = await HandshakeThenRequest(new StubHandler(BothLicenses), path);

        Assert.Equal(("tier4", expectedFga), headers);
    }

    // Each license is independent: one being unset must not drop the other
    [Theory]
    [InlineData("{\"rateLimitTier\":\"tier4\"}", "tier4", null)]
    [InlineData("{\"rateLimitTier\":\"tier4\",\"fgaLicenseType\":\"\"}", "tier4", null)]
    [InlineData("{\"fgaLicenseType\":\"fga-enterprise\"}", null, "fga-enterprise")]
    [InlineData("{}", null, null)]
    [InlineData("not json", null, null)]
    public async Task Run_UnsetValue_OmitsItsHeader(string body, string? expectedTier, string? expectedFga)
    {
        var headers = await HandshakeThenRequest(new StubHandler(body), "/v1/mgmt/fga/check");

        Assert.Equal((expectedTier, expectedFga), headers);
    }

    [Fact]
    public async Task Run_ErrorStatus_ContinuesWithoutHeaders()
    {
        var headers = await HandshakeThenRequest(new StubHandler(BothLicenses, HttpStatusCode.InternalServerError), "/v1/mgmt/fga/check");

        Assert.Equal((null, null), headers);
    }

    [Fact]
    public async Task Run_TransportFailure_ContinuesWithoutHeaders()
    {
        var headers = await HandshakeThenRequest(new StubHandler(error: new HttpRequestException("connection refused")), "/v1/mgmt/fga/check");

        Assert.Equal((null, null), headers);
    }

    [Fact]
    public async Task Run_HungEndpoint_GivesUpAfterTimeout()
    {
        var headers = await HandshakeThenRequest(new StubHandler(hang: true), "/v1/mgmt/fga/check", TimeSpan.FromMilliseconds(50));

        Assert.Equal((null, null), headers);
    }

    [Fact]
    public void Run_WithoutManagementKey_DoesNotFetch()
    {
        var handler = new StubHandler(BothLicenses);
        var options = new DescopeClientOptions { ProjectId = "test_project_id", BaseUrl = "https://api.descope.com" };

        LicenseHandshake.Run(new HttpClient(handler), options, new DescopeAuthenticationProvider(options.ProjectId));

        Assert.Empty(handler.Requests);
    }

    private static async Task<(string?, string?)> HandshakeThenRequest(StubHandler handler, string path, TimeSpan? timeout = null)
    {
        var options = Options();
        var provider = new DescopeAuthenticationProvider(options.ProjectId, options.ManagementKey);
        LicenseHandshake.Run(new HttpClient(handler), options, provider, timeout: timeout);

        var request = new RequestInformation { HttpMethod = Method.POST, UrlTemplate = "{+baseurl}" + path };
        await provider.AuthenticateRequestAsync(request);
        return (Header(request, LicenseHeader), Header(request, FgaLicenseHeader));
    }

    private static DescopeClientOptions Options(string baseUrl = "https://api.descope.com") => new()
    {
        ProjectId = "test_project_id",
        ManagementKey = "test_management_key",
        BaseUrl = baseUrl
    };

    private static string? Header(HttpRequestMessage request, string name) =>
        request.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;

    private static string? Header(RequestInformation request, string name) =>
        request.Headers.TryGetValue(name, out var values) ? string.Join(",", values) : null;

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly string _body;
        private readonly HttpStatusCode _status;
        private readonly Exception? _error;
        private readonly bool _hang;

        public StubHandler(string body = "{}", HttpStatusCode status = HttpStatusCode.OK, Exception? error = null, bool hang = false)
        {
            _body = body;
            _status = status;
            _error = error;
            _hang = hang;
        }

        public ConcurrentQueue<HttpRequestMessage> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue(request);
            if (_hang)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            if (_error != null)
            {
                throw _error;
            }
            // Only the license endpoint returns the canned body, API calls get an empty object
            var body = request.RequestUri!.AbsolutePath == LicensePath ? _body : "{}";
            return new HttpResponseMessage(_status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}
