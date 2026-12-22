using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Services.Maxio;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure;

/// <summary>
/// Verifies the idempotency contract of the Maxio billing service: customers and
/// subscriptions are created at most once per user/plan, and duplicate-submission
/// (HTTP 409) and reference-conflict responses are reconciled against Maxio state.
/// </summary>
public class MaxioBillingServiceTests
{
    private static readonly MaxioCustomerIdentity Identity =
        new("demouser@microsoft.com", "demouser@microsoft.com", "Demouser", "User");

    private const string CustomerJson =
        """{"customer":{"id":77,"reference":"demouser@microsoft.com","email":"demouser@microsoft.com","first_name":"Demouser","last_name":"User"}}""";

    private const string SubscriptionJson =
        """{"subscription":{"id":900,"state":"active","current_period_ends_at":"2027-01-21T15:58:20+05:00","next_assessment_at":"2027-01-21T15:58:20+05:00","activated_at":"2026-12-22T15:58:20+05:00","created_at":"2026-12-22T15:58:20+05:00","product":{"id":5,"name":"Pro Plan","handle":"eshop-pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}}}""";

    private static readonly string SubscriptionListJson = "[" + SubscriptionJson + "]";

    private const string DuplicateSubmissionJson =
        """{"errors":["DuplicatePrevention::DuplicateSubmissionError"]}""";

    [Fact]
    public async Task Subscribe_CreatesCustomerAndSubscription_WhenNoneExist()
    {
        var (service, handler) = CreateService((request, _) =>
        {
            if (IsGet(request, "/customers/lookup.json"))
            {
                return StubMaxioHandler.Json(HttpStatusCode.NotFound, string.Empty);
            }

            if (IsPost(request, "/customers.json"))
            {
                return StubMaxioHandler.Json(HttpStatusCode.Created, CustomerJson);
            }

            if (IsGet(request, "/subscriptions.json"))
            {
                return StubMaxioHandler.Json(HttpStatusCode.OK, "[]");
            }

            if (IsPost(request, "/subscriptions.json"))
            {
                return StubMaxioHandler.Json(HttpStatusCode.Created, SubscriptionJson);
            }

            return Unexpected(request);
        });

        var outcome = await service.SubscribeAsync(Identity, "eshop-pro");

        Assert.True(outcome.Created);
        Assert.Equal(900, outcome.Subscription.Id);
        Assert.Equal("active", outcome.Subscription.State);
        Assert.Equal("eshop-pro", outcome.Subscription.ProductHandle);
        Assert.Equal(29900, outcome.Subscription.PriceInCents);
        Assert.Equal(1, handler.Count(HttpMethod.Post, "/customers.json"));
        Assert.Equal(1, handler.Count(HttpMethod.Post, "/subscriptions.json"));
        Assert.Contains("uniqueness_token", handler.LastBodyFor(HttpMethod.Post, "/subscriptions.json"));
        Assert.Contains("eshop-pro", handler.LastBodyFor(HttpMethod.Post, "/subscriptions.json"));
    }

    [Fact]
    public async Task Subscribe_ReturnsExistingSubscription_WithoutCreatingAnother()
    {
        var (service, handler) = CreateService((request, _) =>
        {
            if (IsGet(request, "/customers/lookup.json"))
            {
                return StubMaxioHandler.Json(HttpStatusCode.OK, CustomerJson);
            }

            if (IsGet(request, "/subscriptions.json"))
            {
                return StubMaxioHandler.Json(HttpStatusCode.OK, SubscriptionListJson);
            }

            return Unexpected(request);
        });

        var outcome = await service.SubscribeAsync(Identity, "eshop-pro");

        Assert.False(outcome.Created);
        Assert.Equal(900, outcome.Subscription.Id);
        Assert.Equal(0, handler.Count(HttpMethod.Post, "/subscriptions.json"));
        Assert.Equal(0, handler.Count(HttpMethod.Post, "/customers.json"));
    }

    [Fact]
    public async Task Subscribe_ReconcilesDuplicateSubmission_WhenOriginalSucceeded()
    {
        var listCalls = 0;
        var (service, handler) = CreateService((request, _) =>
        {
            if (IsGet(request, "/customers/lookup.json"))
            {
                return StubMaxioHandler.Json(HttpStatusCode.OK, CustomerJson);
            }

            if (IsGet(request, "/subscriptions.json"))
            {
                listCalls++;
                return StubMaxioHandler.Json(HttpStatusCode.OK, listCalls == 1 ? "[]" : SubscriptionListJson);
            }

            if (IsPost(request, "/subscriptions.json"))
            {
                return StubMaxioHandler.Json(HttpStatusCode.Conflict, DuplicateSubmissionJson);
            }

            return Unexpected(request);
        });

        var outcome = await service.SubscribeAsync(Identity, "eshop-pro");

        Assert.False(outcome.Created);
        Assert.Equal(900, outcome.Subscription.Id);
        Assert.Equal(1, handler.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [Fact]
    public async Task Subscribe_RetriesWithFreshToken_WhenDuplicateYieldsNoSubscription()
    {
        var postCalls = 0;
        var (service, handler) = CreateService((request, _) =>
        {
            if (IsGet(request, "/customers/lookup.json"))
            {
                return StubMaxioHandler.Json(HttpStatusCode.OK, CustomerJson);
            }

            if (IsGet(request, "/subscriptions.json"))
            {
                return StubMaxioHandler.Json(HttpStatusCode.OK, "[]");
            }

            if (IsPost(request, "/subscriptions.json"))
            {
                postCalls++;
                return postCalls == 1
                    ? StubMaxioHandler.Json(HttpStatusCode.Conflict, DuplicateSubmissionJson)
                    : StubMaxioHandler.Json(HttpStatusCode.Created, SubscriptionJson);
            }

            return Unexpected(request);
        });

        var outcome = await service.SubscribeAsync(Identity, "eshop-pro");

        Assert.True(outcome.Created);
        Assert.Equal(2, handler.Count(HttpMethod.Post, "/subscriptions.json"));

        var tokens = handler.Sent
            .Where(request => request.Method == HttpMethod.Post && request.Path.Contains("/subscriptions.json"))
            .Select(request => ExtractUniquenessToken(request.Body))
            .ToList();
        Assert.Equal(2, tokens.Count);
        Assert.NotEqual(tokens[0], tokens[1]);
    }

    [Fact]
    public async Task Subscribe_ReconcilesCustomerReferenceConflict()
    {
        var lookupCalls = 0;
        var (service, handler) = CreateService((request, _) =>
        {
            if (IsGet(request, "/customers/lookup.json"))
            {
                lookupCalls++;
                return lookupCalls == 1
                    ? StubMaxioHandler.Json(HttpStatusCode.NotFound, string.Empty)
                    : StubMaxioHandler.Json(HttpStatusCode.OK, CustomerJson);
            }

            if (IsPost(request, "/customers.json"))
            {
                return StubMaxioHandler.Json(
                    HttpStatusCode.UnprocessableEntity,
                    """{"errors":{"reference":["has already been taken"]}}""");
            }

            if (IsGet(request, "/subscriptions.json"))
            {
                return StubMaxioHandler.Json(HttpStatusCode.OK, "[]");
            }

            if (IsPost(request, "/subscriptions.json"))
            {
                return StubMaxioHandler.Json(HttpStatusCode.Created, SubscriptionJson);
            }

            return Unexpected(request);
        });

        var outcome = await service.SubscribeAsync(Identity, "eshop-pro");

        Assert.True(outcome.Created);
        Assert.Equal(2, lookupCalls);
        Assert.Equal(1, handler.Count(HttpMethod.Post, "/customers.json"));
    }

    [Fact]
    public async Task GetSubscriptions_ReturnsEmpty_WhenUserHasNoCustomerYet()
    {
        var (service, handler) = CreateService((request, _) =>
        {
            if (IsGet(request, "/customers/lookup.json"))
            {
                return StubMaxioHandler.Json(HttpStatusCode.NotFound, string.Empty);
            }

            return Unexpected(request);
        });

        var subscriptions = await service.GetSubscriptionsAsync(Identity);

        Assert.Empty(subscriptions);
        Assert.Equal(0, handler.Count(HttpMethod.Get, "/subscriptions.json"));
    }

    [Fact]
    public async Task GetSubscriptionPlans_MapsFamilyProducts()
    {
        var (service, _) = CreateService((request, _) =>
        {
            if (IsGet(request, "/product_families/handle:eshop-subscribe/products.json"))
            {
                return StubMaxioHandler.Json(HttpStatusCode.OK,
                    """[{"product":{"id":7126957,"name":"Pro Plan","handle":"eshop-pro","description":null,"price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false,"taxable":false,"archived_at":null}}]""");
            }

            return Unexpected(request);
        });

        var plans = await service.GetSubscriptionPlansAsync();

        var plan = Assert.Single(plans);
        Assert.Equal(7126957, plan.Id);
        Assert.Equal("eshop-pro", plan.Handle);
        Assert.Equal(29900, plan.PriceInCents);
        Assert.False(plan.RequireCreditCard);
    }

    private static (MaxioBillingService Service, StubMaxioHandler Handler) CreateService(
        Func<HttpRequestMessage, string, HttpResponseMessage> router)
    {
        var handler = new StubMaxioHandler(router);
        var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://example.chargify.com")
        };

        var client = new MaxioBillingClient(
            httpClient,
            Substitute.For<IAppLogger<MaxioBillingClient>>());

        var options = Options.Create(new MaxioOptions
        {
            ApiKey = "unit-test-key",
            Subdomain = "example",
            ProductFamilyHandle = "eshop-subscribe"
        });

        var service = new MaxioBillingService(
            client,
            options,
            Substitute.For<IAppLogger<MaxioBillingService>>());

        return (service, handler);
    }

    private static bool IsGet(HttpRequestMessage request, string pathContains) =>
        request.Method == HttpMethod.Get &&
        request.RequestUri!.PathAndQuery.Contains(pathContains, StringComparison.Ordinal);

    private static bool IsPost(HttpRequestMessage request, string pathEndsWith) =>
        request.Method == HttpMethod.Post &&
        request.RequestUri!.AbsolutePath.EndsWith(pathEndsWith, StringComparison.Ordinal);

    private static HttpResponseMessage Unexpected(HttpRequestMessage request) =>
        throw new InvalidOperationException($"Unexpected Maxio call: {request.Method} {request.RequestUri}");

    private static string ExtractUniquenessToken(string body)
    {
        using var document = System.Text.Json.JsonDocument.Parse(body);
        return document.RootElement.GetProperty("uniqueness_token").GetString()!;
    }
}