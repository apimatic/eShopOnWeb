using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests;

public static class ApiTokenHelper
{
    public static Task<string> GetAdminUserTokenAsync(HttpClient client) =>
        AuthenticateAsync(client, "admin@microsoft.com");

    public static Task<string> GetNormalUserTokenAsync(HttpClient client) =>
        AuthenticateAsync(client, "demouser@microsoft.com");

    private static async Task<string> AuthenticateAsync(HttpClient client, string userName)
    {
        using var response = await client.PostAsJsonAsync("api/authenticate",
            new { Username = userName, Password = AuthorizationConstants.DEFAULT_PASSWORD });
        response.EnsureSuccessStatusCode();
        var auth = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(auth?.Result == true && !string.IsNullOrEmpty(auth.Token));
        return auth!.Token!;
    }
}
