using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Shared host + client setup for the subscription endpoint tests.
/// </summary>
public abstract class SubscriptionEndpointTestBase
{
    private MaxioApiFactory _factory = null!;

    protected MaxioApiFactory Factory => _factory;

    protected HttpClient Client { get; private set; } = null!;

    [TestInitialize]
    public void InitializeSubscriptionTest()
    {
        _factory = new MaxioApiFactory();

        // The app redirects HTTP to HTTPS, and .NET's HttpClient strips the Authorization
        // header when the redirect changes scheme — so talk HTTPS directly at the address
        // the host advertises instead of riding the redirect.
        Uri baseAddress;
        using (var probe = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }))
        {
            var response = probe.GetAsync("api/catalog-brands").GetAwaiter().GetResult();
            baseAddress = response.Headers.Location is { IsAbsoluteUri: true } location
                ? new Uri(location.GetLeftPart(UriPartial.Authority) + "/")
                : new Uri("http://localhost/");
            response.Dispose();
        }

        Client = _factory.CreateClient();
        Client.BaseAddress = baseAddress;
    }

    [TestCleanup]
    public void CleanupSubscriptionTest()
    {
        _factory.Dispose();
    }

    /// <summary>
    /// A unique user id per test method: the in-memory catalog store is process-wide, so
    /// claims and links from one test must never leak into another.
    /// </summary>
    protected static string UniqueUser([System.Runtime.CompilerServices.CallerMemberName] string testName = "") =>
        $"{testName}@microsoft.com";

    protected void Authenticate(string userName) =>
        Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MaxioTestTokens.GetToken(userName));

    protected static async Task<T> DeserializeAsync<T>(HttpResponseMessage response)
    {
        var json = await response.Content.ReadAsStringAsync();
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        return JsonSerializer.Deserialize<T>(json, options)!;
    }
}