using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Models.SubscriptionBilling;
using Microsoft.eShopWeb.Infrastructure.SubscriptionBilling;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.SubscriptionBillingTests;

public class MaxioBillingServiceTests
{
    private const string PlansBody = """
        [
          {"product":{"id":1,"handle":"eshop-pro","name":"Pro Plan","description":"Pro","price_in_cents":29900,
           "interval":1,"interval_unit":"month","require_credit_card":false,"archived_at":null}},
          {"product":{"id":2,"handle":"old-plan","name":"Old","price_in_cents":100,"archived_at":"2024-01-01T00:00:00Z"}}
        ]
        """;

    private const string CustomerBody =
        """{"customer":{"id":42,"reference":"eshoponweb:user:abc","email":"demo@example.com"}}""";

    private const string SubscriptionBody = """
        {"subscription":{"id":99,"reference":"eshoponweb:user:abc:subscription:eshop-pro","state":"active",
         "product_price_in_cents":29900,"current_period_ends_at":"2027-01-21T04:11:52+05:00",
         "payment_collection_method":"remittance","product":{"id":1,"handle":"eshop-pro","name":"Pro Plan"},
         "customer":{"id":42}}}
        """;

    private static readonly SubscriptionOwner Owner =
        new("eshoponweb:user:abc", "demo@example.com", "demo", "Customer");

    [Fact]
    public async Task GetPlans_UsesStableFamilyHandleAndSkipsArchivedProducts()
    {
        var handler = new StubHttpMessageHandler().RespondWith(HttpStatusCode.OK, PlansBody);
        var service = CreateService(handler);

        var plans = await service.GetPlansAsync();

        var plan = Assert.Single(plans);
        Assert.Equal("eshop-pro", plan.Handle);
        Assert.Equal(29900, plan.PriceInCents);
        Assert.False(plan.RequiresPaymentMethod);
        Assert.Contains("product_families/handle:eshop-subscribe/products.json", handler.Requests[0].Uri.ToString());
        Assert.Contains("per_page=200", handler.Requests[0].Uri.ToString());
        Assert.Equal("Basic", handler.Requests[0].Authorization?.Scheme);
    }

    [Fact]
    public async Task Subscribe_CreatesCustomerThenSubscriptionWithRemittanceAndReturnsBillingDetails()
    {
        var handler = new StubHttpMessageHandler()
            .RespondWith(HttpStatusCode.OK, PlansBody)
            .RespondWith(HttpStatusCode.NotFound, "{}") // subscription lookup
            .RespondWith(HttpStatusCode.NotFound, "{}") // customer lookup
            .RespondWith(HttpStatusCode.Created, CustomerBody)
            .RespondWith(HttpStatusCode.Created, SubscriptionBody);
        var service = CreateService(handler);

        var details = await service.SubscribeAsync(new SubscribeRequest(Owner, "eshop-pro"));

        Assert.Equal(99, details.Id);
        Assert.Equal("active", details.State);
        Assert.Equal("eshop-pro", details.PlanHandle);
        Assert.Equal(29900, details.PriceInCents);
        Assert.Equal("remittance", details.PaymentCollectionMethod);
        Assert.NotNull(details.NextBillingDate);

        Assert.Equal(5, handler.Requests.Count);
        Assert.Equal("/subscriptions/lookup.json", handler.Requests[1].Uri.AbsolutePath);
        Assert.Equal("/customers/lookup.json", handler.Requests[2].Uri.AbsolutePath);
        Assert.Equal(HttpMethod.Post, handler.Requests[3].Method);
        Assert.Equal("/customers.json", handler.Requests[3].Uri.AbsolutePath);
        Assert.Equal(HttpMethod.Post, handler.Requests[4].Method);

        using var subscriptionRequest = JsonDocument.Parse(handler.Requests[4].Body!);
        var subscription = subscriptionRequest.RootElement.GetProperty("subscription");
        Assert.Equal("eshop-pro", subscription.GetProperty("product_handle").GetString());
        Assert.Equal(42, subscription.GetProperty("customer_id").GetInt64());
        Assert.Equal("eshoponweb:user:abc:subscription:eshop-pro", subscription.GetProperty("reference").GetString());
        Assert.Equal("remittance", subscription.GetProperty("payment_collection_method").GetString());
        Assert.True(subscriptionRequest.RootElement.TryGetProperty("uniqueness_token", out _));
    }

    [Fact]
    public async Task Subscribe_WhenSubscriptionAlreadyExists_ReusesItWithoutCreatingAnother()
    {
        var handler = new StubHttpMessageHandler()
            .RespondWith(HttpStatusCode.OK, PlansBody)
            .RespondWith(HttpStatusCode.OK, SubscriptionBody);
        var service = CreateService(handler);

        var details = await service.SubscribeAsync(new SubscribeRequest(Owner, "eshop-pro"));

        Assert.Equal(99, details.Id);
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
    }

    [Fact]
    public async Task Subscribe_WhenDuplicateTokenConflicts_RecoversByReferenceLookup()
    {
        var handler = new StubHttpMessageHandler()
            .RespondWith(HttpStatusCode.OK, PlansBody)
            .RespondWith(HttpStatusCode.NotFound, "{}") // subscription lookup
            .RespondWith(HttpStatusCode.NotFound, "{}") // customer lookup
            .RespondWith(HttpStatusCode.Conflict, """{"errors":["DuplicatePrevention::DuplicateSubmissionError"]}""")
            .RespondWith(HttpStatusCode.OK, CustomerBody)
            .RespondWith(HttpStatusCode.Conflict, """{"errors":["DuplicatePrevention::DuplicateSubmissionError"]}""")
            .RespondWith(HttpStatusCode.OK, SubscriptionBody);
        var service = CreateService(handler);

        var details = await service.SubscribeAsync(new SubscribeRequest(Owner, "eshop-pro"));

        Assert.Equal(99, details.Id);
        Assert.Equal(7, handler.Requests.Count);
        Assert.Equal("/subscriptions/lookup.json", handler.Requests[6].Uri.AbsolutePath);
    }

    [Fact]
    public async Task Subscribe_WhenReferenceAlreadyTaken_RecoversFromUnprocessableResponse()
    {
        var handler = new StubHttpMessageHandler()
            .RespondWith(HttpStatusCode.OK, PlansBody)
            .RespondWith(HttpStatusCode.NotFound, "{}") // subscription lookup
            .RespondWith(HttpStatusCode.NotFound, "{}") // customer lookup
            .RespondWith(HttpStatusCode.Created, CustomerBody)
            .RespondWith(HttpStatusCode.UnprocessableEntity, """{"errors":["Reference: must be unique - that value has been taken."]}""")
            .RespondWith(HttpStatusCode.OK, SubscriptionBody);
        var service = CreateService(handler);

        var details = await service.SubscribeAsync(new SubscribeRequest(Owner, "eshop-pro"));

        Assert.Equal(99, details.Id);
        Assert.Equal(6, handler.Requests.Count);
    }

    [Fact]
    public async Task Subscribe_WhenCustomerReferenceAlreadyTaken_RecoversFromUnprocessableResponse()
    {
        var handler = new StubHttpMessageHandler()
            .RespondWith(HttpStatusCode.OK, PlansBody)
            .RespondWith(HttpStatusCode.NotFound, "{}") // subscription lookup
            .RespondWith(HttpStatusCode.NotFound, "{}") // customer lookup
            .RespondWith(HttpStatusCode.UnprocessableEntity, """{"errors":["Reference: must be unique"]}""")
            .RespondWith(HttpStatusCode.OK, CustomerBody)
            .RespondWith(HttpStatusCode.Created, SubscriptionBody);
        var service = CreateService(handler);

        var details = await service.SubscribeAsync(new SubscribeRequest(Owner, "eshop-pro"));

        Assert.Equal(99, details.Id);
        Assert.Equal(6, handler.Requests.Count);
    }

    [Fact]
    public async Task Subscribe_RejectsPlanOutsideConfiguredFamily()
    {
        var handler = new StubHttpMessageHandler().RespondWith(HttpStatusCode.OK, PlansBody);
        var service = CreateService(handler);

        await Assert.ThrowsAsync<MaxioApiException>(
            () => service.SubscribeAsync(new SubscribeRequest(Owner, "someone-elses-plan")));

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task GetSubscriptions_WhenNoMaxioCustomer_ReturnsEmptyList()
    {
        var handler = new StubHttpMessageHandler()
            .RespondWith(HttpStatusCode.NotFound, "{}");
        var service = CreateService(handler);

        var subscriptions = await service.GetSubscriptionsAsync(Owner);

        Assert.Empty(subscriptions);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task GetSubscriptions_MapsWrappedSubscriptionItems()
    {
        var handler = new StubHttpMessageHandler()
            .RespondWith(HttpStatusCode.OK, CustomerBody)
            .RespondWith(HttpStatusCode.OK, $"[{SubscriptionBody}]");
        var service = CreateService(handler);

        var subscriptions = await service.GetSubscriptionsAsync(Owner);

        var subscription = Assert.Single(subscriptions);
        Assert.Equal(99, subscription.Id);
        Assert.Contains("customer_id=42", handler.Requests[1].Uri.ToString());
    }

    [Fact]
    public async Task BaseUrlOverride_IsUsedAsApiBase()
    {
        var handler = new StubHttpMessageHandler().RespondWith(HttpStatusCode.OK, "[]");
        var service = CreateService(handler, "https://maxio.example.test/root/");

        await service.GetPlansAsync();

        Assert.StartsWith("https://maxio.example.test/root/product_families/", handler.Requests[0].Uri.ToString());
    }

    private static MaxioBillingService CreateService(StubHttpMessageHandler handler, string? baseUrl = null)
    {
        var settings = new MaxioSettings
        {
            ApiKey = "not-a-real-key",
            Subdomain = "test-site",
            ProductFamilyHandle = "eshop-subscribe",
            BaseUrl = baseUrl
        };

        return new MaxioBillingService(
            new HttpClient(handler),
            Options.Create(settings),
            NullLogger<MaxioBillingService>.Instance);
    }
}
