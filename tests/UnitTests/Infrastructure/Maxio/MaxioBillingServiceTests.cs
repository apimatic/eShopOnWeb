using System;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

/// <summary>
/// Covers the Maxio billing integration against a stubbed transport, so the behaviour that is
/// awkward to reproduce against a live sandbox (notably first-time customer creation, and the
/// empty-bodied 404 Maxio returns for an unknown reference) is verified deterministically.
/// </summary>
public class MaxioBillingServiceTests
{
    private const string BaseUrl = "https://example.chargify.com";

    private const string ProPlanJson = """
        {"product":{"id":7130993,"name":"Pro Plan","handle":"eshop-pro","price_in_cents":29900,
         "interval":1,"interval_unit":"month","require_credit_card":false,"taxable":false,
         "archived_at":null}}
        """;

    private const string BasicPlanJson = """
        {"product":{"id":7130994,"name":"Basic Plan","handle":"basic-plan","price_in_cents":2900,
         "interval":1,"interval_unit":"month","require_credit_card":false,"taxable":false,
         "archived_at":null}}
        """;

    private static BillingCustomer Customer(string reference = "shopper@example.com") => new()
    {
        Reference = reference,
        Email = reference,
        FirstName = "shopper",
        LastName = "Customer"
    };

    [Fact]
    public async Task GetPlansAsync_maps_the_configured_product_family()
    {
        var handler = new FakeHandler();
        handler.EnqueueJson(HttpStatusCode.OK, $"[{ProPlanJson},{BasicPlanJson}]");

        var service = CreateService(handler, out _);

        var plans = await service.GetPlansAsync();

        Assert.Equal(2, plans.Count);
        // Ordered by handle so the list is stable between calls.
        Assert.Equal("basic-plan", plans[0].Handle);
        Assert.Equal("eshop-pro", plans[1].Handle);
        Assert.Equal("Pro Plan", plans[1].Name);
        Assert.Equal(29900, plans[1].PriceInCents);
        Assert.Equal(299m, plans[1].Price);
        Assert.Equal(1, plans[1].Interval);
        Assert.Equal("month", plans[1].IntervalUnit);
    }

    [Fact]
    public async Task GetPlansAsync_reads_the_family_by_handle_not_by_numeric_id()
    {
        var handler = new FakeHandler();
        handler.EnqueueJson(HttpStatusCode.OK, "[]");

        var service = CreateService(handler, out _);

        await service.GetPlansAsync();

        var request = Assert.Single(handler.Requests);
        Assert.Equal("/product_families/handle:test-family/products.json", request.RequestUri!.AbsolutePath);
        Assert.Contains("per_page=", request.RequestUri!.Query);
    }

    [Fact]
    public async Task SubscribeAsync_creates_the_customer_when_the_reference_is_unknown()
    {
        var handler = new FakeHandler();
        handler.EnqueueJson(HttpStatusCode.OK, $"[{ProPlanJson}]");           // list plans
        handler.EnqueueRaw(HttpStatusCode.NotFound, string.Empty);            // lookup: not found
        handler.EnqueueJson(HttpStatusCode.Created, CustomerJson(5001));      // create customer
        handler.EnqueueJson(HttpStatusCode.OK, "[]");                         // existing subscriptions
        handler.EnqueueJson(HttpStatusCode.Created, SubscriptionJson(9001));  // create subscription

        var service = CreateService(handler, out _);

        var subscription = await service.SubscribeAsync(Customer(), "eshop-pro");

        Assert.Equal(9001, subscription.Id);
        Assert.Equal("active", subscription.State);
        Assert.Equal("eshop-pro", subscription.PlanHandle);

        var createCustomer = handler.Requests.Single(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/customers.json");
        var body = JsonDocument.Parse(handler.Bodies[handler.Requests.IndexOf(createCustomer)]).RootElement;
        var customer = body.GetProperty("customer");

        Assert.Equal("shopper@example.com", customer.GetProperty("reference").GetString());
        Assert.Equal("shopper@example.com", customer.GetProperty("email").GetString());
        Assert.Equal("shopper", customer.GetProperty("first_name").GetString());
        Assert.Equal("Customer", customer.GetProperty("last_name").GetString());
    }

    [Fact]
    public async Task SubscribeAsync_reuses_an_existing_customer_and_does_not_create_one()
    {
        var handler = new FakeHandler();
        handler.EnqueueJson(HttpStatusCode.OK, $"[{ProPlanJson}]");                    // list plans
        handler.EnqueueJson(HttpStatusCode.OK, CustomerJson(5001));                    // lookup: found
        handler.EnqueueJson(HttpStatusCode.OK, "[]");                                  // existing subscriptions
        handler.EnqueueJson(HttpStatusCode.Created, SubscriptionJson(9002));           // create subscription

        var service = CreateService(handler, out _);

        await service.SubscribeAsync(Customer(), "eshop-pro");

        Assert.DoesNotContain(
            handler.Requests,
            r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/customers.json");
    }

    [Fact]
    public async Task SubscribeAsync_returns_the_existing_enrolment_instead_of_creating_a_duplicate()
    {
        var existing = SubscriptionJson(9003, handle: "eshop-pro", state: "active");

        var handler = new FakeHandler();
        handler.EnqueueJson(HttpStatusCode.OK, $"[{ProPlanJson}]");   // list plans
        handler.EnqueueJson(HttpStatusCode.OK, CustomerJson(5001));   // lookup: found
        handler.EnqueueJson(HttpStatusCode.OK, $"[{existing}]");      // already subscribed

        var service = CreateService(handler, out _);

        var subscription = await service.SubscribeAsync(Customer(), "eshop-pro");

        Assert.Equal(9003, subscription.Id);
        Assert.True(subscription.IsActive);
        Assert.DoesNotContain(
            handler.Requests,
            r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/subscriptions.json");
    }

    [Fact]
    public async Task SubscribeAsync_treats_a_canceled_subscription_as_not_existing()
    {
        var canceled = SubscriptionJson(9004, handle: "eshop-pro", state: "canceled");

        var handler = new FakeHandler();
        handler.EnqueueJson(HttpStatusCode.OK, $"[{ProPlanJson}]");        // list plans
        handler.EnqueueJson(HttpStatusCode.OK, CustomerJson(5001));        // lookup: found
        handler.EnqueueJson(HttpStatusCode.OK, $"[{canceled}]");           // only a canceled one
        handler.EnqueueJson(HttpStatusCode.Created, SubscriptionJson(9005)); // re-enrol

        var service = CreateService(handler, out _);

        var subscription = await service.SubscribeAsync(Customer(), "eshop-pro");

        Assert.Equal(9005, subscription.Id);
    }

    [Fact]
    public async Task SubscribeAsync_falls_back_to_the_first_plan_when_none_is_named()
    {
        var handler = new FakeHandler();
        handler.EnqueueJson(HttpStatusCode.OK, $"[{ProPlanJson},{BasicPlanJson}]"); // list plans
        handler.EnqueueJson(HttpStatusCode.OK, CustomerJson(5001));                 // lookup: found
        handler.EnqueueJson(HttpStatusCode.OK, "[]");                               // existing subscriptions
        handler.EnqueueJson(HttpStatusCode.Created, SubscriptionJson(9006, handle: "basic-plan"));

        var service = CreateService(handler, out _);

        var subscription = await service.SubscribeAsync(Customer(), planHandle: null);

        Assert.Equal("basic-plan", subscription.PlanHandle);
    }

    [Fact]
    public async Task SubscribeAsync_rejects_a_plan_the_catalog_does_not_offer()
    {
        var handler = new FakeHandler();
        handler.EnqueueJson(HttpStatusCode.OK, $"[{ProPlanJson}]");

        var service = CreateService(handler, out _);

        var exception = await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(
            () => service.SubscribeAsync(Customer(), "no-such-plan"));

        Assert.Contains("no-such-plan", exception.Message);
        Assert.DoesNotContain(
            handler.Requests,
            r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task SubscribeAsync_recovers_when_a_concurrent_request_won_the_customer_race()
    {
        var handler = new FakeHandler();
        handler.EnqueueJson(HttpStatusCode.OK, $"[{ProPlanJson}]");                       // list plans
        handler.EnqueueRaw(HttpStatusCode.NotFound, string.Empty);                        // lookup: not found
        handler.EnqueueJson(HttpStatusCode.UnprocessableEntity, """{"errors":["Reference: must be unique"]}""");
        handler.EnqueueJson(HttpStatusCode.OK, CustomerJson(5001));                       // re-read: now it exists
        handler.EnqueueJson(HttpStatusCode.OK, "[]");                                     // existing subscriptions
        handler.EnqueueJson(HttpStatusCode.Created, SubscriptionJson(9007));              // create subscription

        var service = CreateService(handler, out _);

        var subscription = await service.SubscribeAsync(Customer(), "eshop-pro");

        Assert.Equal(9007, subscription.Id);
    }

    [Fact]
    public async Task GetSubscriptionsAsync_returns_empty_when_the_shopper_has_no_customer_yet()
    {
        var handler = new FakeHandler();
        handler.EnqueueRaw(HttpStatusCode.NotFound, string.Empty);

        var service = CreateService(handler, out _);

        var subscriptions = await service.GetSubscriptionsAsync(Customer());

        Assert.Empty(subscriptions);
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task GetSubscriptionsAsync_reads_the_customer_subscriptions()
    {
        var handler = new FakeHandler();
        handler.EnqueueJson(HttpStatusCode.OK, CustomerJson(5001));
        handler.EnqueueJson(HttpStatusCode.OK, $"[{SubscriptionJson(9008)},{SubscriptionJson(9009, handle: "basic-plan")}]");

        var service = CreateService(handler, out _);

        var subscriptions = await service.GetSubscriptionsAsync(Customer());

        Assert.Equal(2, subscriptions.Count);
        var request = handler.Requests.Last();
        Assert.Equal("/customers/5001/subscriptions.json", request.RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task A_missing_api_key_is_reported_rather_than_silently_calling_an_unauthenticated_api()
    {
        var handler = new FakeHandler();
        var service = CreateService(handler, out _, apiKey: null);

        var exception = await Assert.ThrowsAsync<BillingException>(() => service.GetPlansAsync());

        Assert.Contains("Maxio:ApiKey", exception.Message);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task The_base_url_override_is_used_verbatim_instead_of_the_subdomain()
    {
        var handler = new FakeHandler();
        handler.EnqueueJson(HttpStatusCode.OK, "[]");

        var service = CreateService(handler, out _, baseUrl: "https://billing.example.test/api");

        await service.GetPlansAsync();

        Assert.Equal("https://billing.example.test", handler.Requests.Single().RequestUri!.GetLeftPart(UriPartial.Authority));
    }

    [Fact]
    public async Task The_base_address_is_derived_from_the_subdomain_when_no_override_is_set()
    {
        var handler = new FakeHandler();
        handler.EnqueueJson(HttpStatusCode.OK, "[]");

        var service = CreateService(handler, out _, baseUrl: null, subdomain: "example-site");

        await service.GetPlansAsync();

        Assert.Equal("https://example-site.chargify.com", handler.Requests.Single().RequestUri!.GetLeftPart(UriPartial.Authority));
    }

    [Fact]
    public async Task Upstream_failures_surface_the_billing_system_message()
    {
        var handler = new FakeHandler();
        handler.EnqueueJson(HttpStatusCode.OK, $"[{ProPlanJson}]");
        handler.EnqueueRaw(HttpStatusCode.NotFound, string.Empty);
        handler.EnqueueJson(HttpStatusCode.Created, CustomerJson(5001));
        handler.EnqueueJson(HttpStatusCode.OK, "[]");
        handler.EnqueueJson(HttpStatusCode.UnprocessableEntity, """{"errors":["No payment method was on file"]}""");

        var service = CreateService(handler, out _);

        // MaxioApiException derives from BillingException but is an implementation detail of the
        // transport, so the test asserts on the public base type.
        var exception = await Assert.ThrowsAnyAsync<BillingException>(() => service.SubscribeAsync(Customer(), "eshop-pro"));

        Assert.Contains("No payment method was on file", exception.Message);
    }

    private static MaxioBillingService CreateService(
        FakeHandler handler,
        out IAppLogger<MaxioBillingService> logger,
        string? apiKey = "test-key",
        string? baseUrl = BaseUrl,
        string? subdomain = null)
    {
        logger = Substitute.For<IAppLogger<MaxioBillingService>>();

        var services = new ServiceCollection();
        services.AddHttpClient(MaxioOptions.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => handler);

        var provider = services.BuildServiceProvider();
        var httpClientFactory = provider.GetRequiredService<IHttpClientFactory>();

        var options = Options.Create(new MaxioOptions
        {
            ApiKey = apiKey,
            Subdomain = subdomain,
            ProductFamilyHandle = "test-family",
            BaseUrl = baseUrl
        });

        return new MaxioBillingService(httpClientFactory, options, logger);
    }

    private static string CustomerJson(long id, string reference = "shopper@example.com") => $$$"""
        {"customer":{"id":{{{id}}},"reference":"{{{reference}}}","email":"{{{reference}}}","first_name":"shopper","last_name":"Customer"}}
        """;

    private static string SubscriptionJson(long id, string handle = "eshop-pro", string state = "active") => $$$$"""
        {"subscription":{"id":{{{{id}}}},"state":"{{{{state}}}}","product_price_in_cents":29900,"currency":"USD",
         "current_period_started_at":"2026-12-22T00:00:00Z","current_period_ends_at":"2027-01-22T00:00:00Z",
         "next_assessment_at":"2027-01-22T00:00:00Z","created_at":"2026-12-22T00:00:00Z",
         "cancel_at_end_of_period":false,
         "product":{"id":7130993,"name":"Pro Plan","handle":"{{{{handle}}}}","price_in_cents":29900,"interval":1,"interval_unit":"month"},
         "customer":{"id":5001,"reference":"shopper@example.com"}}}
        """;

    /// <summary>
    /// Stands in for the transport: replays queued responses and records what was sent.
    /// </summary>
    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses = new();

        public List<HttpRequestMessage> Requests { get; } = new();

        public List<string> Bodies { get; } = new();

        public void EnqueueJson(HttpStatusCode status, string body) => EnqueueRaw(status, body);

        public void EnqueueRaw(HttpStatusCode status, string body) => _responses.Enqueue((status, body));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken));

            if (_responses.Count == 0)
            {
                throw new InvalidOperationException($"No stubbed response for {request.Method} {request.RequestUri}");
            }

            var (status, body) = _responses.Dequeue();

            return new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }
    }
}