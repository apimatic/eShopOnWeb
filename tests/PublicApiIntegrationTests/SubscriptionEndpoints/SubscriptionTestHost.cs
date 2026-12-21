using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.Extensions.DependencyInjection;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Creates isolated <see cref="WebApplicationFactory{Program}"/> hosts for the
/// subscription endpoints with a fake billing client registered in place of Maxio.
/// </summary>
internal static class SubscriptionTestHost
{
    public static BillingPlanInfo ProPlan => new(
        Id: 7130997, Handle: "eshop-pro", Name: "Pro Plan", Description: null,
        PriceInCents: 29900, Interval: 1, IntervalUnit: "month", ProductFamilyHandle: "eshop-subscribe");

    public static BillingPlanInfo BasicPlan => new(
        Id: 7130998, Handle: "basic-plan", Name: "Basic Plan", Description: null,
        PriceInCents: 2900, Interval: 1, IntervalUnit: "month", ProductFamilyHandle: "eshop-subscribe");

    public static (WebApplicationFactory<Program> Factory, FakeSubscriptionBillingClient Fake) CreateHost(
        Action<MaxioOptions>? configureOptions = null,
        params BillingPlanInfo[] plans)
    {
        if (plans.Length == 0)
        {
            plans = new[] { ProPlan, BasicPlan };
        }

        var fake = new FakeSubscriptionBillingClient(plans);

        var factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(webBuilder => webBuilder.ConfigureTestServices(services =>
            {
                services.Configure<MaxioOptions>(options =>
                {
                    // Mirrors a correctly configured site; tests never call Maxio.
                    options.ApiKey = "test-key-not-a-real-credential";
                    options.Subdomain = "test-site";
                    options.ProductFamilyHandle = "eshop-subscribe";

                    // Reset everything a developer's machine-specific configuration (e.g.
                    // user secrets bound from the "Maxio" section) could have set, so tests
                    // are deterministic; individual tests then opt in via configureOptions.
                    options.BaseUrl = null;
                    options.Environment = "US";
                    options.PaymentCollectionMethod = "remittance";
                    options.DefaultProductHandle = null;

                    configureOptions?.Invoke(options);
                });
                services.AddSingleton<ISubscriptionBillingClient>(fake);
            }));

        return (factory, fake);
    }

    /// <summary>
    /// Creates a client authenticated as the seeded demo user. The token is issued by the
    /// application's own <c>/api/authenticate</c> endpoint — the most end-to-end option.
    /// Note: requests must go to the https base address directly; over http the app's
    /// UseHttpsRedirection answers 307 and HttpClient drops the Authorization header on
    /// redirect, making every call look anonymous (this is also why the repository's own
    /// authorized-endpoint tests fail at HEAD in this environment).
    /// </summary>
    public static HttpClient CreateAuthenticatedClient(WebApplicationFactory<Program> factory)
    {
        // Use the https base address directly: the default http:// client gets 307-redirected
        // by UseHttpsRedirection, and HttpClient strips the Authorization header on redirect,
        // which would make every authenticated call look anonymous.
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = true
        });
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", GetAppIssuedToken(client));
        return client;
    }

    private static string GetAppIssuedToken(HttpClient client)
    {
        var request = new
        {
            username = "demouser@microsoft.com",
            password = AuthorizationConstants.DEFAULT_PASSWORD
        };

        using var response = client
            .PostAsync("/api/authenticate",
                new StringContent(request.ToJson(), Encoding.UTF8, "application/json"))
            .GetAwaiter().GetResult();

        response.EnsureSuccessStatusCode();

        var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        var authentication = body.FromJson<AuthenticateResponse>();

        if (authentication is null || string.IsNullOrEmpty(authentication.Token))
        {
            throw new InvalidOperationException("The test host failed to issue an authentication token for the demo user.");
        }

        return authentication.Token;
    }
}