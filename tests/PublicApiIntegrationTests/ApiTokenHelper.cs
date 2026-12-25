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
        using var client = ProgramTest.NewClient;
        using var response = await client.PostAsJsonAsync("api/authenticate", new AuthenticateRequest
        {
            Username = username,
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        if (result is null || !result.Result || string.IsNullOrEmpty(result.Token))
            throw new System.InvalidOperationException("Test user authentication failed.");
        return result.Token;
    }
}
