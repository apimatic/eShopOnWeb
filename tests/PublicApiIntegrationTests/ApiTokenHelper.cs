using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

public static class ApiTokenHelper
{
    public static Task<string> GetAdminUserTokenAsync(HttpClient client) =>
        AuthenticateAsync(client, "admin@microsoft.com");

    public static Task<string> GetNormalUserTokenAsync(HttpClient client) =>
        AuthenticateAsync(client, "demouser@microsoft.com");

    private static async Task<string> AuthenticateAsync(HttpClient client, string username)
    {
        using var response = await client.PostAsJsonAsync("api/authenticate", new AuthenticateRequest
        {
            Username = username,
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        response.EnsureSuccessStatusCode();

        var authentication = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(authentication?.Result == true);
        return authentication!.Token;
    }
}
