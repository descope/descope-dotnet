using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Descope.Internal;

/// <summary>
/// Fetches the company's licenses from <c>GET /v1/mgmt/license</c> once, while the client is created.
/// Any failure is logged and the client continues without the license headers.
/// </summary>
internal static class LicenseHandshake
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    public static void Run(HttpClient httpClient, DescopeClientOptions options, DescopeAuthenticationProvider provider, ILogger? logger = null, TimeSpan? timeout = null)
    {
        if (string.IsNullOrWhiteSpace(options.ManagementKey))
        {
            return;
        }

        try
        {
            // Task.Run keeps the blocking wait from deadlocking on a caller's synchronization context
            Task.Run(() => FetchAsync(httpClient, options, provider, timeout ?? DefaultTimeout)).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            logger?.LogInformation(ex, "License handshake failed, continuing without header");
        }
    }

    private static async Task FetchAsync(HttpClient httpClient, DescopeClientOptions options, DescopeAuthenticationProvider provider, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, options.BaseUrl!.TrimEnd('/') + "/v1/mgmt/license");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", $"{options.ProjectId}:{options.ManagementKey}");
        using var response = await httpClient.SendAsync(request, cts.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
        provider.RateLimitTier = GetString(doc.RootElement, "rateLimitTier");
        provider.FgaLicenseType = GetString(doc.RootElement, "fgaLicenseType");
    }

    private static string? GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
