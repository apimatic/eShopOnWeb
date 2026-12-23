using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing.Maxio;

public class MaxioBillingGatewayTests
{
    private const string BaseUrl = "https://maxio.test/root";

    private readonly StubHandler _handler = new();
    private readonly MaxioOptions _options = new()
    {
        ApiKey = "test-api-key",
        Subdomain = "ignored-because-base-url-is-set",
        ProductFamilyHandle = "family-x",
        BaseUrl = BaseUrl,
        MaxReadRetries = 2
    };

    private MaxioBillingGateway CreateGateway()
    {
        return new MaxioBillingGateway(new HttpClient(_handler), new StaticOptionsMonitor(_options),
            new MaxioRequestGate(Options.Create(_options)), new MemoryCache(new MemoryCacheOptions()),
            NullLogger<MaxioBillingGateway>.Instance);
    }

    private static string Product(int id, string handle, string name, long price, bool requireCard = false, string? archivedAt = null) =>
        JsonSerializer.Serialize(new
        {
            product = new
            {
                id,
                handle,
                name,
                description = name + " description",
                price_in_cents = price,
                interval = 1,
                interval_unit = "month",
                trial_interval = (int?)null,
                initial_charge_in_cents = (long?)null,
                require_credit_card = requireCard,
                archived_at = archivedAt
            }
        });

    private const string SubscriptionJson = """
        {"subscription":{"id":95860889,"state":"active","product_price_in_cents":29900,"currency":"USD",
          "next_assessment_at":"2027-01-23T21:00:47+05:00","current_period_started_at":"2026-12-23T21:00:47+05:00",
          "current_period_ends_at":"2027-01-23T21:00:47+05:00","activated_at":"2026-12-23T21:00:48+05:00",
          "created_at":"2026-12-23T21:00:47+05:00","canceled_at":null,"some_new_attribute":{"nested":true},
          "customer":{"id":1,"reference":"demouser@microsoft.com"},
          "product":{"id":7130999,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month"}}}
        """;

    [Fact]
    public async Task ListsPlansOfTheConfiguredFamilyByHandle()
    {
        _handler.Enqueue(HttpStatusCode.OK, $"[{Product(2, "eshop-pro", "Pro Plan", 29900)},{Product(1, "basic-plan", "Basic Plan", 2900, requireCard: true)}]");

        var plans = await CreateGateway().ListPlansAsync();

        var request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal($"{BaseUrl}/product_families/handle:family-x/products.json?page=1&per_page=200", request.Url);
        Assert.Equal(new[] { "basic-plan", "eshop-pro" }, plans.Select(p => p.Handle));
        var pro = plans[1];
        Assert.Equal("Pro Plan", pro.Name);
        Assert.Equal(29900, pro.PriceInCents);
        Assert.Equal(1, pro.Interval);
        Assert.Equal("month", pro.IntervalUnit);
        Assert.Null(pro.TrialInterval);
        Assert.Null(pro.SetupFeeInCents);
        Assert.False(pro.RequiresPaymentMethod);
        Assert.True(plans[0].RequiresPaymentMethod);
    }

    [Fact]
    public async Task AuthenticatesWithApiKeyAsBasicUserNameAndAsksForJson()
    {
        _handler.Enqueue(HttpStatusCode.OK, "[]");

        await CreateGateway().ListPlansAsync();

        var request = Assert.Single(_handler.Requests);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-api-key:x")), request.Authorization);
        Assert.Equal("application/json", request.Accept);
    }

    [Fact]
    public async Task DerivesTheApiAddressFromSubdomainWhenNoBaseUrlIsSet()
    {
        _options.BaseUrl = "  ";
        _options.Subdomain = "acme";
        _handler.Enqueue(HttpStatusCode.OK, "[]");

        await CreateGateway().ListPlansAsync();

        Assert.StartsWith("https://acme.chargify.com/product_families/handle:family-x/products.json", Assert.Single(_handler.Requests).Url);
    }

    [Fact]
    public async Task LeavesOutArchivedProductsAndProductsWithoutHandle()
    {
        _handler.Enqueue(HttpStatusCode.OK,
            $"[{Product(1, "live", "Live", 100)},{Product(2, "gone", "Gone", 100, archivedAt: "2026-01-01T00:00:00Z")},{Product(3, "", "No handle", 100)}]");

        var plans = await CreateGateway().ListPlansAsync();

        Assert.Equal("live", Assert.Single(plans).Handle);
    }

    [Fact]
    public async Task ReadsEveryPageOfTheCatalog()
    {
        var fullPage = string.Join(",", Enumerable.Range(1, MaxioBillingGateway.PageSize).Select(i => Product(i, $"plan-{i}", $"Plan {i}", i)));
        _handler.Enqueue(HttpStatusCode.OK, $"[{fullPage}]");
        _handler.Enqueue(HttpStatusCode.OK, $"[{Product(9999, "last", "Last", 5)}]");

        var plans = await CreateGateway().ListPlansAsync();

        Assert.Equal(MaxioBillingGateway.PageSize + 1, plans.Count);
        Assert.Equal(2, _handler.Requests.Count);
        Assert.EndsWith("?page=2&per_page=200", _handler.Requests[1].Url);
    }

    [Fact]
    public async Task StopsPagingWhenAnEndpointIgnoresPagingAndRepeatsItself()
    {
        var fullPage = string.Join(",", Enumerable.Range(1, MaxioBillingGateway.PageSize).Select(i => Product(i, $"plan-{i}", $"Plan {i}", i)));
        _handler.Enqueue(HttpStatusCode.OK, $"[{fullPage}]");
        _handler.Enqueue(HttpStatusCode.OK, $"[{fullPage}]");

        var plans = await CreateGateway().ListPlansAsync();

        Assert.Equal(MaxioBillingGateway.PageSize, plans.Count);
        Assert.Equal(2, _handler.Requests.Count);
    }

    [Fact]
    public async Task CachesTheCatalogBriefly()
    {
        _options.PlanCacheSeconds = 60;
        _handler.Enqueue(HttpStatusCode.OK, $"[{Product(1, "basic-plan", "Basic Plan", 2900)}]");
        var gateway = CreateGateway();

        await gateway.ListPlansAsync();
        await gateway.ListPlansAsync();

        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task DoesNotCacheTheCatalogWhenCachingIsDisabled()
    {
        _options.PlanCacheSeconds = 0;
        _handler.Enqueue(HttpStatusCode.OK, "[]");
        _handler.Enqueue(HttpStatusCode.OK, "[]");
        var gateway = CreateGateway();

        await gateway.ListPlansAsync();
        await gateway.ListPlansAsync();

        Assert.Equal(2, _handler.Requests.Count);
    }

    [Fact]
    public async Task ReportsMisconfigurationWhenTheProductFamilyDoesNotExist()
    {
        _handler.Enqueue(HttpStatusCode.NotFound, "");

        await Assert.ThrowsAsync<BillingNotConfiguredException>(() => CreateGateway().ListPlansAsync());
    }

    [Fact]
    public async Task FindsCustomerByUrlEncodedReference()
    {
        _handler.Enqueue(HttpStatusCode.OK, """{"customer":{"id":42,"reference":"demo user+1@microsoft.com","email":"demo@microsoft.com"}}""");

        var customer = await CreateGateway().FindCustomerByReferenceAsync("demo user+1@microsoft.com");

        Assert.Equal($"{BaseUrl}/customers/lookup.json?reference=demo%20user%2B1%40microsoft.com", Assert.Single(_handler.Requests).Url);
        Assert.Equal("42", customer!.Id);
        Assert.Equal("demo user+1@microsoft.com", customer.Reference);
    }

    [Fact]
    public async Task ReturnsNullWhenNoCustomerCarriesTheReference()
    {
        _handler.Enqueue(HttpStatusCode.NotFound, "");

        Assert.Null(await CreateGateway().FindCustomerByReferenceAsync("nobody"));
        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task AcceptsIdentifiersSentAsStrings()
    {
        _handler.Enqueue(HttpStatusCode.OK, """{"customer":{"id":"cus_abc","reference":"r","email":"e@example.com"}}""");

        var customer = await CreateGateway().FindCustomerByReferenceAsync("r");

        Assert.Equal("cus_abc", customer!.Id);
    }

    [Fact]
    public async Task CreatesCustomerWithReference()
    {
        _handler.Enqueue(HttpStatusCode.Created, """{"customer":{"id":7,"reference":"demouser@microsoft.com","email":"demouser@microsoft.com"}}""");

        var customer = await CreateGateway().CreateCustomerAsync(
            new("demouser@microsoft.com", "demouser@microsoft.com", "Demo", "User"));

        var request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal($"{BaseUrl}/customers.json", request.Url);
        Assert.Equal("application/json", request.ContentType);
        using var body = JsonDocument.Parse(request.Body!);
        var sent = body.RootElement.GetProperty("customer");
        Assert.Equal("Demo", sent.GetProperty("first_name").GetString());
        Assert.Equal("User", sent.GetProperty("last_name").GetString());
        Assert.Equal("demouser@microsoft.com", sent.GetProperty("email").GetString());
        Assert.Equal("demouser@microsoft.com", sent.GetProperty("reference").GetString());
        Assert.Equal("7", customer.Id);
    }

    [Fact]
    public async Task CreatesSubscriptionByHandlesWithDuplicateProtectionToken()
    {
        _handler.Enqueue(HttpStatusCode.Created, SubscriptionJson);

        var subscription = await CreateGateway().CreateSubscriptionAsync("demouser@microsoft.com", "eshop-pro", "token-123");

        var request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal($"{BaseUrl}/subscriptions.json", request.Url);
        using var body = JsonDocument.Parse(request.Body!);
        Assert.Equal("token-123", body.RootElement.GetProperty("uniqueness_token").GetString());
        var sent = body.RootElement.GetProperty("subscription");
        Assert.Equal("eshop-pro", sent.GetProperty("product_handle").GetString());
        Assert.Equal("demouser@microsoft.com", sent.GetProperty("customer_reference").GetString());
        Assert.Equal("remittance", sent.GetProperty("payment_collection_method").GetString());
        Assert.False(sent.TryGetProperty("product_id", out _));
        Assert.False(sent.TryGetProperty("customer_id", out _));

        Assert.Equal("95860889", subscription.Id);
        Assert.Equal("active", subscription.State);
        Assert.True(subscription.IsLive);
        Assert.Equal("eshop-pro", subscription.PlanHandle);
        Assert.Equal("Pro Plan", subscription.PlanName);
        Assert.Equal(29900, subscription.PriceInCents);
        Assert.Equal("USD", subscription.Currency);
        Assert.Equal("month", subscription.IntervalUnit);
        Assert.Equal(new DateTimeOffset(2027, 1, 23, 21, 0, 47, TimeSpan.FromHours(5)), subscription.NextBillingAt);
    }

    [Theory]
    [InlineData("invoice", "invoice")]
    [InlineData(" automatic ", "automatic")]
    public async Task SendsTheConfiguredCollectionMethod(string configured, string expected)
    {
        _options.PaymentCollectionMethod = configured;
        _handler.Enqueue(HttpStatusCode.Created, SubscriptionJson);

        await CreateGateway().CreateSubscriptionAsync("ref", "eshop-pro", "token");

        using var body = JsonDocument.Parse(_handler.Requests[0].Body!);
        Assert.Equal(expected, body.RootElement.GetProperty("subscription").GetProperty("payment_collection_method").GetString());
    }

    [Fact]
    public async Task OmitsTheCollectionMethodWhenConfiguredEmpty()
    {
        _options.PaymentCollectionMethod = "";
        _handler.Enqueue(HttpStatusCode.Created, SubscriptionJson);

        await CreateGateway().CreateSubscriptionAsync("ref", "eshop-pro", "token");

        using var body = JsonDocument.Parse(_handler.Requests[0].Body!);
        Assert.False(body.RootElement.GetProperty("subscription").TryGetProperty("payment_collection_method", out _));
    }

    [Fact]
    public async Task ListsSubscriptionsOfACustomerAndHidesNextBillingDateOfEndedOnes()
    {
        _handler.Enqueue(HttpStatusCode.OK, """
            [{"subscription":{"id":1,"state":"active","product_price_in_cents":2900,"next_assessment_at":"2027-01-23T00:21:25+05:00",
                "product":{"handle":"basic-plan","name":"Basic Plan"}}},
             {"subscription":{"id":2,"state":"canceled","product_price_in_cents":29900,"next_assessment_at":"2027-01-23T00:21:25+05:00",
                "canceled_at":"2026-12-23T00:34:10+05:00","product":{"handle":"eshop-pro","name":"Pro Plan"}}},
             {"subscription":{"id":3,"state":"active","product":null}}]
            """);

        var subscriptions = await CreateGateway().ListSubscriptionsAsync("42");

        Assert.Equal($"{BaseUrl}/customers/42/subscriptions.json?page=1&per_page=200", Assert.Single(_handler.Requests).Url);
        Assert.Equal(3, subscriptions.Count);
        Assert.NotNull(subscriptions[0].NextBillingAt);
        Assert.False(subscriptions[1].IsLive);
        Assert.Null(subscriptions[1].NextBillingAt);
        Assert.NotNull(subscriptions[1].CanceledAt);
        Assert.Null(subscriptions[2].PlanHandle);
    }

    [Fact]
    public async Task ReadsASubscriptionAndReturnsNullWhenItDoesNotExist()
    {
        _handler.Enqueue(HttpStatusCode.OK, SubscriptionJson);
        _handler.Enqueue(HttpStatusCode.NotFound, "");
        var gateway = CreateGateway();

        var found = await gateway.GetSubscriptionAsync("95860889");
        var missing = await gateway.GetSubscriptionAsync("1");

        Assert.Equal($"{BaseUrl}/subscriptions/95860889.json", _handler.Requests[0].Url);
        Assert.Equal("95860889", found!.Id);
        Assert.Null(missing);
    }

    [Fact]
    public async Task MapsConflictToDuplicateRequest()
    {
        _handler.Enqueue(HttpStatusCode.Conflict, """{"errors":["DuplicatePrevention::DuplicateSubmissionError"]}""");

        await Assert.ThrowsAsync<DuplicateBillingRequestException>(
            () => CreateGateway().CreateSubscriptionAsync("ref", "eshop-pro", "token"));
    }

    [Fact]
    public async Task MapsUnprocessableEntityToRejectionWithMaxioMessages()
    {
        _handler.Enqueue(HttpStatusCode.UnprocessableEntity, """{"errors":["Payment profile: cannot be blank.","Second problem."]}""");

        var exception = await Assert.ThrowsAsync<BillingRejectedException>(
            () => CreateGateway().CreateSubscriptionAsync("ref", "eshop-pro", "token"));

        Assert.Equal(new[] { "Payment profile: cannot be blank.", "Second problem." }, exception.Errors);
        Assert.Single(_handler.Requests);
    }

    [Theory]
    [InlineData("""{"errors":{"customer":"can't be blank"}}""", "customer: can't be blank")]
    [InlineData("""{"errors":{"email":["is invalid","is too long"]}}""", "email: is invalid|email: is too long")]
    [InlineData("""{"errors":"The customer could not be deleted."}""", "The customer could not be deleted.")]
    [InlineData("""{"error":"Something went wrong"}""", "Something went wrong")]
    [InlineData("<html>not json</html>", "")]
    [InlineData("", "")]
    public void ParsesEveryDocumentedErrorShape(string body, string expected)
    {
        Assert.Equal(expected, string.Join("|", MaxioBillingGateway.ParseErrors(body)));
    }

    [Fact]
    public async Task DoesNotRetryWrites()
    {
        _handler.Enqueue(HttpStatusCode.InternalServerError, "boom");

        await Assert.ThrowsAsync<BillingUnavailableException>(
            () => CreateGateway().CreateSubscriptionAsync("ref", "eshop-pro", "token"));

        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task RetriesReadsOnServerErrorsAndTransportFailures()
    {
        _handler.Enqueue(HttpStatusCode.BadGateway, "");
        _handler.EnqueueFailure(new HttpRequestException("connection reset"));
        _handler.Enqueue(HttpStatusCode.OK, """{"customer":{"id":42,"reference":"r","email":"e@example.com"}}""");

        var customer = await CreateGateway().FindCustomerByReferenceAsync("r");

        Assert.Equal("42", customer!.Id);
        Assert.Equal(3, _handler.Requests.Count);
    }

    [Fact]
    public async Task GivesUpOnReadsAfterTheConfiguredRetries()
    {
        _options.MaxReadRetries = 1;
        _handler.Enqueue(HttpStatusCode.ServiceUnavailable, "");
        _handler.Enqueue(HttpStatusCode.ServiceUnavailable, "");

        await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateGateway().FindCustomerByReferenceAsync("r"));

        Assert.Equal(2, _handler.Requests.Count);
    }

    [Fact]
    public async Task BacksOffInsteadOfRetryingWhenThrottled()
    {
        _handler.Enqueue(HttpStatusCode.TooManyRequests, "Your request was denied due to a usage violation.", retryAfterSeconds: 120);

        var exception = await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateGateway().FindCustomerByReferenceAsync("r"));

        Assert.Equal(TimeSpan.FromSeconds(120), exception.RetryAfter);
        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task ReportsAGatewayProblemWhenCredentialsAreRefused()
    {
        _handler.Enqueue(HttpStatusCode.Unauthorized, "HTTP Basic: Access denied.");

        var exception = await Assert.ThrowsAsync<BillingGatewayException>(() => CreateGateway().ListPlansAsync());

        Assert.DoesNotContain("test-api-key", exception.ToString());
        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task ReportsAGatewayProblemWhenTheResponseCannotBeRead()
    {
        _handler.Enqueue(HttpStatusCode.OK, "<html>maintenance</html>");

        await Assert.ThrowsAsync<BillingGatewayException>(() => CreateGateway().FindCustomerByReferenceAsync("r"));
    }

    [Fact]
    public async Task TimesOutSlowRequests()
    {
        _options.TimeoutSeconds = 1;
        _options.MaxReadRetries = 0;
        _handler.EnqueueHang();

        await Assert.ThrowsAsync<BillingUnavailableException>(() => CreateGateway().FindCustomerByReferenceAsync("r"));
    }

    [Fact]
    public async Task HonoursCallerCancellation()
    {
        _handler.EnqueueHang();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CreateGateway().FindCustomerByReferenceAsync("r", cancellation.Token));
    }

    [Theory]
    [InlineData(null, "acme", "family")]
    [InlineData("key", null, "family")]
    [InlineData("key", "acme", null)]
    [InlineData("key", "not a subdomain/", "family")]
    public async Task RefusesToCallMaxioWhenNotConfigured(string? apiKey, string? subdomain, string? family)
    {
        _options.BaseUrl = null;
        _options.ApiKey = apiKey;
        _options.Subdomain = subdomain;
        _options.ProductFamilyHandle = family;

        var exception = await Assert.ThrowsAsync<BillingNotConfiguredException>(() => CreateGateway().ListPlansAsync());

        Assert.Empty(_handler.Requests);
        Assert.DoesNotContain("key", exception.Message);
    }

    [Fact]
    public async Task NeverHasMoreRequestsInFlightThanConfigured()
    {
        _options.MaxConcurrentRequests = 2;
        _handler.ResponseDelay = TimeSpan.FromMilliseconds(40);
        for (var i = 0; i < 8; i++)
        {
            _handler.Enqueue(HttpStatusCode.NotFound, "");
        }
        var gateway = CreateGateway();

        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => gateway.FindCustomerByReferenceAsync($"r{i}")));

        Assert.Equal(8, _handler.Requests.Count);
        Assert.InRange(_handler.MaxConcurrency, 1, 2);
    }

    private sealed class StaticOptionsMonitor(MaxioOptions options) : IOptionsMonitor<MaxioOptions>
    {
        public MaxioOptions CurrentValue => options;
        public MaxioOptions Get(string? name) => options;
        public IDisposable? OnChange(Action<MaxioOptions, string?> listener) => null;
    }

    private sealed record RecordedRequest(HttpMethod Method, string Url, string? Authorization, string? Accept, string? ContentType, string? Body);

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<Func<CancellationToken, Task<HttpResponseMessage>>> _responses = new();
        private readonly object _sync = new();
        private int _inFlight;

        public List<RecordedRequest> Requests { get; } = new();
        public TimeSpan ResponseDelay { get; set; } = TimeSpan.Zero;
        public int MaxConcurrency { get; private set; }

        public void Enqueue(HttpStatusCode status, string body, int? retryAfterSeconds = null)
        {
            _responses.Enqueue(_ =>
            {
                var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
                if (retryAfterSeconds is { } seconds)
                {
                    response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
                }
                return Task.FromResult(response);
            });
        }

        public void EnqueueFailure(Exception exception) => _responses.Enqueue(_ => Task.FromException<HttpResponseMessage>(exception));

        public void EnqueueHang() => _responses.Enqueue(async cancellationToken =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("unreachable");
        });

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Func<CancellationToken, Task<HttpResponseMessage>> next;
            lock (_sync)
            {
                Requests.Add(new RecordedRequest(request.Method, request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(),
                    request.Headers.Accept.ToString(), request.Content?.Headers.ContentType?.MediaType, body));
                next = _responses.Count > 0
                    ? _responses.Dequeue()
                    : throw new InvalidOperationException($"Unexpected request: {request.Method} {request.RequestUri}");
                MaxConcurrency = Math.Max(MaxConcurrency, ++_inFlight);
            }

            try
            {
                await Task.Delay(ResponseDelay, cancellationToken);
                return await next(cancellationToken);
            }
            finally
            {
                lock (_sync)
                {
                    _inFlight--;
                }
            }
        }
    }
}
