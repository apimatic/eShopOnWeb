using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.EntityFrameworkCore;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// End-to-end tests for the subscription endpoints through the real PublicApi host
/// (WebApplicationFactory), with the Maxio SDK's HttpClient stubbed — no network, no real
/// credentials. The Maxio config the host needs at startup comes from appsettings.test.json
/// (placeholder values).
/// </summary>
[TestClass]
public class SubscriptionEndpointTests
{
    private const string ProductsJson =
        """
        [
          { "product": { "id": 1, "handle": "eshop-pro", "name": "Pro Plan", "price_in_cents": 29900, "interval": 1, "interval_unit": "month", "taxable": false } },
          { "product": { "id": 2, "handle": "basic-plan", "name": "Basic Plan", "price_in_cents": 2900, "interval": 1, "interval_unit": "month", "taxable": false } }
        ]
        """;

    private const string CreatedCustomerJson =
        """
        { "customer": { "id": 10, "reference": "demouser@microsoft.com", "email": "demouser@microsoft.com" } }
        """;

    private const string SubscriptionJson =
        """
        { "subscription": { "id": 20, "state": "active", "reference": "created-ref", "product_price_in_cents": 29900, "current_period_ends_at": "2027-01-23T00:00:00+00:00", "activated_at": "2026-12-23T00:00:00+00:00", "currency": "USD", "product": { "handle": "eshop-pro", "name": "Pro Plan" } } }
        """;

    private static WebApplicationFactory<Program> CreateFactory(MaxioStubHandler stub) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                // Dependencies.ConfigureServices registers the in-memory Catalog store under a
                // fixed name, so every factory in the test process would share it and claim rows
                // would leak between tests. Give this factory its own store.
                var catalogOptionsDescriptor = services.SingleOrDefault(
                    d => d.ServiceType == typeof(DbContextOptions<CatalogContext>));
                if (catalogOptionsDescriptor is not null)
                {
                    services.Remove(catalogOptionsDescriptor);
                }

                services.AddDbContext<CatalogContext>(
                    options => options.UseInMemoryDatabase(Guid.NewGuid().ToString()));

                // Chain the stub onto the SDK's own named client (see dotnet-testing).
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => stub);
            });
        });

    /// <summary>
    /// An authenticated client that talks https directly: PublicApi redirects http→https
    /// (UseHttpsRedirection), and the redirect follow drops the Authorization header. An
    /// anonymous probe on a throwaway client resolves the server's https address — the
    /// redirect follow reveals it.
    /// </summary>
    private static async Task<HttpClient> AuthenticatedClientAsync(WebApplicationFactory<Program> factory)
    {
        var probe = await factory.CreateClient().GetAsync("api/catalog-brands");
        var baseAddress = probe.RequestMessage?.RequestUri is { } serverUri
            ? new Uri($"{serverUri.Scheme}://{serverUri.Authority}/")
            : new Uri("http://localhost/");

        var client = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = baseAddress
        });
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    [TestMethod]
    public async Task SubscriptionPlans_WithoutToken_ReturnsUnauthorized()
    {
        using var factory = CreateFactory(new MaxioStubHandler(DefaultResponder));
        var response = await factory.CreateClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionPlans_WithToken_ReturnsPlans()
    {
        using var factory = CreateFactory(new MaxioStubHandler(DefaultResponder));
        var client = await AuthenticatedClientAsync(factory);

        var response = await client.GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();

        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>();
        Assert.AreEqual(2, model.Plans.Count);
        Assert.AreEqual("eshop-pro", model.Plans[0].Handle);
        Assert.AreEqual(29900, model.Plans[0].PriceInCents);
        Assert.AreEqual("month", model.Plans[0].IntervalUnit);
    }

    [TestMethod]
    public async Task CreateSubscription_WithToken_CreatesCustomerAndSubscription()
    {
        var stub = new MaxioStubHandler(DefaultResponder);
        using var factory = CreateFactory(stub);
        var client = await AuthenticatedClientAsync(factory);

        var response = await client.PostAsync("api/subscriptions",
            new StringContent("""{ "planHandle": "eshop-pro" }""", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var model = (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();
        Assert.IsTrue(model.Created);
        Assert.AreEqual(20, model.Subscription.SubscriptionId);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.AreEqual("eshop-pro", model.Subscription.ProductHandle);
        Assert.AreEqual(new DateTimeOffset(2027, 1, 23, 0, 0, 0, TimeSpan.Zero), model.Subscription.NextBillingDate);

        // The customer reference comes from the token, not the body.
        StringAssert.Contains(stub.BodyOf(HttpMethod.Post, "/customers.json")!,
            "\"reference\":\"demouser@microsoft.com\"");
    }

    [TestMethod]
    public async Task CreateSubscription_BodyUsernameIsIgnored_IdentityComesFromToken()
    {
        var stub = new MaxioStubHandler(DefaultResponder);
        using var factory = CreateFactory(stub);
        var client = await AuthenticatedClientAsync(factory);

        var response = await client.PostAsync("api/subscriptions",
            new StringContent("""{ "planHandle": "eshop-pro", "username": "admin@microsoft.com" }""",
                Encoding.UTF8, "application/json"));

        response.EnsureSuccessStatusCode();

        var createCustomerBody = stub.BodyOf(HttpMethod.Post, "/customers.json");
        Assert.IsNotNull(createCustomerBody);
        StringAssert.Contains(createCustomerBody!, "\"reference\":\"demouser@microsoft.com\"");
        Assert.IsFalse(createCustomerBody!.Contains("admin@microsoft.com"));
    }

    [TestMethod]
    public async Task CreateSubscription_UnknownPlan_ReturnsBadRequest()
    {
        var stub = new MaxioStubHandler(_ => MaxioStubHandler.Json(HttpStatusCode.OK, ProductsJson));
        using var factory = CreateFactory(stub);
        var client = await AuthenticatedClientAsync(factory);

        var response = await client.PostAsync("api/subscriptions",
            new StringContent("""{ "planHandle": "does-not-exist" }""", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, stub.RequestsTo(HttpMethod.Post, "/customers.json").Count);
        Assert.AreEqual(0, stub.RequestsTo(HttpMethod.Post, "/subscriptions.json").Count);
    }

    [TestMethod]
    public async Task MySubscriptions_WithoutCustomer_ReturnsEmptyList()
    {
        using var factory = CreateFactory(new MaxioStubHandler(DefaultResponder));
        var client = await AuthenticatedClientAsync(factory);

        var response = await client.GetAsync("api/my-subscriptions");
        response.EnsureSuccessStatusCode();

        var model = (await response.Content.ReadAsStringAsync()).FromJson<GetMySubscriptionsResponse>();
        Assert.AreEqual(0, model.Subscriptions.Count);
    }

    [TestMethod]
    public async Task MySubscriptions_WithCustomer_ReturnsSubscriptions()
    {
        var stub = new MaxioStubHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path.Contains("/customers/lookup.json"))
            {
                return MaxioStubHandler.Json(HttpStatusCode.OK, CreatedCustomerJson);
            }

            if (request.Method == HttpMethod.Get && Regex.IsMatch(path, @"/customers/\d+/subscriptions\.json"))
            {
                return MaxioStubHandler.Json(HttpStatusCode.OK, "[" + SubscriptionJson + "]");
            }

            return DefaultResponder(request);
        });

        using var factory = CreateFactory(stub);
        var client = await AuthenticatedClientAsync(factory);

        var response = await client.GetAsync("api/my-subscriptions");
        response.EnsureSuccessStatusCode();

        var model = (await response.Content.ReadAsStringAsync()).FromJson<GetMySubscriptionsResponse>();
        Assert.AreEqual(1, model.Subscriptions.Count);
        Assert.AreEqual(20, model.Subscriptions[0].SubscriptionId);
        Assert.AreEqual("active", model.Subscriptions[0].State);
    }

    // ------------------------------------------------------------------

    /// <summary>
    /// The full happy-path Maxio exchange: two plans, no customer yet, create it, no existing
    /// subscriptions, create the subscription.
    /// </summary>
    private static HttpResponseMessage DefaultResponder(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;

        if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
        {
            return MaxioStubHandler.Json(HttpStatusCode.OK, CreatedCustomerJson);
        }

        if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
        {
            return MaxioStubHandler.Json(HttpStatusCode.OK, SubscriptionJson);
        }

        if (request.Method == HttpMethod.Get && Regex.IsMatch(path, @"/customers/\d+/subscriptions\.json"))
        {
            return MaxioStubHandler.Json(HttpStatusCode.OK, "[]");
        }

        if (request.Method == HttpMethod.Get && path.Contains("/products.json"))
        {
            return MaxioStubHandler.Json(HttpStatusCode.OK, ProductsJson);
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }
}