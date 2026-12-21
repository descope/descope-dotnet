using System.Text;
using Descope.Mgmt.Models.Managementv1;
using FluentAssertions;
using Microsoft.Kiota.Serialization.Json;
using Xunit;

namespace Descope.Test.UnitTests.Management;

/// <summary>
/// Unit tests for the user's per-tenant status in the user tenant associations of a user response.
/// </summary>
public class UserTenantStatusTests
{
    [Fact]
    public async Task UserLoad_DeserializesUserTenantStatus()
    {
        // Arrange - the JSON as the API returns it
        const string json = "{\"user\":{\"userId\":\"user1\",\"status\":\"enabled\",\"userTenants\":["
            + "{\"tenantId\":\"T1\",\"tenantName\":\"Acme\",\"roleNames\":[\"admin\"],\"status\":\"disabled\"},"
            + "{\"tenantId\":\"T2\",\"tenantName\":\"Beta\",\"roleNames\":[]}]}}";

        // Act
        var response = await ParseAsync(json);

        // Assert
        response.Should().NotBeNull();
        response!.User.Should().NotBeNull();
        response.User!.Status.Should().Be("enabled");
        response.User.UserTenants.Should().HaveCount(2);
        response.User.UserTenants![0].TenantId.Should().Be("T1");
        response.User.UserTenants[0].Status.Should().Be("disabled");
        response.User.UserTenants[0].AdditionalData.Should().NotContainKey("status");
        response.User.UserTenants[1].TenantId.Should().Be("T2");
        response.User.UserTenants[1].Status.Should().BeNull();
    }

    private static async Task<UserResponse?> ParseAsync(string json)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
        var parseNode = await new JsonParseNodeFactory().GetRootParseNodeAsync("application/json", stream);
        return parseNode.GetObjectValue(UserResponse.CreateFromDiscriminatorValue);
    }
}
