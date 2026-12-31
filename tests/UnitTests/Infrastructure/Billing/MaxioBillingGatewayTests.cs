using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingGatewayTests
{
    private readonly StubHandler _maxio = new();
    private readonly MaxioOptions _options = new() { ApiKey = "key", Subdomain = "acme", ProductFamilyHandle = "plans" };

    private MaxioBillingGateway CreateGateway() => new(
        new HttpClient(new MaxioRetryHandler { InnerHandler = _maxio }),
        new ValidatedOptions(_options), new MemoryCache(new MemoryCacheOptions()), NullLogger<MaxioBillingGateway>.Instance);

    [Theory]
    [InlineData(null, "https://acme.chargify.com/customers/lookup.json")]
    [InlineData("http://localhost:9000", "http://localhost:9000/customers/lookup.json")]
    [InlineData("http://localhost:9000/base/path", "http://localhost:9000/base/path/customers/lookup.json")]
    [InlineData("http://localhost:9000/base/path/", "http://localhost:9000/base/path/customers/lookup.json")]
    public async Task UsesBaseUrlVerbatimOrDerivesItFromSubdomain(string? baseUrl, string expected)
    {
        _options.BaseUrl = baseUrl;
        _maxio.Respond(HttpStatusCode.NotFound);

        Assert.Null(await CreateGateway().FindCustomerAsync("a+b@c.com"));

        var request = _maxio.Requests.Single();
        Assert.Equal(expected + "?reference=a%2Bb%40c.com", request.Uri);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("key:x")), request.Authorization);
    }

    [Fact]
    public async Task ListsSubscribablePlansOfTheConfiguredFamily()
    {
        _maxio.RespondWhen("/site.json", """{"site":{"currency":"EUR"}}""");
        _maxio.RespondWhen("/products.json", """
            [{"product":{"name":"Pro","handle":"pro","price_in_cents":29950,"interval":1,"interval_unit":"month","require_credit_card":true,"initial_charge_in_cents":500,"trial_interval":14,"trial_interval_unit":"day","trial_price_in_cents":null}},
             {"product":{"name":"Basic","handle":"basic","price_in_cents":2900,"interval":1,"interval_unit":"month","require_credit_card":false}},
             {"product":{"name":"No handle","handle":null,"price_in_cents":1}}]
            """);

        var plans = await CreateGateway().ListPlansAsync();

        Assert.Equal(new[]
        {
            new SubscriptionPlan { Handle = "basic", Name = "Basic", Price = 29m, Currency = "EUR", BillingInterval = 1, BillingIntervalUnit = "month" },
            new SubscriptionPlan
            {
                Handle = "pro", Name = "Pro", Price = 299.50m, Currency = "EUR", BillingInterval = 1, BillingIntervalUnit = "month",
                RequiresPaymentMethod = true, SetupFee = 5m, TrialInterval = 14, TrialIntervalUnit = "day", TrialPrice = 0m
            }
        }, plans);
        Assert.Contains(_maxio.Requests, r => r.Uri.StartsWith("https://acme.chargify.com/product_families/handle:plans/products.json?"));
    }

    [Fact]
    public async Task ListsPlansWithoutCurrencyWhenSiteCannotBeRead()
    {
        _maxio.RespondWhen("/site.json", "", HttpStatusCode.Forbidden);
        _maxio.RespondWhen("/products.json", """[{"product":{"name":"Basic","handle":"basic","price_in_cents":2900}}]""");

        Assert.Null(Assert.Single(await CreateGateway().ListPlansAsync()).Currency);
    }

    [Fact]
    public async Task FollowsPagesWhenListingSubscriptions()
    {
        string Page(int count) => "[" + string.Join(",", Enumerable.Range(1, count)
            .Select(i => $$$"""{"subscription":{"id":{{{i}}},"state":"active","customer":{"id":7},"product":null}}""")) + "]";
        _maxio.RespondWhen("&page=1&", Page(200));
        _maxio.RespondWhen("&page=2&", Page(3));

        Assert.Equal(203, (await CreateGateway().ListSubscriptionsAsync(7)).Count);
        Assert.All(_maxio.Requests, r => Assert.StartsWith("https://acme.chargify.com/subscriptions.json?customer_id=7&", r.Uri));
    }

    [Fact]
    public async Task CreatesSubscriptionPerSpecification()
    {
        _maxio.Respond(HttpStatusCode.Created, """
            {"subscription":{"id":5,"state":"active","reference":"ref","product_price_in_cents":29900,"currency":"USD","cancel_at_end_of_period":null,
             "next_assessment_at":"2027-01-31T16:22:27+05:00","customer":{"id":7},"product":{"handle":"pro","name":"Pro","interval":1,"interval_unit":"month"}}}
            """);

        var subscription = await CreateGateway().CreateSubscriptionAsync(7, "pro", "ref");

        Assert.Equal(299m, subscription.Price);
        Assert.Equal(new DateTimeOffset(2027, 1, 31, 11, 22, 27, TimeSpan.Zero), subscription.NextBillingDate);
        Assert.Equal(TimeSpan.Zero, subscription.NextBillingDate!.Value.Offset);
        using var body = JsonDocument.Parse(_maxio.Requests.Single().Body!);
        Assert.Equal("""{"product_handle":"pro","customer_id":7,"reference":"ref","payment_collection_method":"remittance"}""",
            body.RootElement.GetProperty("subscription").GetRawText());
    }

    [Theory]
    [InlineData("""{"errors":["Reference: must be unique - that value has been taken."]}""", true, "Reference: must be unique - that value has been taken.")]
    [InlineData("""{"errors":["Email: cannot be blank.","First name: cannot be blank."]}""", false, "Email: cannot be blank. First name: cannot be blank.")]
    [InlineData("""{"errors":{"customer":"cannot be blank"}}""", false, "cannot be blank")]
    [InlineData("<html>", false, "The billing system rejected the request.")]
    public async Task TranslatesValidationErrors(string body, bool isReferenceTaken, string expectedMessage)
    {
        _maxio.Respond(HttpStatusCode.UnprocessableEntity, body);

        var exception = await Assert.ThrowsAnyAsync<BillingRequestRejectedException>(() => CreateGateway().CreateSubscriptionAsync(7, "pro", "ref"));

        Assert.Equal(isReferenceTaken, exception is BillingReferenceTakenException);
        Assert.Equal(expectedMessage, exception.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, false, 1)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true, 1)]
    [InlineData(HttpStatusCode.TooManyRequests, true, 3)]
    public async Task OnlyRepeatsCreationWhenRateLimited(HttpStatusCode status, bool isTransient, int expectedRequests)
    {
        _maxio.Respond(status);

        var exception = await Assert.ThrowsAsync<BillingProviderException>(() => CreateGateway().CreateSubscriptionAsync(7, "pro", "ref"));

        Assert.Equal(isTransient, exception.IsTransient);
        Assert.Equal(expectedRequests, _maxio.Requests.Count);
    }

    [Fact]
    public async Task RetriesReadsAfterTransientFailures()
    {
        _maxio.Respond(HttpStatusCode.BadGateway);

        await Assert.ThrowsAsync<BillingProviderException>(() => CreateGateway().FindSubscriptionAsync("ref"));

        Assert.Equal(3, _maxio.Requests.Count);
    }

    [Fact]
    public async Task RefusesCustomerWithDifferentReference()
    {
        _maxio.Respond(HttpStatusCode.OK, """{"customer":{"id":1,"reference":"someone-else"}}""");

        await Assert.ThrowsAsync<BillingProviderException>(() => CreateGateway().FindCustomerAsync("me"));
    }

    [Theory]
    [InlineData("", "acme", "plans", null)]
    [InlineData("key", "", "plans", null)]
    [InlineData("key", "evil.com/", "plans", null)]
    [InlineData("key", "acme", "", null)]
    [InlineData("key", "acme", "plans", "not a url")]
    public async Task ReportsMisconfigurationWithoutCallingMaxio(string apiKey, string subdomain, string family, string? baseUrl)
    {
        (_options.ApiKey, _options.Subdomain, _options.ProductFamilyHandle, _options.BaseUrl) = (apiKey, subdomain, family, baseUrl);

        var exception = await Assert.ThrowsAsync<BillingProviderException>(() => CreateGateway().ListPlansAsync());

        Assert.False(exception.IsTransient);
        Assert.Empty(_maxio.Requests);
    }

    private class ValidatedOptions(MaxioOptions options) : IOptions<MaxioOptions>
    {
        public MaxioOptions Value
        {
            get
            {
                var result = new MaxioOptionsValidator().Validate(null, options);
                return result.Failed ? throw new OptionsValidationException("Maxio", typeof(MaxioOptions), result.Failures) : options;
            }
        }
    }

    private record RecordedRequest(string Uri, string? Authorization, string? Body);

    private class StubHandler : HttpMessageHandler
    {
        private readonly List<(string UriPart, HttpStatusCode Status, string Body)> _responses = new();

        public List<RecordedRequest> Requests { get; } = new();

        public void Respond(HttpStatusCode status, string body = "") => RespondWhen("", body, status);

        public void RespondWhen(string uriPart, string body, HttpStatusCode status = HttpStatusCode.OK) => _responses.Add((uriPart, status, body));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!.AbsoluteUri;
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (Requests)
            {
                Requests.Add(new RecordedRequest(uri, request.Headers.Authorization?.ToString(), body));
            }

            var response = _responses.First(r => uri.Contains(r.UriPart));
            return new HttpResponseMessage(response.Status) { Content = new StringContent(response.Body, Encoding.UTF8, "application/json") };
        }
    }
}
