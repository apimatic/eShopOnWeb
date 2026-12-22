using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.Infrastructure.Subscriptions;
using Microsoft.eShopWeb.PublicApi;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Integration tests for the Maxio subscription endpoints, running the real PublicApi
/// pipeline (auth, routing, exception handling) against an in-memory fake billing client.
/// </summary>
[TestClass]
public class SubscriptionEndpointTests
{
    // --- GET /api/subscription-plans ---

    [TestMethod]
    public async Task Plans_RequiresAuthentication()
    {
        using var factory = CreateFactory();

        var response = await CreateClient(factory).GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task Plans_ReturnsPlansAndComponents_ExcludingArchived()
    {
        var fake = FakeMaxioBillingClient.WithStandardCatalog();
        using var factory = CreateFactory(fake);

        var response = await AuthenticatedGetAsync(factory, "api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;

        // Sorted by price ascending; the archived plan is excluded.
        var plans = root.GetProperty("plans").EnumerateArray().ToList();
        Assert.AreEqual(2, plans.Count);
        Assert.AreEqual("basic-plan", plans[0].GetProperty("handle").GetString());
        Assert.AreEqual(2900, plans[0].GetProperty("priceInCents").GetInt64());
        Assert.AreEqual(29m, plans[0].GetProperty("price").GetDecimal());
        Assert.AreEqual("month", plans[0].GetProperty("intervalUnit").GetString());
        Assert.AreEqual("eshop-pro", plans[1].GetProperty("handle").GetString());
        Assert.AreEqual(29900, plans[1].GetProperty("priceInCents").GetInt64());

        var components = root.GetProperty("components").EnumerateArray().ToList();
        Assert.AreEqual(1, components.Count);
        Assert.AreEqual("api-call", components[0].GetProperty("handle").GetString());
        Assert.AreEqual("metered_component", components[0].GetProperty("kind").GetString());
        Assert.AreEqual(0.01m, components[0].GetProperty("unitPrice").GetDecimal());
    }

    [TestMethod]
    public async Task Plans_Returns502_WhenMaxioRejectsCredentials()
    {
        using var factory = CreateFactory(new ThrowingMaxioBillingClient());

        var response = await AuthenticatedGetAsync(factory, "api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        StringAssert.Contains( await response.Content.ReadAsStringAsync(),"credentials");
    }

    // --- POST /api/subscriptions ---

    [TestMethod]
    public async Task Subscribe_RequiresAuthentication()
    {
        using var factory = CreateFactory();

        var response = await CreateClient(factory).PostAsync("api/subscriptions", null);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task Subscribe_WithEmptyBody_CreatesCustomerAndDefaultPlanSubscription()
    {
        var fake = FakeMaxioBillingClient.WithStandardCatalog();
        using var factory = CreateFactory(fake);

        var response = await AuthenticatedPostAsync(factory, "api/subscriptions", content: null);

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;

        Assert.IsTrue(root.GetProperty("created").GetBoolean());
        var subscription = root.GetProperty("subscription");
        Assert.AreEqual("eshop-pro", subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual("Pro Plan", subscription.GetProperty("planName").GetString());
        Assert.AreEqual(29900, subscription.GetProperty("priceInCents").GetInt64());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.IsNotNull(subscription.GetProperty("nextBillingDate").GetString());
        Assert.IsNotNull(subscription.GetProperty("customerId").GetInt64());

        // Exactly one Maxio customer was created, referenced by the eShopOnWeb user id.
        Assert.AreEqual(1, fake.CreatedCustomerReferences.Count);
        StringAssert.StartsWith(fake.CreatedCustomerReferences.Single(), "eshop-user-");

        var draft = fake.CreatedSubscriptions.Single();
        Assert.AreEqual("eshop-pro", draft.ProductHandle);
        StringAssert.StartsWith(draft.Reference, "eshop-sub-");
        StringAssert.EndsWith(draft.Reference, "-eshop-pro");
        Assert.AreEqual("remittance", draft.PaymentCollectionMethod);
        Assert.IsNull(draft.Components);
    }

    [TestMethod]
    public async Task Subscribe_Twice_IsIdempotent_AndCreatesNothingDuplicate()
    {
        var fake = FakeMaxioBillingClient.WithStandardCatalog();
        using var factory = CreateFactory(fake);
        var client = CreateClient(factory);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

        var first = await client.PostAsync("api/subscriptions", null);
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        var firstId = ParseSubscriptionId(await first.Content.ReadAsStringAsync());

        var second = await client.PostAsync("api/subscriptions", null);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var secondBody = await second.Content.ReadAsStringAsync();
        Assert.AreEqual(firstId, ParseSubscriptionId(secondBody));
        using var secondDocument = JsonDocument.Parse(secondBody);
        Assert.IsFalse(secondDocument.RootElement.GetProperty("created").GetBoolean());

        Assert.AreEqual(1, fake.CreatedCustomerReferences.Count);
        Assert.AreEqual(1, fake.CreatedSubscriptions.Count);
    }

    [TestMethod]
    public async Task Subscribe_WithExplicitPlanHandle_SubscribesToThatPlan()
    {
        var fake = FakeMaxioBillingClient.WithStandardCatalog();
        using var factory = CreateFactory(fake);

        var response = await AuthenticatedPostAsync(factory, "api/subscriptions",
            """{"planHandle":"basic-plan"}""");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual("basic-plan", fake.CreatedSubscriptions.Single().ProductHandle);
        Assert.AreEqual(2900, ParsePriceInCents(await response.Content.ReadAsStringAsync()));
    }

    [TestMethod]
    public async Task Subscribe_WithMeteredComponent_AllocatesUnitBalance()
    {
        var fake = FakeMaxioBillingClient.WithStandardCatalog();
        using var factory = CreateFactory(fake);

        var response = await AuthenticatedPostAsync(factory, "api/subscriptions",
            """{"planHandle":"eshop-pro","components":[{"handle":"api-call","quantity":100}]}""");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var allocation = fake.CreatedSubscriptions.Single().Components!.Single();
        Assert.AreEqual(3062732, allocation.ComponentId);
        Assert.AreEqual(100, allocation.UnitBalance);
    }

    [TestMethod]
    public async Task Subscribe_WithUnknownComponent_Returns400ListingAvailableHandles()
    {
        var fake = FakeMaxioBillingClient.WithStandardCatalog();
        using var factory = CreateFactory(fake);

        var response = await AuthenticatedPostAsync(factory, "api/subscriptions",
            """{"planHandle":"eshop-pro","components":[{"handle":"nope","quantity":1}]}""");

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        StringAssert.Contains( body,"Unknown component handle 'nope'");
        StringAssert.Contains( body,"api-call");
        Assert.AreEqual(0, fake.CreatedSubscriptions.Count);
    }

    [TestMethod]
    public async Task Subscribe_WithMeteredComponentWithoutQuantity_Returns400()
    {
        var fake = FakeMaxioBillingClient.WithStandardCatalog();
        using var factory = CreateFactory(fake);

        var response = await AuthenticatedPostAsync(factory, "api/subscriptions",
            """{"planHandle":"eshop-pro","components":[{"handle":"api-call"}]}""");

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains( await response.Content.ReadAsStringAsync(),"positive quantity");
    }

    [TestMethod]
    public async Task Subscribe_WithoutDefaultPlan_Returns400ListingPlans()
    {
        var fake = FakeMaxioBillingClient.WithStandardCatalog();
        using var factory = CreateFactory(fake, options => options.DefaultProductHandle = null);

        var response = await AuthenticatedPostAsync(factory, "api/subscriptions", content: null);

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        StringAssert.Contains( body,"planHandle is required");
        StringAssert.Contains( body,"eshop-pro");
        StringAssert.Contains( body,"basic-plan");
    }

    [TestMethod]
    public async Task Subscribe_WithInvalidJson_Returns400()
    {
        using var factory = CreateFactory();

        var response = await AuthenticatedPostAsync(factory, "api/subscriptions", "{not-json");

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task Subscribe_ForUnknownPlan_Returns422WithMaxioErrors()
    {
        using var factory = CreateFactory(new UnknownPlanMaxioBillingClient());

        var response = await AuthenticatedPostAsync(factory, "api/subscriptions", """{"planHandle":"ghost"}""");

        Assert.AreEqual((HttpStatusCode)422, response.StatusCode);
        StringAssert.Contains( await response.Content.ReadAsStringAsync(),"product");
    }

    // --- GET /api/my-subscriptions ---

    [TestMethod]
    public async Task MySubscriptions_RequiresAuthentication()
    {
        using var factory = CreateFactory();

        var response = await CreateClient(factory).GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task MySubscriptions_IsEmpty_WhenUserHasNoCustomerYet()
    {
        using var factory = CreateFactory(FakeMaxioBillingClient.WithStandardCatalog());

        var response = await AuthenticatedGetAsync(factory, "api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.AreEqual(0, document.RootElement.GetProperty("subscriptions").EnumerateArray().Count());
    }

    [TestMethod]
    public async Task MySubscriptions_ReturnsSubscriptionsAfterEnrollment()
    {
        var fake = FakeMaxioBillingClient.WithStandardCatalog();
        using var factory = CreateFactory(fake);

        var subscribeResponse = await AuthenticatedPostAsync(factory, "api/subscriptions", """{"planHandle":"eshop-pro"}""");
        Assert.AreEqual(HttpStatusCode.Created, subscribeResponse.StatusCode);

        var response = await AuthenticatedGetAsync(factory, "api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var subscriptions = document.RootElement.GetProperty("subscriptions").EnumerateArray().ToList();
        Assert.AreEqual(1, subscriptions.Count);
        Assert.AreEqual("eshop-pro", subscriptions[0].GetProperty("planHandle").GetString());
        Assert.AreEqual("active", subscriptions[0].GetProperty("state").GetString());
        Assert.AreEqual(29900, subscriptions[0].GetProperty("priceInCents").GetInt64());
    }

    // --- Helpers ---

    private static WebApplicationFactory<Program> CreateFactory(
        IMaxioBillingClient? fake = null,
        Action<MaxioOptions>? configureOptions = null)
    {
        var billingClient = fake ?? FakeMaxioBillingClient.WithStandardCatalog();

        return new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Testing");
                builder.ConfigureTestServices(services =>
                {
                    services.AddSingleton<IMaxioBillingClient>(billingClient);
                    services.Configure<MaxioOptions>(options =>
                    {
                        options.ApiKey = "test-api-key";
                        options.Subdomain = "test";
                        options.ProductFamilyHandle = "test-family";
                        options.DefaultProductHandle = "eshop-pro";
                        configureOptions?.Invoke(options);
                    });
                });
            });
    }

    /// <summary>
    /// Creates the test HttpClient with an https base address so UseHttpsRedirection does not
    /// issue a 307 to https://localhost. Following that redirect would make HttpClient strip the
    /// Authorization header, causing JWT-authenticated requests to fail with 401 in the test host.
    /// </summary>
    private static HttpClient CreateClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });

    private static async Task<HttpResponseMessage> AuthenticatedGetAsync(WebApplicationFactory<Program> factory, string url)
    {
        var client = CreateClient(factory);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return await client.GetAsync(url);
    }

    private static async Task<HttpResponseMessage> AuthenticatedPostAsync(WebApplicationFactory<Program> factory, string url, string? content)
    {
        var client = CreateClient(factory);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        using var body = content is null
            ? null
            : new StringContent(content, Encoding.UTF8, "application/json");
        return await client.PostAsync(url, body);
    }

    private static long ParseSubscriptionId(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("subscription").GetProperty("id").GetInt64();
    }

    private static long ParsePriceInCents(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("subscription").GetProperty("priceInCents").GetInt64();
    }

    /// <summary>A client that fails like Maxio does when the configured API key is invalid.</summary>
    private sealed class ThrowingMaxioBillingClient : IMaxioBillingClient
    {
        public Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, System.Threading.CancellationToken cancellationToken = default)
            => throw new MaxioApiException(401, new[] { "HTTP Basic: Access denied." });

        public Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerDraft draft, System.Threading.CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<MaxioCustomer> EnsureCustomerAsync(MaxioCustomerDraft draft, System.Threading.CancellationToken cancellationToken = default)
            => throw new MaxioApiException(401, new[] { "HTTP Basic: Access denied." });

        public Task<System.Collections.Generic.IReadOnlyList<MaxioProduct>> ListProductsAsync(string productFamilyIdOrHandle, System.Threading.CancellationToken cancellationToken = default)
            => throw new MaxioApiException(401, new[] { "HTTP Basic: Access denied." });

        public Task<System.Collections.Generic.IReadOnlyList<MaxioComponent>> ListComponentsAsync(string productFamilyIdOrHandle, System.Threading.CancellationToken cancellationToken = default)
            => throw new MaxioApiException(401, new[] { "HTTP Basic: Access denied." });

        public Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, System.Threading.CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionDraft draft, System.Threading.CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<System.Collections.Generic.IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, System.Threading.CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    /// <summary>A client that fails like Maxio does when the plan handle does not exist.</summary>
    private sealed class UnknownPlanMaxioBillingClient : IMaxioBillingClient
    {
        public Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, System.Threading.CancellationToken cancellationToken = default)
            => Task.FromResult<MaxioCustomer?>(null);

        public Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerDraft draft, System.Threading.CancellationToken cancellationToken = default)
            => Task.FromResult(new MaxioCustomer { Id = 1, Reference = draft.Reference });

        public async Task<MaxioCustomer> EnsureCustomerAsync(MaxioCustomerDraft draft, System.Threading.CancellationToken cancellationToken = default)
            => await CreateCustomerAsync(draft, cancellationToken);

        public Task<System.Collections.Generic.IReadOnlyList<MaxioProduct>> ListProductsAsync(string productFamilyIdOrHandle, System.Threading.CancellationToken cancellationToken = default)
            => Task.FromResult<System.Collections.Generic.IReadOnlyList<MaxioProduct>>(Array.Empty<MaxioProduct>());

        public Task<System.Collections.Generic.IReadOnlyList<MaxioComponent>> ListComponentsAsync(string productFamilyIdOrHandle, System.Threading.CancellationToken cancellationToken = default)
            => Task.FromResult<System.Collections.Generic.IReadOnlyList<MaxioComponent>>(Array.Empty<MaxioComponent>());

        public Task<MaxioSubscription?> FindSubscriptionByReferenceAsync(string reference, System.Threading.CancellationToken cancellationToken = default)
            => Task.FromResult<MaxioSubscription?>(null);

        public Task<MaxioSubscription> CreateSubscriptionAsync(MaxioSubscriptionDraft draft, System.Threading.CancellationToken cancellationToken = default)
            => throw new MaxioApiException(422, new[] { "Product: product could not be found" });

        public Task<System.Collections.Generic.IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, System.Threading.CancellationToken cancellationToken = default)
            => Task.FromResult<System.Collections.Generic.IReadOnlyList<MaxioSubscription>>(Array.Empty<MaxioSubscription>());
    }
}