using System.Net.Http;
using System;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;

namespace PublicApiIntegrationTests;

public static class ApiTokenHelper
{
    public static string GetAdminUserToken() => GetToken("admin@microsoft.com");
    public static string GetNormalUserToken() => GetToken("demouser@microsoft.com");

    private static string GetToken(string userName)
    {
        using var client = ProgramTest.NewClient;
        using var content = new StringContent(JsonSerializer.Serialize(new AuthenticateRequest
        {
            Username = userName,
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        }), Encoding.UTF8, "application/json");
        using var response = client.PostAsync("api/authenticate", content).GetAwaiter().GetResult();
        response.EnsureSuccessStatusCode();
        var json = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        var result = JsonSerializer.Deserialize<AuthenticateResponse>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        if (!result.Result || string.IsNullOrWhiteSpace(result.Token)) throw new InvalidOperationException($"Test login failed: locked={result.IsLockedOut} notAllowed={result.IsNotAllowed}");
        return result.Token;
    }
}
