using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingGatewayTests
{
    private const string ApiKey = "test-api-key";

    private readonly StubHttpMessageHandler _http = new();
    private readonly MaxioOptions _options = new()
    {
        ApiKey = ApiKey,
        Subdomain = "acme",
        ProductFamilyHandle = "eshop-plans",
        PlanCacheSeconds = 0
    };

    private MaxioBillingGateway CreateGateway(MaxioRequestGate? gate = null)
    {
        var monitor = Substitute.For<IOptionsMonitor<MaxioOptions>>();
        monitor.CurrentValue.Returns(_options);
        return new MaxioBillingGateway(new HttpClient(_http), monitor, gate ?? new MaxioRequestGate(Options.Create(_options)),
            new MemoryCache(new MemoryCacheOptions()), NullLogger<MaxioBillingGateway>.Instance);
    }

    private static string Product(long id, string handle, long price, string family = "eshop-plans", bool archived = false, bool requireCard = false) =>
        "{\"product\":" + ProductBody(id, handle, price, family, archived, requireCard) + "}";

    private static string ProductBody(long id, string handle, long price, string family = "eshop-plans", bool archived = false, bool requireCard = false) =>
        $$"""
        {"id":{{id}},"name":"{{handle}} name","handle":"{{handle}}","description":"","price_in_cents":{{price}},
        "interval":1,"interval_unit":"month","initial_charge_in_cents":null,"trial_price_in_cents":null,"trial_interval":null,
        "trial_interval_unit":"month","archived_at":{{(archived ? "\"2026-01-01T00:00:00-05:00\"" : "null")}},
        "require_credit_card":{{(requireCard ? "true" : "false")}},"some_future_field":{"x":1},
        "product_family":{"id":9,"name":"Family","handle":"{{family}}" } }
        """;

    private static string Subscription(long id, string state, string productHandle, string family = "eshop-plans") =>
        $$"""
        {"subscription":{"id":{{id}},"state":"{{state}}","product_price_in_cents":29900,"currency":"USD",
        "next_assessment_at":"2027-01-23T15:39:23+05:00","current_period_started_at":"2026-12-23T15:39:23+05:00",
        "current_period_ends_at":"2027-01-23T15:39:23+05:00","activated_at":"2026-12-23T15:39:24+05:00",
        "created_at":"2026-12-23T15:39:23+05:00","canceled_at":null,"payment_collection_method":"remittance",
        "customer":{"id":501,"reference":"eshop-buyer-a@b.c","email":"a@b.c"},
        "product":{{ProductBody(7, productHandle, 31900, family)}} } }
        """;

    [Fact]
    public async Task AuthenticatesWithApiKeyAsBasicUserNameAndAsksForJson()
    {
        _http.Respond(HttpStatusCode.OK, "[]");

        await CreateGateway().ListPlansAsync();

        var request = Assert.Single(_http.Requests);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(ApiKey + ":x")), request.Authorization);
        Assert.Equal("application/json", request.Accept);
    }

    [Fact]
    public async Task ListsPlansOfConfiguredFamilyByHandleOnDerivedSiteAddress()
    {
        _http.Respond(HttpStatusCode.OK, $"[{Product(1, "pro", 29900)},{Product(2, "basic", 2900, requireCard: true)},{Product(3, "retired", 100, archived: true)}]");

        var plans = await CreateGateway().ListPlansAsync();

        Assert.Equal("https://acme.chargify.com/product_families/handle:eshop-plans/products.json?page=1&per_page=200",
            Assert.Single(_http.Requests).Uri.AbsoluteUri);
        Assert.Equal(new[] { "pro", "basic" }, plans.Select(p => p.Handle));
        var pro = plans[0];
        Assert.Equal(1, pro.Id);
        Assert.Equal("pro name", pro.Name);
        Assert.Null(pro.Description);
        Assert.Equal(29900, pro.PriceInCents);
        Assert.Equal(1, pro.Interval);
        Assert.Equal("month", pro.IntervalUnit);
        Assert.Null(pro.TrialInterval);
        Assert.Null(pro.TrialIntervalUnit);
        Assert.False(pro.RequiresPaymentMethod);
        Assert.True(plans[1].RequiresPaymentMethod);
    }

    [Theory]
    [InlineData("http://localhost:5999", "http://localhost:5999/customers/lookup.json?reference=r1")]
    [InlineData("http://localhost:5999/", "http://localhost:5999/customers/lookup.json?reference=r1")]
    [InlineData("https://connector.api.maxio.test/api/v1/billing", "https://connector.api.maxio.test/api/v1/billing/customers/lookup.json?reference=r1")]
    public async Task UsesBaseUrlOverrideVerbatimAsBaseAddress(string baseUrl, string expectedUrl)
    {
        _options.BaseUrl = baseUrl;
        _http.Respond(HttpStatusCode.NotFound);

        await CreateGateway().FindCustomerByReferenceAsync("r1");

        Assert.Equal(expectedUrl, Assert.Single(_http.Requests).Uri.AbsoluteUri);
    }

    [Fact]
    public async Task UsesEuAddressForEuEnvironment()
    {
        _options.Environment = "EU";
        _http.Respond(HttpStatusCode.NotFound);

        await CreateGateway().FindCustomerByReferenceAsync("r1");

        Assert.Equal("acme.ebilling.maxio.com", Assert.Single(_http.Requests).Uri.Host);
    }

    [Fact]
    public async Task ReadsEveryPageOfPlans()
    {
        var fullPage = string.Join(",", Enumerable.Range(1, 200).Select(i => Product(i, $"plan-{i}", i)));
        _http.Respond(HttpStatusCode.OK, $"[{fullPage}]")
             .Respond(HttpStatusCode.OK, $"[{Product(201, "plan-201", 201)}]");

        var plans = await CreateGateway().ListPlansAsync();

        Assert.Equal(201, plans.Count);
        Assert.EndsWith("page=2&per_page=200", _http.Requests[1].Uri.Query);
    }

    [Fact]
    public async Task CachesPlansWhenEnabled()
    {
        _options.PlanCacheSeconds = 60;
        _http.Respond(HttpStatusCode.OK, $"[{Product(1, "pro", 29900)}]");
        var gateway = CreateGateway();

        await gateway.ListPlansAsync();
        var plans = await gateway.ListPlansAsync();

        Assert.Single(plans);
        Assert.Single(_http.Requests);
    }

    [Fact]
    public async Task ReportsMisconfigurationWhenProductFamilyDoesNotExist()
    {
        _http.Respond(HttpStatusCode.NotFound);

        var ex = await Assert.ThrowsAsync<BillingException>(() => CreateGateway().ListPlansAsync());

        Assert.Equal(BillingErrorKind.NotConfigured, ex.Kind);
    }

    [Fact]
    public async Task FindCustomerReturnsNullWhenReferenceIsUnknown()
    {
        _http.Respond(HttpStatusCode.NotFound);

        Assert.Null(await CreateGateway().FindCustomerByReferenceAsync("eshop-buyer-a+b@example.com"));

        Assert.Equal("https://acme.chargify.com/customers/lookup.json?reference=eshop-buyer-a%2Bb%40example.com",
            Assert.Single(_http.Requests).Uri.AbsoluteUri);
    }

    [Fact]
    public async Task FindCustomerReturnsCustomerEvenWhenIdIsSentAsString()
    {
        _http.Respond(HttpStatusCode.OK, """{"customer":{"id":"501","reference":"r1","email":"a@b.c","first_name":"A"}}""");

        var customer = await CreateGateway().FindCustomerByReferenceAsync("r1");

        Assert.Equal(501, customer!.Id);
        Assert.Equal("r1", customer.Reference);
        Assert.Equal("a@b.c", customer.Email);
    }

    [Fact]
    public async Task CreatesCustomerWithReference()
    {
        _http.Respond(HttpStatusCode.Created, """{"customer":{"id":501,"reference":"r1","email":"a@b.c"}}""");

        var customer = await CreateGateway().CreateCustomerAsync(new NewBillingCustomer("r1", "a@b.c", "Ada", "Lovelace"));

        var request = Assert.Single(_http.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://acme.chargify.com/customers.json", request.Uri.AbsoluteUri);
        using var body = JsonDocument.Parse(request.Body!);
        var sent = body.RootElement.GetProperty("customer");
        Assert.Equal("Ada", sent.GetProperty("first_name").GetString());
        Assert.Equal("Lovelace", sent.GetProperty("last_name").GetString());
        Assert.Equal("a@b.c", sent.GetProperty("email").GetString());
        Assert.Equal("r1", sent.GetProperty("reference").GetString());
        Assert.Equal(501, customer.Id);
    }

    [Fact]
    public async Task CreatesSubscriptionByHandleForCustomerWithUniquenessToken()
    {
        _http.Respond(HttpStatusCode.Created, Subscription(9001, "active", "pro"));

        var subscription = await CreateGateway().CreateSubscriptionAsync(501, "pro", "token-1");

        var request = Assert.Single(_http.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://acme.chargify.com/subscriptions.json", request.Uri.AbsoluteUri);
        using var body = JsonDocument.Parse(request.Body!);
        Assert.Equal("token-1", body.RootElement.GetProperty("uniqueness_token").GetString());
        var sent = body.RootElement.GetProperty("subscription");
        Assert.Equal("pro", sent.GetProperty("product_handle").GetString());
        Assert.Equal(501, sent.GetProperty("customer_id").GetInt64());
        Assert.Equal("remittance", sent.GetProperty("payment_collection_method").GetString());

        Assert.Equal(9001, subscription.Id);
        Assert.Equal("active", subscription.State);
        Assert.Equal(501, subscription.CustomerId);
        Assert.Equal("pro", subscription.PlanHandle);
        Assert.Equal(29900, subscription.PriceInCents); // the subscribed price, not the product's current list price
        Assert.Equal("USD", subscription.Currency);
        Assert.Equal(DateTimeOffset.Parse("2027-01-23T15:39:23+05:00"), subscription.NextBillingAt);
        Assert.False(subscription.IsEnded);
    }

    [Fact]
    public async Task OmitsPaymentCollectionMethodWhenNotConfigured()
    {
        _options.PaymentCollectionMethod = "";
        _http.Respond(HttpStatusCode.Created, Subscription(9001, "active", "pro"));

        await CreateGateway().CreateSubscriptionAsync(501, "pro", "token-1");

        using var body = JsonDocument.Parse(Assert.Single(_http.Requests).Body!);
        Assert.False(body.RootElement.GetProperty("subscription").TryGetProperty("payment_collection_method", out _));
    }

    [Fact]
    public async Task ListsOnlyCustomerSubscriptionsOfConfiguredFamily()
    {
        _http.Respond(HttpStatusCode.OK, $"[{Subscription(1, "active", "pro")},{Subscription(2, "canceled", "basic")},{Subscription(3, "active", "other", family: "another-family")}]");

        var subscriptions = await CreateGateway().ListCustomerSubscriptionsAsync(501);

        Assert.Equal("https://acme.chargify.com/customers/501/subscriptions.json", Assert.Single(_http.Requests).Uri.AbsoluteUri);
        Assert.Equal(new long[] { 1, 2 }, subscriptions.Select(s => s.Id));
        Assert.True(subscriptions[1].IsEnded);
    }

    [Fact]
    public async Task MapsDuplicateSubmissionConflict()
    {
        _http.Respond(HttpStatusCode.Conflict, """{"errors":["DuplicatePrevention::DuplicateSubmissionError"]}""");

        var ex = await Assert.ThrowsAsync<BillingException>(() => CreateGateway().CreateSubscriptionAsync(501, "pro", "token-1"));

        Assert.Equal(BillingErrorKind.DuplicateSubmission, ex.Kind);
    }

    [Theory]
    [InlineData("""{"errors":["First name: cannot be blank.","Email address: cannot be blank."]}""", "First name: cannot be blank.", "Email address: cannot be blank.")]
    [InlineData("""{"errors":{"customer":"can't be blank"}}""", "customer: can't be blank")]
    public async Task MapsValidationFailureWithProviderMessages(string body, params string[] expected)
    {
        _http.Respond(HttpStatusCode.UnprocessableEntity, body);

        var ex = await Assert.ThrowsAsync<BillingException>(() =>
            CreateGateway().CreateCustomerAsync(new NewBillingCustomer("r1", "", "", "")));

        Assert.Equal(BillingErrorKind.Rejected, ex.Kind);
        Assert.Equal(expected, ex.Details);
        Assert.Contains(expected[0], ex.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task MapsRejectedCredentialsWithoutLeakingThem(HttpStatusCode statusCode)
    {
        _http.Respond(statusCode, "HTTP Basic: Access denied.");

        var ex = await Assert.ThrowsAsync<BillingException>(() => CreateGateway().ListPlansAsync());

        Assert.Equal(BillingErrorKind.NotConfigured, ex.Kind);
        Assert.DoesNotContain(ApiKey, ex.ToString());
        Assert.Single(_http.Requests);
    }

    [Fact]
    public async Task PausesAllCallsAfterBeingThrottled()
    {
        _http.Respond(HttpStatusCode.TooManyRequests, "Your request was denied due to a usage violation.",
            r => r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(120)));
        var gateway = CreateGateway();

        var throttled = await Assert.ThrowsAsync<BillingException>(() => gateway.ListPlansAsync());
        var paused = await Assert.ThrowsAsync<BillingException>(() => gateway.FindCustomerByReferenceAsync("r1"));

        Assert.Equal(BillingErrorKind.RateLimited, throttled.Kind);
        Assert.Equal(TimeSpan.FromSeconds(120), throttled.RetryAfter);
        Assert.Equal(BillingErrorKind.RateLimited, paused.Kind);
        Assert.True(paused.RetryAfter > TimeSpan.FromSeconds(60));
        Assert.Single(_http.Requests); // nothing was sent while paused
    }

    [Fact]
    public async Task RetriesReadsOnTransientFailure()
    {
        _http.Respond(HttpStatusCode.ServiceUnavailable)
             .Respond((_, _) => throw new HttpRequestException("connection reset"))
             .Respond(HttpStatusCode.OK, $"[{Product(1, "pro", 29900)}]");

        var plans = await CreateGateway().ListPlansAsync();

        Assert.Single(plans);
        Assert.Equal(3, _http.Requests.Count);
    }

    [Fact]
    public async Task GivesUpReadAfterRepeatedTransientFailures()
    {
        _http.Respond(HttpStatusCode.BadGateway).Respond(HttpStatusCode.BadGateway).Respond(HttpStatusCode.BadGateway);

        var ex = await Assert.ThrowsAsync<BillingException>(() => CreateGateway().ListPlansAsync());

        Assert.Equal(BillingErrorKind.Unavailable, ex.Kind);
        Assert.Equal(3, _http.Requests.Count);
    }

    [Fact]
    public async Task NeverRetriesWrites()
    {
        _http.Respond(HttpStatusCode.ServiceUnavailable);

        var ex = await Assert.ThrowsAsync<BillingException>(() => CreateGateway().CreateSubscriptionAsync(501, "pro", "token-1"));

        Assert.Equal(BillingErrorKind.Unavailable, ex.Kind);
        Assert.True(ex.OutcomeUnknown);
        Assert.Single(_http.Requests);
    }

    [Fact]
    public async Task MapsTimeout()
    {
        _options.TimeoutSeconds = 1;
        _http.Respond(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var ex = await Assert.ThrowsAsync<BillingException>(() => CreateGateway().CreateSubscriptionAsync(501, "pro", "token-1"));

        Assert.Equal(BillingErrorKind.Timeout, ex.Kind);
        Assert.True(ex.OutcomeUnknown);
    }

    [Fact]
    public async Task PropagatesCallerCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        _http.Respond(async (_, cancellationToken) =>
        {
            cancellation.Cancel();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateGateway().ListPlansAsync(cancellation.Token));
    }

    [Fact]
    public async Task MapsUnreadableBody()
    {
        _http.Respond(HttpStatusCode.OK, "<html>maintenance</html>");

        var ex = await Assert.ThrowsAsync<BillingException>(() => CreateGateway().FindCustomerByReferenceAsync("r1"));

        Assert.Equal(BillingErrorKind.Unavailable, ex.Kind);
    }

    [Fact]
    public async Task ReportsNotConfiguredWithoutCallingOut()
    {
        _options.ApiKey = " ";
        _options.Subdomain = null;

        var ex = await Assert.ThrowsAsync<BillingException>(() => CreateGateway().ListPlansAsync());

        Assert.Equal(BillingErrorKind.NotConfigured, ex.Kind);
        Assert.Contains("Maxio:ApiKey", ex.Message);
        Assert.Contains("Maxio:Subdomain", ex.Message);
        Assert.Empty(_http.Requests);
    }

    [Fact]
    public async Task LimitsConcurrentCalls()
    {
        _options.MaxConcurrentRequests = 2;
        var inFlight = 0;
        var maxInFlight = 0;
        for (var i = 0; i < 6; i++)
        {
            _http.Respond(async (_, _) =>
            {
                var now = Interlocked.Increment(ref inFlight);
                InterlockedMax(ref maxInFlight, now);
                await Task.Delay(40);
                Interlocked.Decrement(ref inFlight);
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });
        }

        var gate = new MaxioRequestGate(Options.Create(_options));
        var gateway = CreateGateway(gate);

        await Task.WhenAll(Enumerable.Range(0, 6).Select(i => gateway.FindCustomerByReferenceAsync($"r{i}")));

        Assert.Equal(2, maxInFlight);

        static void InterlockedMax(ref int target, int value)
        {
            int current;
            while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
            {
            }
        }
    }
}
