using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;

namespace PublicApiIntegrationTests;

public static class ApiTokenHelper
{
    public static Task<string> GetAdminUserToken() => Authenticate("admin@microsoft.com");
    public static Task<string> GetNormalUserToken() => Authenticate("demouser@microsoft.com");

    private static async Task<string> Authenticate(string username)
    {
        using var response = await ProgramTest.NewClient.PostAsJsonAsync("api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        return result?.Token ?? throw new System.InvalidOperationException("Authentication did not return a token.");
    }
}
