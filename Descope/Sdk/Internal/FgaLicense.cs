using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Descope.Internal;

/// <summary>
/// Lazily fetches the project's FGA license type from <c>GET /v1/mgmt/license</c>, once.
/// Any failure yields null so requests proceed without the license header.
/// </summary>
internal class FgaLicense
{
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(5);

    private readonly HttpClient _httpClient;
    private readonly string _licenseUrl;
    private readonly string _bearer;
    private readonly ILogger? _logger;
    private readonly Lazy<Task<string?>> _licenseType;

    public FgaLicense(HttpClient httpClient, string baseUrl, string projectId, string managementKey, ILogger? logger = null)
    {
        _httpClient = httpClient;
        _licenseUrl = baseUrl.TrimEnd('/') + "/v1/mgmt/license";
        _bearer = $"{projectId}:{managementKey}";
        _logger = logger;
        _licenseType = new Lazy<Task<string?>>(FetchAsync);
    }

    public Task<string?> GetAsync() => _licenseType.Value;

    private async Task<string?> FetchAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(FetchTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, _licenseUrl);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _bearer);
            using var response = await _httpClient.SendAsync(request, cts.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _logger?.LogWarning("Failed to fetch license, status {StatusCode}", (int)response.StatusCode);
                return null;
            }
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("fgaLicenseType", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to fetch license");
            return null;
        }
    }
}
