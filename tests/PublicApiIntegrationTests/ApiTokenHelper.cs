using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;

namespace PublicApiIntegrationTests;

public static class ApiTokenHelper
{
    public static Task<string> GetAdminUserToken() => GetToken("admin@microsoft.com");
    public static Task<string> GetNormalUserToken() => GetToken("demouser@microsoft.com");

    private static async Task<string> GetToken(string username)
    {
        using var client = ProgramTest.NewClient;
        using var response = await client.PostAsJsonAsync("api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        return result?.Token ?? throw new System.InvalidOperationException("Test authentication failed.");
    }
}
