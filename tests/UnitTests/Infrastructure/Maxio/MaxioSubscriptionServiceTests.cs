using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

/// <summary>
/// Unit tests for the Maxio subscription integration. The real <see cref="MaxioClient"/> and
/// <see cref="MaxioSubscriptionService"/> run against a stubbed HTTP handler, so the tests
/// exercise the actual request flow (URLs, payloads, idempotency and race reconciliation)
/// without touching the network.
/// </summary>
public class MaxioSubscriptionServiceTests
{
    private const string Email = "demouser@microsoft.com";
    private const string PlanHandle = "eshop-pro";

    private static readonly MaxioOptions DefaultOptions = new()
    {
        ApiKey = "test-api-key",
        Subdomain = "test-site",
        ProductFamilyHandle = "eshop-subscribe",
    };

    // ---- stubbed Maxio payloads -------------------------------------------------------------

    private const string ProPlanJson =
        """{"id":7126957,"name":"Pro Plan","handle":"eshop-pro","description":"Pro plan","price_in_cents":29900,"interval":1,"interval_unit":"month","archived_at":null,"require_credit_card":false,"taxable":false}""";

    private const string ArchivedPlanJson =
        """{"id":7126958,"name":"Old Plan","handle":"old-plan","price_in_cents":1000,"interval":1,"interval_unit":"month","archived_at":"2026-01-01T00:00:00+00:00","require_credit_card":false,"taxable":false}""";

    private const string CustomerTemplate =
        @"{""customer"":{""id"":__ID__,""first_name"":""Demouser"",""last_name"":""User"",""email"":""__EMAIL__"",""reference"":""__EMAIL__""}}";

    private const string SubscriptionTemplate =
        @"{""subscription"":{""id"":__ID__,""state"":""__STATE__"",""reference"":""__REFERENCE__"",""product_price_in_cents"":__PRICE__,""current_period_ends_at"":""2027-01-23T10:00:00+05:00"",""next_assessment_at"":""2027-01-23T10:00:00+05:00"",""created_at"":""2026-12-23T10:00:00+05:00"",""activated_at"":""2026-12-23T10:00:00+05:00"",""product"":{""id"":7126957,""name"":""Pro Plan"",""handle"":""__HANDLE__"",""price_in_cents"":__PRICE__,""interval"":1,""interval_unit"":""month""}}}";

    private static string PlansJson(params string[] productJsons)
        => "[" + string.Join(",", productJsons.Select(json => "{\"product\":" + json + "}")) + "]";

    private static string CustomerJson(long id = 101)
        => CustomerTemplate.Replace("__ID__", id.ToString()).Replace("__EMAIL__", Email);

    private static string SubscriptionJson(long id, string state, string reference, string planHandle = PlanHandle, long priceInCents = 29900)
        => SubscriptionTemplate
            .Replace("__ID__", id.ToString())
            .Replace("__STATE__", state)
            .Replace("__REFERENCE__", reference)
            .Replace("__HANDLE__", planHandle)
            .Replace("__PRICE__", priceInCents.ToString());

    private static string SubscriptionsJson(params string[] subscriptionJsons)
        => "[" + string.Join(",", subscriptionJsons) + "]";

    // ---- helpers -----------------------------------------------------------------------------

    private static (MaxioSubscriptionService Service, StubHttpMessageHandler Handler) CreateService(MaxioOptions? options = null)
    {
        var handler = new StubHttpMessageHandler();
        var httpClient = new HttpClient(handler);
        var maxioOptions = options ?? DefaultOptions;
        var client = new MaxioClient(httpClient, Options.Create(maxioOptions), NullLogger<MaxioClient>.Instance);
        var service = new MaxioSubscriptionService(client, Options.Create(maxioOptions), NullLogger<MaxioSubscriptionService>.Instance);
        return (service, handler);
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound);

    /// <summary>Queues the standard "no customer, no subscriptions" responses before the plan list.</summary>
    private static void QueueHappyPathUpToSubscriptionCreate(StubHttpMessageHandler handler, HttpResponseMessage subscriptionCreateResponse)
    {
        handler.Enqueue(() => Json(PlansJson(ProPlanJson)));          // GetAvailablePlansAsync
        handler.Enqueue(NotFound);                                    // customer lookup -> missing
        handler.Enqueue(() => Json(CustomerJson()));                  // customer create
        handler.Enqueue(() => Json("[]"));                            // customer subscriptions -> none
        handler.Enqueue(() => subscriptionCreateResponse);            // subscription create
    }

    private static JsonElement ParseBody(RecordedRequest request)
        => JsonDocument.Parse(request.Body ?? "{}").RootElement;

    // ---- tests --------------------------------------------------------------------------------

    [Fact]
    public async Task GetAvailablePlans_ExcludesArchivedProducts()
    {
        var (service, handler) = CreateService();
        handler.Enqueue(() => Json(PlansJson(ProPlanJson, ArchivedPlanJson)));

        var plans = await service.GetAvailablePlansAsync();

        var plan = Assert.Single(plans);
        Assert.Equal(PlanHandle, plan.Handle);
        Assert.Contains("handle:eshop-subscribe", handler.Requests[0].Uri.AbsoluteUri);
    }

    [Fact]
    public async Task Subscribe_CreatesCustomerThenSubscription()
    {
        var (service, handler) = CreateService();
        QueueHappyPathUpToSubscriptionCreate(handler, Json(SubscriptionJson(501, "active", $"eshop-{Email}-{PlanHandle}"), HttpStatusCode.Created));

        var result = await service.SubscribeAsync(Email, PlanHandle);

        Assert.True(result.IsNew);
        Assert.Equal(501, result.Subscription.Id);
        Assert.Equal("active", result.Subscription.State);

        var customerCreate = handler.Requests.Single(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("customers.json"));
        var customerBody = ParseBody(customerCreate);
        Assert.Equal(Email, customerBody.GetProperty("customer").GetProperty("reference").GetString());
        Assert.Equal("Demouser", customerBody.GetProperty("customer").GetProperty("first_name").GetString());
        Assert.Equal("User", customerBody.GetProperty("customer").GetProperty("last_name").GetString());
        Assert.False(string.IsNullOrWhiteSpace(customerBody.GetProperty("uniqueness_token").GetString()));

        var subscriptionCreate = handler.Requests.Single(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("subscriptions.json"));
        var subscriptionBody = ParseBody(subscriptionCreate);
        var subscription = subscriptionBody.GetProperty("subscription");
        Assert.Equal(PlanHandle, subscription.GetProperty("product_handle").GetString());
        Assert.Equal(101, subscription.GetProperty("customer_id").GetInt64());
        Assert.Equal($"eshop-{Email}-{PlanHandle}", subscription.GetProperty("reference").GetString());
        // eShopOnWeb captures no card details, so subscriptions must be billed by invoice.
        Assert.Equal("remittance", subscription.GetProperty("payment_collection_method").GetString());
        Assert.False(string.IsNullOrWhiteSpace(subscriptionBody.GetProperty("uniqueness_token").GetString()));
    }

    [Fact]
    public async Task Subscribe_ReturnsExistingCurrentSubscription_WithoutCreatingAnything()
    {
        var (service, handler) = CreateService();
        handler.Enqueue(() => Json(PlansJson(ProPlanJson)));
        handler.Enqueue(() => Json(CustomerJson()));
        handler.Enqueue(() => Json(SubscriptionsJson(SubscriptionJson(501, "active", $"eshop-{Email}-{PlanHandle}"))));

        var result = await service.SubscribeAsync(Email, PlanHandle);

        Assert.False(result.IsNew);
        Assert.Equal(501, result.Subscription.Id);
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task Subscribe_TreatsPastDueAsCurrent()
    {
        var (service, handler) = CreateService();
        handler.Enqueue(() => Json(PlansJson(ProPlanJson)));
        handler.Enqueue(() => Json(CustomerJson()));
        handler.Enqueue(() => Json(SubscriptionsJson(SubscriptionJson(501, "past_due", $"eshop-{Email}-{PlanHandle}"))));

        var result = await service.SubscribeAsync(Email, PlanHandle);

        Assert.False(result.IsNew);
        Assert.Equal(501, result.Subscription.Id);
    }

    [Fact]
    public async Task Subscribe_CreatesNewGeneration_WhenExistingSubscriptionIsCanceled()
    {
        var (service, handler) = CreateService();
        handler.Enqueue(() => Json(PlansJson(ProPlanJson)));
        handler.Enqueue(() => Json(CustomerJson()));
        handler.Enqueue(() => Json(SubscriptionsJson(SubscriptionJson(501, "canceled", $"eshop-{Email}-{PlanHandle}"))));
        handler.Enqueue(() => Json(SubscriptionJson(502, "active", $"eshop-{Email}-{PlanHandle}-2"), HttpStatusCode.Created));

        var result = await service.SubscribeAsync(Email, PlanHandle);

        Assert.True(result.IsNew);
        Assert.Equal(502, result.Subscription.Id);

        var subscriptionCreate = handler.Requests.Single(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("subscriptions.json"));
        Assert.Equal($"eshop-{Email}-{PlanHandle}-2", ParseBody(subscriptionCreate).GetProperty("subscription").GetProperty("reference").GetString());
    }

    [Fact]
    public async Task Subscribe_ReconcilesConcurrentCreate_WhenSubscriptionCreateReturns422()
    {
        var (service, handler) = CreateService();
        QueueHappyPathUpToSubscriptionCreate(handler, Json("""{"errors":["Reference has already been taken"]}""", HttpStatusCode.UnprocessableEntity));
        // The reconciling lookup finds the subscription created by the concurrent request.
        handler.Enqueue(() => Json(SubscriptionJson(502, "active", $"eshop-{Email}-{PlanHandle}")));

        var result = await service.SubscribeAsync(Email, PlanHandle);

        Assert.False(result.IsNew);
        Assert.Equal(502, result.Subscription.Id);
        Assert.Contains(handler.Requests, r => r.Uri.AbsolutePath.EndsWith("subscriptions/lookup.json"));
    }

    [Fact]
    public async Task Subscribe_ReconcilesConcurrentCustomerCreate_WhenCustomerCreateReturns422()
    {
        var (service, handler) = CreateService();
        handler.Enqueue(() => Json(PlansJson(ProPlanJson)));
        handler.Enqueue(NotFound);                                                                   // customer lookup -> missing
        handler.Enqueue(() => Json("""{"errors":{"reference":["has already been taken"]}}""", HttpStatusCode.UnprocessableEntity)); // customer create -> race
        handler.Enqueue(() => Json(CustomerJson(101)));                                              // lookup finds the winner
        handler.Enqueue(() => Json("[]"));                                                           // no subscriptions
        handler.Enqueue(() => Json(SubscriptionJson(501, "active", $"eshop-{Email}-{PlanHandle}"), HttpStatusCode.Created));

        var result = await service.SubscribeAsync(Email, PlanHandle);

        Assert.True(result.IsNew);
        var subscriptionCreate = handler.Requests.Single(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("subscriptions.json"));
        Assert.Equal(101, ParseBody(subscriptionCreate).GetProperty("subscription").GetProperty("customer_id").GetInt64());
    }

    [Fact]
    public async Task Subscribe_ThrowsNotFound_WhenPlanIsNotInConfiguredFamily()
    {
        var (service, handler) = CreateService();
        handler.Enqueue(() => Json(PlansJson("""{"id":7126958,"name":"Basic Plan","handle":"basic-plan","price_in_cents":2900,"interval":1,"interval_unit":"month","archived_at":null}""")));

        var exception = await Assert.ThrowsAsync<MaxioApiException>(() => service.SubscribeAsync(Email, PlanHandle));

        Assert.Equal(404, exception.StatusCode);
        Assert.True(exception.IsClientError);
    }

    [Fact]
    public async Task Subscribe_RetriesTransientFailure_WithIdenticalPayload()
    {
        var (service, handler) = CreateService();
        // Happy path up to the subscription create, with a transient failure inserted before the
        // successful create to exercise the retry.
        handler.Enqueue(() => Json(PlansJson(ProPlanJson)));
        handler.Enqueue(NotFound);
        handler.Enqueue(() => Json(CustomerJson()));
        handler.Enqueue(() => Json("[]"));
        handler.EnqueueException(new HttpRequestException("socket closed"));
        handler.Enqueue(() => Json(SubscriptionJson(501, "active", $"eshop-{Email}-{PlanHandle}"), HttpStatusCode.Created));

        var result = await service.SubscribeAsync(Email, PlanHandle);

        Assert.True(result.IsNew);
        var subscriptionPosts = handler.Requests.Where(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("subscriptions.json")).ToList();
        Assert.Equal(2, subscriptionPosts.Count);
        // The retried request must carry the same uniqueness_token (safe retry per Maxio duplicate prevention).
        Assert.Equal(
            ParseBody(subscriptionPosts[0]).GetProperty("uniqueness_token").GetString(),
            ParseBody(subscriptionPosts[1]).GetProperty("uniqueness_token").GetString());
    }

    [Fact]
    public async Task Subscribe_SurfacesMaxioErrors_WhenCreateIsRejected()
    {
        var (service, handler) = CreateService();
        QueueHappyPathUpToSubscriptionCreate(handler, Json("""{"errors":["Product is not available for signup"]}""", HttpStatusCode.UnprocessableEntity));
        handler.Enqueue(NotFound); // reconciling lookup finds nothing -> surface the rejection

        var exception = await Assert.ThrowsAsync<MaxioApiException>(() => service.SubscribeAsync(Email, PlanHandle));

        Assert.Equal(422, exception.StatusCode);
        Assert.Contains("Product is not available for signup", exception.Errors);
    }

    [Fact]
    public async Task GetCustomerSubscriptions_ReturnsEmpty_WhenNoCustomerExists()
    {
        var (service, handler) = CreateService();
        handler.Enqueue(NotFound);

        var subscriptions = await service.GetCustomerSubscriptionsAsync(Email);

        Assert.Empty(subscriptions);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Contains("customers/lookup.json", request.Uri.AbsoluteUri);
    }

    [Fact]
    public async Task GetCustomerSubscriptions_ListsAllSubscriptions()
    {
        var (service, handler) = CreateService();
        handler.Enqueue(() => Json(CustomerJson()));
        handler.Enqueue(() => Json(SubscriptionsJson(
            SubscriptionJson(501, "active", $"eshop-{Email}-{PlanHandle}"),
            SubscriptionJson(502, "canceled", $"eshop-{Email}-basic-plan", "basic-plan"))));

        var subscriptions = await service.GetCustomerSubscriptionsAsync(Email);

        Assert.Equal(2, subscriptions.Count);
        Assert.Equal(new[] { 501L, 502L }, subscriptions.Select(s => s.Id));
    }

    [Fact]
    public void Subscribe_WithoutApiKey_ThrowsConfigurationException()
    {
        var handler = new StubHttpMessageHandler();
        var httpClient = new HttpClient(handler);
        var options = new MaxioOptions { Subdomain = "test-site" };

        Assert.Throws<MaxioConfigurationException>(() =>
            new MaxioClient(httpClient, Options.Create(options), NullLogger<MaxioClient>.Instance));
    }

    [Fact]
    public async Task GetAvailablePlans_WithoutFamilyHandle_ThrowsConfigurationException()
    {
        var (service, _) = CreateService(new MaxioOptions { ApiKey = "test-api-key", Subdomain = "test-site" });

        await Assert.ThrowsAsync<MaxioConfigurationException>(() => service.GetAvailablePlansAsync());
    }

    [Theory]
    [InlineData("j.smith@example.com", "J", "Smith")]
    [InlineData("demouser@microsoft.com", "Demouser", "User")]
    [InlineData("mary.jones.x@example.com", "Mary", "Jones X")]
    public void SplitNameFromEmail_DerivesDisplayNames(string email, string expectedFirst, string expectedLast)
    {
        var (first, last) = MaxioSubscriptionService.SplitNameFromEmail(email);

        Assert.Equal(expectedFirst, first);
        Assert.Equal(expectedLast, last);
    }

    [Theory]
    [InlineData(1, "eshop-a@b.co-plan")]
    [InlineData(2, "eshop-a@b.co-plan-2")]
    [InlineData(3, "eshop-a@b.co-plan-3")]
    public void BuildSubscriptionReference_Generations(int generation, string expected)
    {
        Assert.Equal(expected, MaxioSubscriptionService.BuildSubscriptionReference("a@b.co", "plan", generation));
    }

    // ---- stub HTTP handler -------------------------------------------------------------------

    private sealed class RecordedRequest
    {
        public RecordedRequest(HttpMethod method, Uri uri, string? body)
        {
            Method = method;
            Uri = uri;
            Body = body;
        }

        public HttpMethod Method { get; }
        public Uri Uri { get; }
        public string? Body { get; }
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _responses = new();

        public List<RecordedRequest> Requests { get; } = new();

        public void Enqueue(Func<HttpResponseMessage> factory) => _responses.Enqueue(_ => factory());

        public void EnqueueException(Exception exception) => _responses.Enqueue(_ => throw exception);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(request.Method, request.RequestUri!, body));

            if (_responses.Count == 0)
            {
                throw new InvalidOperationException($"No stubbed response queued for {request.Method} {request.RequestUri}");
            }

            return _responses.Dequeue()(request);
        }
    }
}