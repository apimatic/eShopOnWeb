using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

internal static class ApiTokenHelper
{
    public static Task<string> GetAdminUserToken() => GetTokenAsync("admin@microsoft.com");
    public static Task<string> GetNormalUserToken() => GetTokenAsync("demouser@microsoft.com");

    private static async Task<string> GetTokenAsync(string userName)
    {
        using var client = ProgramTest.NewClient;
        using var response = await client.PostAsJsonAsync("api/authenticate", new AuthenticateRequest
        {
            Username = userName,
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        response.EnsureSuccessStatusCode();
        var authentication = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(authentication?.Result == true);
        return authentication!.Token!;
    }
}
