using System.Net.Http.Json;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;

namespace PublicApiIntegrationTests;

public static class ApiTokenHelper
{
    public static string GetAdminUserToken() => Login("admin@microsoft.com");
    public static string GetNormalUserToken() => Login("demouser@microsoft.com");

    private static string Login(string username)
    {
        var response = ProgramTest.NewClient.PostAsJsonAsync("api/authenticate", new AuthenticateRequest
        {
            Username = username,
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        }).GetAwaiter().GetResult();
        response.EnsureSuccessStatusCode();
        return response.Content.ReadFromJsonAsync<AuthenticateResponse>().GetAwaiter().GetResult()!.Token;
    }
}
