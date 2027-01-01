using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

public static class ApiTokenHelper
{
    public static Task<string> GetAdminUserTokenAsync() => GetTokenAsync("admin@microsoft.com");
    public static Task<string> GetNormalUserTokenAsync() => GetTokenAsync("demouser@microsoft.com");

    private static async Task<string> GetTokenAsync(string username)
    {
        using var client = ProgramTest.NewClient;
        using var response = await client.PostAsJsonAsync("api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(json.RootElement.GetProperty("result").GetBoolean(), "Test login failed");
        return json.RootElement.GetProperty("token").GetString()!;
    }
}
