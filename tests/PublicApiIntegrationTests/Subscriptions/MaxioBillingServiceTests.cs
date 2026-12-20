using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class MaxioBillingServiceTests
{
    [TestMethod]
    public async Task ListPlans_OnlyOffersNonArchivedPlansWithoutCardRequirement()
    {
        var handler = new FakeMaxioHandler();
        var service = CreateService(handler);

        var plans = await service.ListPlansAsync();

        Assert.AreEqual(1, plans.Count);
        Assert.AreEqual("eshop-pro", plans[0].Handle);
        Assert.AreEqual(299m, plans[0].Price);
    }

    [TestMethod]
    public async Task Subscribe_DoubleClickReturnsSameSubscriptionAndPostsOnlyOnce()
    {
        var handler = new FakeMaxioHandler();
        var service = CreateService(handler);
        var user = new SubscriptionUserContext("user-1", "shopper@example.com", "shopper@example.com");

        var first = await service.SubscribeAsync(user, "eshop-pro");
        var second = await service.SubscribeAsync(user, "eshop-pro");

        Assert.IsTrue(first.Created);
        Assert.IsFalse(second.Created);
        Assert.AreEqual(first.Subscription.Id, second.Subscription.Id);
        Assert.AreEqual(1, handler.SubscriptionPosts);
        Assert.AreEqual("active", second.Subscription.State);
        Assert.AreEqual(29900, second.Subscription.PriceInCents);
        Assert.IsNotNull(second.Subscription.NextBillingAt);
        Assert.IsTrue(handler.SubscriptionPostBodies.All(b => b.Contains("\"uniqueness_token\"", StringComparison.Ordinal)));
        Assert.AreEqual(1, handler.SubscriptionPostBodies.Select(b => ExtractToken(b)).Distinct().Count());
        Assert.IsTrue(handler.SawBasicAuth);
    }

    [TestMethod]
    public async Task Subscribe_WhenMaxioReportsDuplicate_ReconcilesByReference()
    {
        var handler = new FakeMaxioHandler { DuplicateSubscriptionPost = true };
        var service = CreateService(handler);
        var user = new SubscriptionUserContext("user-1", "shopper@example.com", "shopper@example.com");

        var result = await service.SubscribeAsync(user, "eshop-pro");

        Assert.IsFalse(result.Created);
        Assert.AreEqual(95816089, result.Subscription.Id);
        Assert.AreEqual(1, handler.SubscriptionPosts);
    }

    [TestMethod]
    public void BaseUrl_VerbatimOverrideIsUsed()
    {
        var settings = new MaxioSettings
        {
            Subdomain = "ignored",
            BaseUrl = "https://custom.example.test/api/v1/billing"
        };

        Assert.AreEqual("https://custom.example.test/api/v1/billing/", settings.ResolveBaseUrl());
    }

    private static MaxioBillingService CreateService(FakeMaxioHandler handler)
    {
        var settings = new MaxioSettings
        {
            ApiKey = "unit-test-key",
            Subdomain = "unit-test-site",
            ProductFamilyHandle = "unit-test-family"
        };
        var options = Options.Create(settings);
        var httpClient = new HttpClient(handler);
        var client = new MaxioApiClient(httpClient, options, NullLogger<MaxioApiClient>.Instance);
        return new MaxioBillingService(
            client,
            options,
            NullLogger<MaxioBillingService>.Instance,
            new MemoryCache(new MemoryCacheOptions()));
    }

    private static string ExtractToken(string body)
    {
        using var document = System.Text.Json.JsonDocument.Parse(body);
        return document.RootElement.GetProperty("uniqueness_token").GetString() ?? string.Empty;
    }

    private sealed class FakeMaxioHandler : HttpMessageHandler
    {
        private const string SubscriptionJson = """
            {"id":95816089,"state":"active","product_price_in_cents":29900,
             "reference":"eshop-sub:user-1:eshop-pro","current_period_ends_at":"2027-01-21T00:00:00+00:00",
             "customer":{"id":100407145,"reference":"eshop-user:user-1"},
             "product":{"id":7130993,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,
                        "interval":1,"interval_unit":"month"}}
            """;

        private bool _customerCreated;
        private bool _subscriptionCreated;

        public int SubscriptionPosts { get; private set; }
        public bool DuplicateSubscriptionPost { get; init; }
        public bool SawBasicAuth { get; private set; }
        public List<string> SubscriptionPostBodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            SawBasicAuth |= request.Headers.Authorization?.Scheme == "Basic";
            var path = request.RequestUri!.AbsolutePath;
            var query = request.RequestUri.Query;
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);

            if (path.EndsWith("/products.json", StringComparison.Ordinal))
            {
                return Json("""
                    [{"product":{"id":7130993,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,
                      "interval":1,"interval_unit":"month","require_credit_card":false}},
                     {"product":{"id":7126958,"handle":"basic-plan","name":"Basic Plan","price_in_cents":2900,
                      "interval":1,"interval_unit":"month","require_credit_card":true}},
                     {"product":{"id":7126957,"handle":"old-plan","name":"Old Plan","price_in_cents":100,
                      "interval":1,"interval_unit":"month","require_credit_card":false,
                      "archived_at":"2025-01-01T00:00:00Z"}}]
                    """.Replace("\n", ""));
            }

            if (path.EndsWith("/site.json", StringComparison.Ordinal))
            {
                return Json("""{"site":{"relationship_invoicing_enabled":true}}""");
            }

            if (path.EndsWith("/customers/lookup.json", StringComparison.Ordinal))
            {
                return _customerCreated
                    ? Json("""{"customer":{"id":100407145,"reference":"eshop-user:user-1"}}""")
                    : EmptyNotFound();
            }

            if (path.EndsWith("/customers.json", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
            {
                _customerCreated = true;
                return Json("""{"customer":{"id":100407145,"reference":"eshop-user:user-1"}}""");
            }

            if (path.EndsWith("/subscriptions/lookup.json", StringComparison.Ordinal))
            {
                return _subscriptionCreated
                    ? Json($"{{\"subscription\":{SubscriptionJson}}}")
                    : EmptyNotFound();
            }

            if (path.EndsWith("/subscriptions.json", StringComparison.Ordinal) && request.Method == HttpMethod.Post)
            {
                SubscriptionPosts++;
                SubscriptionPostBodies.Add(body);
                if (DuplicateSubscriptionPost)
                {
                    // Simulate a prior request that succeeded despite the client seeing a 409.
                    _subscriptionCreated = true;
                    return new HttpResponseMessage(HttpStatusCode.Conflict)
                    {
                        Content = new StringContent("""{"errors":["DuplicatePrevention::DuplicateSubmissionError"]}""", Encoding.UTF8, "application/json")
                    };
                }

                _subscriptionCreated = true;
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent($"{{\"subscription\":{SubscriptionJson}}}", Encoding.UTF8, "application/json")
                };
            }

            if (path.StartsWith("/customers/", StringComparison.Ordinal) && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
            {
                return _subscriptionCreated
                    ? Json($"{{\"items\":[{{\"subscription\":{SubscriptionJson}}}]}}") // parsed via the items wrapper branch
                    : Json("[]");
            }

            if (path.StartsWith("/subscriptions/", StringComparison.Ordinal) && path.EndsWith(".json", StringComparison.Ordinal))
            {
                return Json($"{{\"subscription\":{SubscriptionJson}}}");
            }

            throw new InvalidOperationException($"Unexpected Maxio request: {request.Method} {request.RequestUri}");
        }

        private static HttpResponseMessage Json(string json) =>
            new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        private static HttpResponseMessage EmptyNotFound() =>
            new(HttpStatusCode.NotFound) { Content = new StringContent(string.Empty) };
    }
}
