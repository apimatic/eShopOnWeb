using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTests
{
    private const string ApiKeyEnvironmentVariable = "MAXIO_API_KEY";
    private const string EnvironmentEnvironmentVariable = "MAXIO_ENVIRONMENT";

    [TestMethod]
    public async Task PlansRequireAuthentication()
    {
        var server = new FakeMaxioServer();
        var handler = new StubHttpMessageHandler(server.Handle);
        using var factory = new SubscriptionApiFactory(handler);
        using var client = CreateClient(factory);

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, handler.Requests.Count);
    }

    [TestMethod]
    public async Task ListPlansReturnsConfiguredProductFamilyPlans()
    {
        var server = new FakeMaxioServer();
        var handler = new StubHttpMessageHandler(server.Handle);
        using var factory = new SubscriptionApiFactory(handler);
        using var client = CreateAuthenticatedClient(factory);

        var response = await client.GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>();
        Assert.IsNotNull(model);
        Assert.AreEqual(2, model.Plans.Count);
        Assert.IsFalse(model.Truncated);
        var pro = model.Plans.Single(plan => plan.Handle == "eshop-pro");
        Assert.AreEqual("Pro Plan", pro.Name);
        Assert.AreEqual(29900, pro.PriceInCents);
        Assert.AreEqual(299m, pro.Price);
        Assert.AreEqual("month", pro.IntervalUnit);
        Assert.AreEqual("never", pro.ExpirationIntervalUnit);
        Assert.AreEqual(1, handler.Requests.Count);
        var request = handler.Requests.Single();
        Assert.AreEqual("maxio.test", new Uri(request.AbsoluteUri).Host);
        var decodedPathAndQuery = Uri.UnescapeDataString(request.PathAndQuery);
        StringAssert.Contains(decodedPathAndQuery, "/product_families/handle:test-family/products.json");
        StringAssert.Contains(decodedPathAndQuery, "page=1");
        StringAssert.Contains(decodedPathAndQuery, "per_page=200");
        StringAssert.Contains(decodedPathAndQuery, "include_archived=false");
        Assert.IsTrue(request.Authorization?.StartsWith("Basic ", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ListPlansWalksPagesUntilShortPage()
    {
        var pagesRequested = new List<string>();
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            var query = request.RequestUri!.Query;
            pagesRequested.Add(query);
            var page = GetPage(query);
            var count = page == 1 ? 200 : 1;
            var payload = Enumerable.Range(0, count)
                .Select(index => ProductJson($"plan-{page}-{index}", $"Plan {page}-{index}", 100 + index))
                .ToList();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
        });
        using var factory = new SubscriptionApiFactory(handler);
        using var client = CreateAuthenticatedClient(factory);

        var response = await client.GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>();
        Assert.AreEqual(201, model!.Plans.Count);
        Assert.IsFalse(model.Truncated);
        Assert.AreEqual(2, handler.Requests.Count);
        StringAssert.Contains(pagesRequested[1], "page=2");
    }

    [TestMethod]
    public async Task ListPlansReportsTruncatedAtPageCap()
    {
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            var page = GetPage(request.RequestUri!.Query);
            var payload = Enumerable.Range(0, 200)
                .Select(index => ProductJson($"plan-{page}-{index}", $"Plan {page}-{index}", 100 + index))
                .ToList();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
        });
        using var factory = new SubscriptionApiFactory(handler);
        using var client = CreateAuthenticatedClient(factory);

        var response = await client.GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>();
        Assert.AreEqual(5000, model!.Plans.Count);
        Assert.IsTrue(model.Truncated);
        Assert.AreEqual(25, handler.Requests.Count);
    }

    [TestMethod]
    public async Task SubscribeRejectsUnknownPlanBeforeAnyWrite()
    {
        var server = new FakeMaxioServer();
        var handler = new StubHttpMessageHandler(server.Handle);
        using var factory = new SubscriptionApiFactory(handler);
        using var client = CreateAuthenticatedClient(factory);

        var response = await client.PostAsync(
            "api/subscriptions",
            JsonContent(new SubscribeRequest { ProductHandle = "not-a-plan" }));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.IsFalse(handler.Requests.Any(request => request.Method == HttpMethod.Post));
        Assert.AreEqual(1, handler.Requests.Count);
    }

    [TestMethod]
    public async Task HeroFlowCreatesCustomerAndSubscriptionAndListsThem()
    {
        var server = new FakeMaxioServer();
        var handler = new StubHttpMessageHandler(server.Handle);
        using var factory = new SubscriptionApiFactory(handler);
        using var client = CreateAuthenticatedClient(factory);

        var subscribeResponse = await client.PostAsync(
            "api/subscriptions",
            JsonContent(new SubscribeRequest { ProductHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.Created, subscribeResponse.StatusCode);
        var subscribe = (await subscribeResponse.Content.ReadAsStringAsync()).FromJson<SubscribeResponse>();
        Assert.IsNotNull(subscribe);
        Assert.IsFalse(subscribe.Replayed);
        Assert.AreEqual(500, subscribe.Subscription.Id);
        Assert.AreEqual("eshop-pro", subscribe.Subscription.ProductHandle);
        Assert.AreEqual("Pro Plan", subscribe.Subscription.ProductName);
        Assert.AreEqual(29900, subscribe.Subscription.PriceInCents);
        Assert.AreEqual(299m, subscribe.Subscription.Price);
        Assert.AreEqual("active", subscribe.Subscription.State);
        Assert.IsNotNull(subscribe.Subscription.NextBillingDate);
        Assert.AreEqual(100, subscribe.Subscription.CustomerId);

        var customerPost = handler.Requests.Single(request =>
            request.Method == HttpMethod.Post && request.PathAndQuery == "/customers.json");
        using (var customerDocument = JsonDocument.Parse(customerPost.Body!))
        {
            var customer = customerDocument.RootElement.GetProperty("customer");
            Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
            Assert.AreEqual("demouser", customer.GetProperty("first_name").GetString());
            Assert.AreEqual("Customer", customer.GetProperty("last_name").GetString());
            Assert.IsTrue(customer.GetProperty("reference").GetString()!.StartsWith("eshop-cust-", StringComparison.Ordinal));
        }

        var subscriptionPost = handler.Requests.Single(request =>
            request.Method == HttpMethod.Post && request.PathAndQuery == "/subscriptions.json");
        using (var subscriptionDocument = JsonDocument.Parse(subscriptionPost.Body!))
        {
            var subscription = subscriptionDocument.RootElement.GetProperty("subscription");
            Assert.AreEqual("eshop-pro", subscription.GetProperty("product_handle").GetString());
            Assert.AreEqual(100, subscription.GetProperty("customer_id").GetInt32());
            Assert.IsTrue(subscription.GetProperty("reference").GetString()!.StartsWith("eshop-sub-", StringComparison.Ordinal));
        }

        Assert.IsTrue(handler.Requests.All(request => request.Authorization?.StartsWith("Basic ", StringComparison.Ordinal) == true));

        var mySubscriptionsResponse = await client.GetAsync("api/my-subscriptions");
        mySubscriptionsResponse.EnsureSuccessStatusCode();
        var mySubscriptions = (await mySubscriptionsResponse.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>();
        Assert.IsNotNull(mySubscriptions);
        Assert.AreEqual(100, mySubscriptions.CustomerId);
        Assert.AreEqual(1, mySubscriptions.Subscriptions.Count);
        Assert.AreEqual(500, mySubscriptions.Subscriptions[0].Id);
        Assert.AreEqual("eshop-pro", mySubscriptions.Subscriptions[0].ProductHandle);

        var replayResponse = await client.PostAsync(
            "api/subscriptions",
            JsonContent(new SubscribeRequest { ProductHandle = "eshop-pro" }));
        Assert.AreEqual(HttpStatusCode.Created, replayResponse.StatusCode);
        var replay = (await replayResponse.Content.ReadAsStringAsync()).FromJson<SubscribeResponse>();
        Assert.IsTrue(replay!.Replayed);
        Assert.AreEqual(500, replay.Subscription.Id);
        Assert.AreEqual(1, handler.Requests.Count(request =>
            request.Method == HttpMethod.Post && request.PathAndQuery == "/customers.json"));
        Assert.AreEqual(1, handler.Requests.Count(request =>
            request.Method == HttpMethod.Post && request.PathAndQuery == "/subscriptions.json"));
    }

    [TestMethod]
    public async Task ConcurrentDoubleClickCreatesOnlyOneCustomerAndSubscription()
    {
        var server = new FakeMaxioServer();
        var handler = new StubHttpMessageHandler(server.Handle);
        using var factory = new SubscriptionApiFactory(handler);
        using var client = CreateAuthenticatedClient(factory);

        var responses = await Task.WhenAll(
            client.PostAsync("api/subscriptions", JsonContent(new SubscribeRequest { ProductHandle = "eshop-pro" })),
            client.PostAsync("api/subscriptions", JsonContent(new SubscribeRequest { ProductHandle = "eshop-pro" })));

        Assert.IsTrue(responses.All(response =>
            response.StatusCode == HttpStatusCode.Created || response.StatusCode == HttpStatusCode.Conflict));
        Assert.AreEqual(1, handler.Requests.Count(request =>
            request.Method == HttpMethod.Post && request.PathAndQuery == "/customers.json"));
        Assert.AreEqual(1, handler.Requests.Count(request =>
            request.Method == HttpMethod.Post && request.PathAndQuery == "/subscriptions.json"));
    }

    [TestMethod]
    public async Task UnknownCustomerOutcomeIsReconciledByReference()
    {
        var server = new FakeMaxioServer { CreateCustomerConnectionFailureAfterCreate = true };
        var handler = new StubHttpMessageHandler(server.Handle);
        using var factory = new SubscriptionApiFactory(handler);
        using var client = CreateAuthenticatedClient(factory);

        var response = await client.PostAsync(
            "api/subscriptions",
            JsonContent(new SubscribeRequest { ProductHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var model = (await response.Content.ReadAsStringAsync()).FromJson<SubscribeResponse>();
        Assert.AreEqual(100, model!.Subscription.CustomerId);
        Assert.AreEqual(1, handler.Requests.Count(request =>
            request.Method == HttpMethod.Post && request.PathAndQuery == "/customers.json"));
        Assert.IsTrue(handler.Requests.Any(request =>
            request.Method == HttpMethod.Get && request.PathAndQuery.StartsWith("/customers/lookup.json", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task UnknownSubscriptionOutcomeIsReconciledByReference()
    {
        var server = new FakeMaxioServer { CreateSubscriptionConnectionFailureAfterCreate = true };
        var handler = new StubHttpMessageHandler(server.Handle);
        using var factory = new SubscriptionApiFactory(handler);
        using var client = CreateAuthenticatedClient(factory);

        var response = await client.PostAsync(
            "api/subscriptions",
            JsonContent(new SubscribeRequest { ProductHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var model = (await response.Content.ReadAsStringAsync()).FromJson<SubscribeResponse>();
        Assert.IsTrue(model!.Replayed);
        Assert.AreEqual(500, model.Subscription.Id);
        Assert.AreEqual(1, handler.Requests.Count(request =>
            request.Method == HttpMethod.Post && request.PathAndQuery == "/subscriptions.json"));
        Assert.IsTrue(handler.Requests.Any(request =>
            request.Method == HttpMethod.Get && request.PathAndQuery.StartsWith("/subscriptions/lookup.json", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task Provider422ReleasesSubscriptionClaimAndAllowsRetry()
    {
        var server = new FakeMaxioServer { SubscriptionErrors = new[] { "Product is invalid" } };
        var handler = new StubHttpMessageHandler(server.Handle);
        using var factory = new SubscriptionApiFactory(handler);
        using var client = CreateAuthenticatedClient(factory);

        var first = await client.PostAsync(
            "api/subscriptions",
            JsonContent(new SubscribeRequest { ProductHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, first.StatusCode);
        var errorBody = await first.Content.ReadAsStringAsync();
        StringAssert.Contains(errorBody, "Product is invalid");

        server.SubscriptionErrors = null;
        var retry = await client.PostAsync(
            "api/subscriptions",
            JsonContent(new SubscribeRequest { ProductHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.Created, retry.StatusCode);
        Assert.AreEqual(1, handler.Requests.Count(request =>
            request.Method == HttpMethod.Post && request.PathAndQuery == "/customers.json"));
        Assert.AreEqual(2, handler.Requests.Count(request =>
            request.Method == HttpMethod.Post && request.PathAndQuery == "/subscriptions.json"));
    }

    [TestMethod]
    public async Task MalformedProviderResponseIsReportedAsBadGateway()
    {
        var server = new FakeMaxioServer { ReturnMalformedPlans = true };
        var handler = new StubHttpMessageHandler(server.Handle);
        using var factory = new SubscriptionApiFactory(handler);
        using var client = CreateAuthenticatedClient(factory);

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        StringAssert.Contains(body, "could not be processed");
        Assert.IsFalse(body.Contains("ResponseDeserializationException", StringComparison.Ordinal));
    }

    [TestMethod]
    public void ConfigurationFailsFastOnMissingApiKey()
    {
        var previous = Environment.GetEnvironmentVariable(ApiKeyEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(ApiKeyEnvironmentVariable, null);
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Maxio:ApiKey"] = " ",
                    ["Maxio:Subdomain"] = "test-site",
                    ["Maxio:ProductFamilyHandle"] = "test-family"
                })
                .Build();

            var exception = Assert.ThrowsException<InvalidOperationException>(
                () => MaxioOptions.FromConfiguration(configuration));

            StringAssert.Contains(exception.Message, "Maxio:ApiKey");
        }
        finally
        {
            Environment.SetEnvironmentVariable(ApiKeyEnvironmentVariable, previous);
        }
    }

    [TestMethod]
    public void ConfigurationFailsFastOnInvalidEnvironment()
    {
        var previous = Environment.GetEnvironmentVariable(EnvironmentEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(EnvironmentEnvironmentVariable, "Mars");
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Maxio:ApiKey"] = "test-api-key",
                    ["Maxio:Subdomain"] = "test-site",
                    ["Maxio:ProductFamilyHandle"] = "test-family"
                })
                .Build();

            var exception = Assert.ThrowsException<InvalidOperationException>(
                () => MaxioOptions.FromConfiguration(configuration));

            StringAssert.Contains(exception.Message, "MAXIO_ENVIRONMENT");
        }
        finally
        {
            Environment.SetEnvironmentVariable(EnvironmentEnvironmentVariable, previous);
        }
    }

    private static HttpClient CreateAuthenticatedClient(SubscriptionApiFactory factory)
    {
        var client = CreateClient(factory);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static HttpClient CreateClient(SubscriptionApiFactory factory)
    {
        return factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
    }

    private static StringContent JsonContent<T>(T value)
    {
        return new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");
    }

    private static int GetPage(string query)
    {
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            if (parts.Length == 2 && parts[0] == "page" && int.TryParse(parts[1], out var page))
            {
                return page;
            }
        }

        return 1;
    }

    private static Dictionary<string, object?> ProductJson(string handle, string name, long priceInCents)
    {
        return new Dictionary<string, object?>
        {
            ["product"] = new Dictionary<string, object?>
            {
                ["id"] = 1,
                ["name"] = name,
                ["handle"] = handle,
                ["price_in_cents"] = priceInCents,
                ["interval"] = 1,
                ["interval_unit"] = "month",
                ["expiration_interval_unit"] = "never",
                ["require_credit_card"] = false,
                ["archived_at"] = null
            }
        };
    }
}
