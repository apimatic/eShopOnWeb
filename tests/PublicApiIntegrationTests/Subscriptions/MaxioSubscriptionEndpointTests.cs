using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class MaxioSubscriptionEndpointTests
{
    [TestMethod]
    public async Task AuthenticatedShopperCanListSubscribeAndReadSubscriptionWithoutDuplicateWrites()
    {
        var handler = new MaxioCommittedThenDisconnectedHandler();
        using var factory = new MaxioTestApplicationFactory(handler);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await GetTokenAsync(client));

        var plansResponse = await client.GetAsync("api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.OK, plansResponse.StatusCode);
        var plans = JsonSerializer.Deserialize<SubscriptionPlanListResponse>(
            await plansResponse.Content.ReadAsStringAsync(), JsonOptions);
        Assert.IsNotNull(plans);
        Assert.IsFalse(plans.IsTruncated);
        Assert.AreEqual("eshop-pro", plans.Plans[0].Handle);
        Assert.IsTrue(plans.Plans[0].IsDefault);
        Assert.AreEqual(29900L, plans.Plans[0].PriceInCents);

        var body = new { planHandle = "eshop-pro", firstName = "Demo", lastName = "Shopper" };
        var firstRequest = client.PostAsJsonAsync("api/subscriptions", body);
        var duplicateRequest = client.PostAsJsonAsync("api/subscriptions", body);
        var responses = await Task.WhenAll(firstRequest, duplicateRequest);
        Assert.IsTrue(responses.All(response => response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Accepted));
        foreach (var response in responses)
        {
            response.Dispose();
        }

        var repeatedResponse = await client.PostAsJsonAsync("api/subscriptions", body);
        Assert.AreEqual(HttpStatusCode.OK, repeatedResponse.StatusCode);
        var repeated = JsonSerializer.Deserialize<SubscriptionDto>(
            await repeatedResponse.Content.ReadAsStringAsync(), JsonOptions);
        Assert.IsNotNull(repeated);
        Assert.AreEqual("eshop-pro", repeated.PlanHandle);
        Assert.AreEqual(29900L, repeated.PriceInCents);
        Assert.AreEqual("active", repeated.State);
        Assert.IsFalse(repeated.IsPending);

        var mySubscriptionsResponse = await client.GetAsync("api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.OK, mySubscriptionsResponse.StatusCode);
        var mySubscriptions = JsonSerializer.Deserialize<MySubscriptionsResponse>(
            await mySubscriptionsResponse.Content.ReadAsStringAsync(), JsonOptions);
        Assert.IsNotNull(mySubscriptions);
        Assert.AreEqual(1, mySubscriptions.Subscriptions.Count);
        Assert.AreEqual("Pro Plan", mySubscriptions.Subscriptions[0].PlanName);
        Assert.AreEqual(29900L, mySubscriptions.Subscriptions[0].PriceInCents);
        Assert.AreEqual("active", mySubscriptions.Subscriptions[0].State);
        Assert.IsNotNull(mySubscriptions.Subscriptions[0].NextBillingDate);

        Assert.AreEqual(1, handler.Count(HttpMethod.Post, "/customers.json"));
        Assert.AreEqual(1, handler.Count(HttpMethod.Post, "/subscriptions.json"));
        Assert.IsTrue(handler.Count(HttpMethod.Get, "/customers/lookup.json") >= 2);
    }

    [TestMethod]
    public async Task AmbiguousSubscriptionWriteRemainsPendingUntilReferenceLookupFindsIt()
    {
        var handler = new MaxioCommittedThenDisconnectedHandler(
            dropCustomerResponse: false,
            dropSubscriptionResponse: true,
            subscriptionLookupMissesAfterCommit: 1);
        using var factory = new MaxioTestApplicationFactory(handler);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await GetTokenAsync(client, "admin@microsoft.com"));

        var body = new { planHandle = "eshop-pro", firstName = "Demo", lastName = "Shopper" };
        var pendingResponse = await client.PostAsJsonAsync("api/subscriptions", body);
        Assert.AreEqual(HttpStatusCode.Accepted, pendingResponse.StatusCode);
        var pending = JsonSerializer.Deserialize<SubscriptionDto>(await pendingResponse.Content.ReadAsStringAsync(), JsonOptions);
        Assert.IsNotNull(pending);
        Assert.IsTrue(pending.IsPending);

        var reconciledResponse = await client.PostAsJsonAsync("api/subscriptions", body);
        Assert.AreEqual(HttpStatusCode.OK, reconciledResponse.StatusCode);
        var reconciled = JsonSerializer.Deserialize<SubscriptionDto>(await reconciledResponse.Content.ReadAsStringAsync(), JsonOptions);
        Assert.IsNotNull(reconciled);
        Assert.IsFalse(reconciled.IsPending);
        Assert.AreEqual("active", reconciled.State);
        Assert.AreEqual(1, handler.Count(HttpMethod.Post, "/customers.json"));
        Assert.AreEqual(1, handler.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task UnsupportedInvoiceCollectionFallsBackToRemittanceOnACompatibleSite()
    {
        var handler = new MaxioCommittedThenDisconnectedHandler(
            dropCustomerResponse: false,
            rejectInvoiceCollectionMethod: true);
        using var factory = new MaxioTestApplicationFactory(handler);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await GetTokenAsync(client));

        var response = await client.PostAsJsonAsync("api/subscriptions", new
        {
            planHandle = "basic-plan",
            firstName = "Demo",
            lastName = "Shopper"
        });

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(2, handler.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task MissingCustomerLinkIsRecoveredByReferenceBeforeReturningEmpty()
    {
        var handler = new MaxioCommittedThenDisconnectedHandler(
            dropCustomerResponse: false,
            customerExistsAtStart: true);
        using var factory = new MaxioTestApplicationFactory(handler);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
        var userName = $"missing-map-{Guid.NewGuid():N}@example.test";
        using (var scope = factory.Services.CreateScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<Microsoft.eShopWeb.Infrastructure.Identity.ApplicationUser>>();
            var createResult = await userManager.CreateAsync(
                new Microsoft.eShopWeb.Infrastructure.Identity.ApplicationUser { UserName = userName, Email = userName },
                AuthorizationConstants.DEFAULT_PASSWORD);
            Assert.IsTrue(createResult.Succeeded);
        }

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await GetTokenAsync(client, userName));
        var first = await client.GetAsync("api/my-subscriptions");
        var second = await client.GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.AreEqual(1, handler.Count(HttpMethod.Get, "/customers/lookup.json"));
        Assert.AreEqual(2, handler.Count(HttpMethod.Get, "/customers/1234/subscriptions.json"));
        Assert.AreEqual(0, handler.Count(HttpMethod.Post, "/customers.json"));
    }

    [TestMethod]
    public async Task SubscriptionEndpointsRejectUnauthenticatedRequests()
    {
        var handler = new MaxioCommittedThenDisconnectedHandler();
        using var factory = new MaxioTestApplicationFactory(handler);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, handler.Count(HttpMethod.Get, "/products.json"));
    }

    private static async Task<string> GetTokenAsync(HttpClient client, string userName = "demouser@microsoft.com")
    {
        using var response = await client.PostAsJsonAsync("api/authenticate", new AuthenticateRequest
        {
            Username = userName,
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        response.EnsureSuccessStatusCode();
        var auth = JsonSerializer.Deserialize<AuthenticateResponse>(await response.Content.ReadAsStringAsync(), JsonOptions);
        Assert.IsNotNull(auth);
        Assert.IsTrue(auth.Result);
        Assert.IsFalse(string.IsNullOrWhiteSpace(auth.Token));
        return auth.Token;
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private sealed class MaxioTestApplicationFactory : WebApplicationFactory<Program>
    {
        private readonly HttpMessageHandler _handler;

        public MaxioTestApplicationFactory(HttpMessageHandler handler)
        {
            _handler = handler;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new System.Collections.Generic.Dictionary<string, string?>
                {
                    ["Maxio:ApiKey"] = "test-only-api-key",
                    ["Maxio:Subdomain"] = "test-only-site",
                    ["Maxio:ProductFamilyHandle"] = "test-only-family",
                    ["MAXIO_ENVIRONMENT"] = "US"
                }));

            builder.ConfigureTestServices(services =>
                services.AddHttpClient(nameof(MaxioAdvancedBillingClient))
                    .ConfigurePrimaryHttpMessageHandler(() => _handler));
        }
    }

    private sealed class MaxioCommittedThenDisconnectedHandler : HttpMessageHandler
    {
        private const string ProductResponse = """
            [
              {"product":{"id":1,"name":"Pro Plan","handle":"eshop-pro","price_in_cents":29900,"interval":1,"interval_unit":"month","initial_charge_in_cents":0,"trial_price_in_cents":0,"trial_interval":null,"trial_interval_unit":null,"require_credit_card":false,"taxable":false,"expiration_interval_unit":"never"}},
              {"product":{"id":2,"name":"Basic Plan","handle":"basic-plan","price_in_cents":2900,"interval":1,"interval_unit":"month","initial_charge_in_cents":0,"trial_price_in_cents":0,"trial_interval":null,"trial_interval_unit":null,"require_credit_card":false,"taxable":false,"expiration_interval_unit":"never"}},
              {"product":{"id":3,"name":"Gold Test Plan","handle":"gold-test-plan","price_in_cents":1250,"interval":1,"interval_unit":"month","require_credit_card":true,"taxable":false}}
            ]
            """;

        private readonly ConcurrentQueue<(HttpMethod Method, string Path, string? Body)> _requests = new();
        private readonly object _gate = new();
        private readonly bool _dropCustomerResponse;
        private readonly bool _dropSubscriptionResponse;
        private readonly int _subscriptionLookupMissesAfterCommit;
        private readonly bool _rejectInvoiceCollectionMethod;
        private readonly bool _customerExistsAtStart;
        private string? _customerReference;
        private string? _subscriptionReference;
        private bool _customerWriteDropped;
        private bool _subscriptionWriteDropped;
        private bool _subscriptionCreated;
        private int _subscriptionLookupsAfterCommit;

        public MaxioCommittedThenDisconnectedHandler(
            bool dropCustomerResponse = true,
            bool dropSubscriptionResponse = false,
            int subscriptionLookupMissesAfterCommit = 0,
            bool rejectInvoiceCollectionMethod = false,
            bool customerExistsAtStart = false)
        {
            _dropCustomerResponse = dropCustomerResponse;
            _dropSubscriptionResponse = dropSubscriptionResponse;
            _subscriptionLookupMissesAfterCommit = subscriptionLookupMissesAfterCommit;
            _rejectInvoiceCollectionMethod = rejectInvoiceCollectionMethod;
            _customerExistsAtStart = customerExistsAtStart;
        }

        public int Count(HttpMethod method, string suffix) =>
            _requests.Count(request => request.Method == method && request.Path.EndsWith(suffix, StringComparison.Ordinal));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            _requests.Enqueue((request.Method, path, body));

            if (request.Method == HttpMethod.Get && path.EndsWith("/products.json", StringComparison.Ordinal))
            {
                return Json(HttpStatusCode.OK, ProductResponse);
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json", StringComparison.Ordinal))
            {
                lock (_gate)
                {
                    var reference = _customerReference;
                    if (reference is null && _customerExistsAtStart)
                    {
                        var pair = request.RequestUri.Query.TrimStart('?')
                            .Split('&', StringSplitOptions.RemoveEmptyEntries)
                            .FirstOrDefault(value => value.StartsWith("reference=", StringComparison.Ordinal));
                        reference = pair is null ? null : Uri.UnescapeDataString(pair["reference=".Length..]);
                    }

                    return reference is null
                        ? Json(HttpStatusCode.NotFound, "")
                        : Json(HttpStatusCode.OK, $"{{\"customer\":{{\"id\":1234,\"reference\":{JsonSerializer.Serialize(reference)}}}}}");
                }
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json", StringComparison.Ordinal))
            {
                using var document = JsonDocument.Parse(body!);
                var reference = document.RootElement.GetProperty("customer").GetProperty("reference").GetString();
                lock (_gate)
                {
                    _customerReference = reference;
                    if (_dropCustomerResponse && !_customerWriteDropped)
                    {
                        _customerWriteDropped = true;
                        throw new HttpRequestException("simulated response drop after provider commit");
                    }
                }

                return Json(HttpStatusCode.Created, $"{{\"customer\":{{\"id\":1234,\"reference\":{JsonSerializer.Serialize(reference)}}}}}");
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
            {
                using var document = JsonDocument.Parse(body!);
                var subscription = document.RootElement.GetProperty("subscription");
                var reference = subscription.GetProperty("reference").GetString();
                var handle = subscription.GetProperty("product_handle").GetString();
                var collectionMethod = subscription.GetProperty("payment_collection_method").GetString();
                if (collectionMethod == "invoice" && _rejectInvoiceCollectionMethod)
                {
                    return Json(HttpStatusCode.UnprocessableEntity, "{\"errors\":[\"payment_collection_method invoice is not supported; use remittance\"]}");
                }

                if (collectionMethod is not ("invoice" or "remittance"))
                {
                    throw new InvalidOperationException("Subscription request did not select a manual collection method.");
                }

                var price = handle == "eshop-pro" ? 29900 : 2900;
                lock (_gate)
                {
                    _subscriptionReference = reference;
                    _subscriptionCreated = true;
                    if (_dropSubscriptionResponse && !_subscriptionWriteDropped)
                    {
                        _subscriptionWriteDropped = true;
                        throw new HttpRequestException("simulated subscription response drop after provider commit");
                    }
                }

                return Json(HttpStatusCode.Created, SubscriptionJson(reference, handle, price));
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions/lookup.json", StringComparison.Ordinal))
            {
                lock (_gate)
                {
                    if (!_subscriptionCreated || _subscriptionLookupsAfterCommit < _subscriptionLookupMissesAfterCommit)
                    {
                        if (_subscriptionCreated)
                        {
                            _subscriptionLookupsAfterCommit++;
                        }

                        return Json(HttpStatusCode.NotFound, "");
                    }

                    return Json(HttpStatusCode.OK, SubscriptionJson(_subscriptionReference, "eshop-pro", 29900));
                }
            }

            if (request.Method == HttpMethod.Get && path.EndsWith("/customers/1234/subscriptions.json", StringComparison.Ordinal))
            {
                lock (_gate)
                {
                    return Json(HttpStatusCode.OK, _subscriptionCreated
                        ? "[" + SubscriptionJson(_subscriptionReference, "eshop-pro", 29900) + "]"
                        : "[]");
                }
            }

            return Json(HttpStatusCode.NotFound, "");
        }

        private static string SubscriptionJson(string? reference, string? handle, int price) =>
            JsonSerializer.Serialize(new
            {
                subscription = new
                {
                    id = 4567,
                    reference,
                    state = "active",
                    product_price_in_cents = price,
                    currency = "USD",
                    current_period_ends_at = "2027-01-30T00:00:00Z",
                    next_assessment_at = "2027-01-30T00:00:00Z",
                    product = new
                    {
                        id = handle == "eshop-pro" ? 1 : 2,
                        handle,
                        name = handle == "eshop-pro" ? "Pro Plan" : "Basic Plan"
                    }
                }
            });

        private static HttpResponseMessage Json(HttpStatusCode status, string content) => new(status)
        {
            Content = new StringContent(content, Encoding.UTF8, "application/json")
        };
    }
}
