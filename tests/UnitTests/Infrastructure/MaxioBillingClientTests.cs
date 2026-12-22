using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Services.Maxio;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure;

/// <summary>
/// Verifies the Maxio HTTP client against the response shapes confirmed from the live sandbox:
/// list endpoints return arrays of {"product": {...}} / {"subscription": {...}} wrappers,
/// single-resource endpoints return {"customer": {...}} / {"subscription": {...}},
/// lookups 404 when absent, duplicate references 422 with "must be unique",
/// uniqueness-token replays 409.
/// </summary>
public class MaxioBillingClientTests
{
    private const string ApiKey = "test-api-key";
    private const string FamilyHandle = "test-family";

    private static MaxioBillingClient CreateClient(StubHandler handler, string? apiKey = ApiKey)
    {
        var options = Options.Create(new MaxioOptions
        {
            ApiKey = apiKey ?? string.Empty,
            Subdomain = "test-site",
            ProductFamilyHandle = FamilyHandle
        });

        var logger = Substitute.For<IAppLogger<MaxioBillingClient>>();
        return new MaxioBillingClient(new HttpClient(handler), options, logger);
    }

    private class StubHandler : HttpMessageHandler
    {
        public Queue<HttpResponseMessage> Responses { get; } = new();
        public List<HttpRequestMessage> Requests { get; } = new();
        public List<string> RequestBodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            RequestBodies.Add(request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken));

            if (Responses.Count == 0)
            {
                throw new InvalidOperationException("No canned response for request: " + request.RequestUri);
            }

            return Responses.Dequeue();
        }
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    private const string ProductsJson = """
        [
          {
            "product": {
              "id": 1001,
              "name": "Pro Plan",
              "handle": "pro-plan",
              "description": "Pro",
              "price_in_cents": 29900,
              "interval": 1,
              "interval_unit": "month",
              "archived_at": null,
              "product_family": { "id": 2001, "name": "Test Family", "handle": "test-family" }
            }
          },
          {
            "product": {
              "id": 1002,
              "name": "Basic Plan",
              "handle": "basic",
              "price_in_cents": 2900,
              "interval": 1,
              "interval_unit": "month",
              "archived_at": null
            }
          }
        ]
        """;

    private const string CustomerJson = """
        {
          "customer": {
            "id": 100430125,
            "reference": "eshop-cus:demouser@microsoft.com",
            "email": "demouser@microsoft.com",
            "first_name": "demouser",
            "last_name": "eShop"
          }
        }
        """;

    private const string SubscriptionJson = """
        {
          "subscription": {
            "id": 95842947,
            "state": "active",
            "reference": "eshop-sub:demouser@microsoft.com:pro-plan",
            "currency": "USD",
            "product_price_in_cents": 29900,
            "payment_collection_method": "remittance",
            "next_assessment_at": "2027-01-22T17:07:55+05:00",
            "current_period_started_at": "2026-12-22T17:07:55+05:00",
            "current_period_ends_at": "2027-01-22T17:07:55+05:00",
            "created_at": "2026-12-22T17:07:55+05:00",
            "activated_at": "2026-12-22T17:07:57+05:00",
            "product": { "id": 1001, "name": "Pro Plan", "handle": "pro-plan", "price_in_cents": 29900 },
            "customer": { "id": 100430125 }
          }
        }
        """;

    [Fact]
    public async Task GetPlansAsync_ParsesProductWrappers()
    {
        var handler = new StubHandler();
        handler.Responses.Enqueue(JsonResponse(HttpStatusCode.OK, ProductsJson));
        var client = CreateClient(handler);

        var plans = await client.GetPlansAsync();

        Assert.Equal(2, plans.Count);
        Assert.Equal("pro-plan", plans[0].Handle);
        Assert.Equal(29900, plans[0].PriceInCents);
        Assert.Equal("month", plans[0].IntervalUnit);
        Assert.Contains("product_families/handle:test-family/products.json",
            handler.Requests[0].RequestUri!.ToString());
    }

    [Fact]
    public async Task GetPlansAsync_UsesConfiguredFamilyHandleAndBasicAuth()
    {
        var handler = new StubHandler();
        handler.Responses.Enqueue(JsonResponse(HttpStatusCode.OK, "[]"));
        var client = CreateClient(handler);

        await client.GetPlansAsync();

        var auth = handler.Requests[0].Headers.Authorization!;
        Assert.Equal("Basic", auth.Scheme);
        var decoded = System.Text.Encoding.ASCII.GetString(Convert.FromBase64String(auth.Parameter!));
        Assert.Equal($"{ApiKey}:x", decoded);
    }

    [Fact]
    public async Task FindCustomerByReferenceAsync_ReturnsNullOn404()
    {
        var handler = new StubHandler();
        handler.Responses.Enqueue(JsonResponse(HttpStatusCode.NotFound, "{\"errors\":[\"not found\"]}"));
        var client = CreateClient(handler);

        var customer = await client.FindCustomerByReferenceAsync("eshop-cus:nobody");

        Assert.Null(customer);
        Assert.Contains("customers/lookup.json?reference=eshop-cus%3Anobody",
            handler.Requests[0].RequestUri!.ToString());
    }

    [Fact]
    public async Task EnsureCustomerAsync_CreatesWhenLookupIs404()
    {
        var handler = new StubHandler();
        handler.Responses.Enqueue(JsonResponse(HttpStatusCode.NotFound, "{}"));
        handler.Responses.Enqueue(JsonResponse(HttpStatusCode.Created, CustomerJson));
        var client = CreateClient(handler);

        var customer = await client.EnsureCustomerAsync("eshop-cus:demouser@microsoft.com", "demouser@microsoft.com", "demouser", "eShop");

        Assert.Equal(100430125, customer.Id);
        Assert.Equal(HttpMethod.Post, handler.Requests[1].Method);
        Assert.Contains("customers.json", handler.Requests[1].RequestUri!.ToString());
        Assert.Contains("\"reference\":\"eshop-cus:demouser@microsoft.com\"", handler.RequestBodies[1]);
    }

    [Fact]
    public async Task EnsureCustomerAsync_ReturnsExistingWhenLookupSucceeds()
    {
        var handler = new StubHandler();
        handler.Responses.Enqueue(JsonResponse(HttpStatusCode.OK, CustomerJson));
        var client = CreateClient(handler);

        var customer = await client.EnsureCustomerAsync("eshop-cus:demouser@microsoft.com", "e", "f", "l");

        Assert.Equal(100430125, customer.Id);
        Assert.Single(handler.Requests); // no create attempted
    }

    [Fact]
    public async Task EnsureCustomerAsync_RecoversFromDuplicateReferenceConflict()
    {
        var handler = new StubHandler();
        handler.Responses.Enqueue(JsonResponse(HttpStatusCode.NotFound, "{}"));
        handler.Responses.Enqueue(JsonResponse(HttpStatusCode.UnprocessableEntity,
            "{\"errors\":[\"Reference: must be unique - that value has been taken.\"]}"));
        handler.Responses.Enqueue(JsonResponse(HttpStatusCode.OK, CustomerJson)); // re-lookup after conflict
        var client = CreateClient(handler);

        var customer = await client.EnsureCustomerAsync("eshop-cus:demouser@microsoft.com", "e", "f", "l");

        Assert.Equal(100430125, customer.Id);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task CreateSubscriptionAsync_ParsesCreatedSubscription()
    {
        var handler = new StubHandler();
        handler.Responses.Enqueue(JsonResponse(HttpStatusCode.Created, SubscriptionJson));
        var client = CreateClient(handler);

        var subscription = await client.CreateSubscriptionAsync(100430125, "pro-plan", "eshop-sub:demouser@microsoft.com:pro-plan");

        Assert.Equal("active", subscription.State);
        Assert.Equal("pro-plan", subscription.PlanHandle);
        Assert.Equal(29900, subscription.PriceInCents);
        Assert.Equal("USD", subscription.Currency);
        Assert.NotNull(subscription.NextBillingDate);
        Assert.Contains("\"product_handle\":\"pro-plan\"", handler.RequestBodies[0]);
        Assert.Contains("\"payment_collection_method\":\"remittance\"", handler.RequestBodies[0]);
        Assert.Contains("uniqueness_token", handler.RequestBodies[0]);
    }

    [Fact]
    public async Task CreateSubscriptionAsync_ThrowsAlreadyExistsOnDuplicateReference()
    {
        var handler = new StubHandler();
        handler.Responses.Enqueue(JsonResponse(HttpStatusCode.UnprocessableEntity,
            "{\"errors\":[\"Reference: must be unique - that value has been taken.\"]}"));
        var client = CreateClient(handler);

        await Assert.ThrowsAsync<SubscriptionAlreadyExistsException>(
            () => client.CreateSubscriptionAsync(1, "pro-plan", "ref-1"));
    }

    [Fact]
    public async Task CreateSubscriptionAsync_ThrowsAlreadyExistsOnUniquenessTokenReplay()
    {
        var handler = new StubHandler();
        handler.Responses.Enqueue(JsonResponse(HttpStatusCode.Conflict,
            "{\"errors\":[\"DuplicatePrevention::DuplicateSubmissionError\"]}"));
        var client = CreateClient(handler);

        await Assert.ThrowsAsync<SubscriptionAlreadyExistsException>(
            () => client.CreateSubscriptionAsync(1, "pro-plan", "ref-1"));
    }

    [Fact]
    public async Task CreateSubscriptionAsync_ThrowsUpstreamOnOtherErrors()
    {
        var handler = new StubHandler();
        handler.Responses.Enqueue(JsonResponse(HttpStatusCode.UnprocessableEntity,
            "{\"errors\":[\"Product: product not found\"]}"));
        var client = CreateClient(handler);

        var ex = await Assert.ThrowsAsync<MaxioUpstreamException>(
            () => client.CreateSubscriptionAsync(1, "no-such-plan", "ref-1"));
        Assert.Equal(422, ex.StatusCode);
    }

    [Fact]
    public async Task FindSubscriptionByReferenceAsync_ThrowsNotFoundOn404()
    {
        var handler = new StubHandler();
        handler.Responses.Enqueue(JsonResponse(HttpStatusCode.NotFound, "{}"));
        var client = CreateClient(handler);

        await Assert.ThrowsAsync<SubscriptionNotFoundException>(
            () => client.FindSubscriptionByReferenceAsync("nope"));
    }

    [Fact]
    public async Task GetCustomerSubscriptionsAsync_ParsesBareArrayOfWrappers()
    {
        var subscriptionJson = """
            [
              { "subscription": { "id": 1, "state": "active", "reference": "r1", "product": { "id": 2, "name": "Pro Plan", "handle": "pro-plan" }, "customer": { "id": 100430125 } } }
            ]
            """;
        var handler = new StubHandler();
        handler.Responses.Enqueue(JsonResponse(HttpStatusCode.OK, subscriptionJson));
        var client = CreateClient(handler);

        var subscriptions = await client.GetCustomerSubscriptionsAsync(100430125);

        Assert.Single(subscriptions);
        Assert.Equal("pro-plan", subscriptions[0].PlanHandle);
        Assert.Equal(100430125, subscriptions[0].CustomerId);
    }

    [Fact]
    public async Task WhenApiKeyMissing_ThrowsNotConfigured()
    {
        var handler = new StubHandler();
        var client = CreateClient(handler, apiKey: null);

        await Assert.ThrowsAsync<MaxioNotConfiguredException>(() => client.GetPlansAsync());
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void ResolveBaseUri_PrefersExplicitBaseUrl()
    {
        var options = new MaxioOptions { BaseUrl = "https://custom.example.com/api", Subdomain = "ignored" };
        Assert.Equal("https://custom.example.com/api/", options.ResolveBaseUri().ToString());

        var derived = new MaxioOptions { Subdomain = "test-site" };
        Assert.Equal("https://test-site.chargify.com/", derived.ResolveBaseUri().ToString());
    }
}