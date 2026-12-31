using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingGatewayTests
{
    private const string Products = """
        [{"product":{"handle":"gold","name":"Gold","price_in_cents":1500,"interval":1,"interval_unit":"month",
          "require_credit_card":false,"archived_at":null}},
         {"product":{"handle":"old","name":"Old","price_in_cents":1,"interval":1,"interval_unit":"month",
          "archived_at":"2020-01-01T00:00:00Z"}}]
        """;

    private readonly StubHandler _http = new();
    private readonly MaxioSettings _settings = new() { ApiKey = "test-key", Subdomain = "acme", ProductFamilyHandle = "family" };

    private MaxioBillingGateway CreateGateway(MaxioRequestGate? gate = null) =>
        new(new HttpClient(_http), Options.Create(_settings), gate ?? new MaxioRequestGate(),
            NullLogger<MaxioBillingGateway>.Instance)
        {
            RetryDelay = TimeSpan.Zero
        };

    [Fact]
    public async Task DerivesTheAddressFromTheSubdomainAndAuthenticates()
    {
        _http.Respond(HttpStatusCode.OK, Products);

        var plans = await CreateGateway().ListPlansAsync();

        var request = Assert.Single(_http.Requests);
        Assert.Equal("https://acme.chargify.com/product_families/handle:family/products.json?page=1&per_page=200", request.Url);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:x")), request.Authorization);
        Assert.Equal("gold", Assert.Single(plans).Handle);
    }

    [Theory]
    [InlineData("http://localhost:9000")]
    [InlineData("http://localhost:9000/")]
    [InlineData("https://proxy.example.com/billing/v1")]
    public async Task UsesBaseUrlWhenSet(string baseUrl)
    {
        _settings.BaseUrl = baseUrl;
        _settings.Subdomain = null;
        _http.Respond(HttpStatusCode.OK, "[]");

        await CreateGateway().ListPlansAsync();

        Assert.StartsWith(baseUrl.TrimEnd('/') + "/product_families/", Assert.Single(_http.Requests).Url);
    }

    [Fact]
    public async Task ReportsMissingSettingsWithoutCallingOut()
    {
        _settings.ApiKey = "";

        var ex = await Assert.ThrowsAsync<BillingException>(() => CreateGateway().ListPlansAsync());

        Assert.Equal(BillingErrorKind.NotConfigured, ex.Kind);
        Assert.Empty(_http.Requests);
    }

    [Fact]
    public async Task ReturnsNoCustomerOn404()
    {
        _http.Respond(HttpStatusCode.NotFound, "");

        Assert.Null(await CreateGateway().FindCustomerAsync("a+b@example.com"));
        Assert.EndsWith("customers/lookup.json?reference=a%2Bb%40example.com", _http.Requests[0].Url);
    }

    [Theory]
    [InlineData(true, "remittance")]
    [InlineData(false, "invoice")]
    public async Task CreatesAnInvoicedSubscriptionWithAUniquenessToken(bool relationshipInvoicing, string expected)
    {
        _http.Respond(HttpStatusCode.OK,
            $$$"""{"site":{"relationship_invoicing_enabled":{{{(relationshipInvoicing ? "true" : "false")}}}}}""");
        _http.Respond(HttpStatusCode.Created, """
            {"subscription":{"id":7,"state":"active","product_price_in_cents":1500,"currency":"USD",
             "next_assessment_at":"2027-02-01T10:00:00-05:00",
             "product":{"handle":"gold","name":"Gold","interval":1,"interval_unit":"month"}}}
            """);

        var subscription = await CreateGateway().CreateSubscriptionAsync(42, "gold", "token-1");

        using var body = JsonDocument.Parse(_http.Requests[1].Body!);
        var sent = body.RootElement.GetProperty("subscription");
        Assert.Equal("gold", sent.GetProperty("product_handle").GetString());
        Assert.Equal(42, sent.GetProperty("customer_id").GetInt64());
        Assert.Equal(expected, sent.GetProperty("payment_collection_method").GetString());
        Assert.Equal("token-1", body.RootElement.GetProperty("uniqueness_token").GetString());
        Assert.Equal("gold", subscription.PlanHandle);
        Assert.Equal(new DateTimeOffset(2027, 2, 1, 15, 0, 0, TimeSpan.Zero), subscription.NextBillingAt);
    }

    [Fact]
    public async Task OnlyListsSubscriptionsFromTheConfiguredFamily()
    {
        _http.Respond(HttpStatusCode.OK, """
            [{"subscription":{"id":1,"state":"canceled","next_assessment_at":"2027-02-01T00:00:00Z",
              "product":{"handle":"gold","product_family":{"handle":"family"}}}},
             {"subscription":{"id":2,"state":"active","product":{"handle":"x","product_family":{"handle":"other"}}}},
             {"subscription":{"id":3,"state":"active","product":null}}]
            """);

        var subscription = Assert.Single(await CreateGateway().ListSubscriptionsAsync(42));

        Assert.Equal(1, subscription.Id);
        Assert.Null(subscription.NextBillingAt);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, BillingErrorKind.NotConfigured)]
    [InlineData(HttpStatusCode.Conflict, BillingErrorKind.DuplicateSubmission)]
    [InlineData(HttpStatusCode.UnprocessableEntity, BillingErrorKind.Rejected)]
    [InlineData(HttpStatusCode.TooManyRequests, BillingErrorKind.Unavailable)]
    public async Task TranslatesErrorsWithoutRepeatingThem(HttpStatusCode status, BillingErrorKind expected)
    {
        _http.Respond(status, """{"errors":["nope"]}""");

        var ex = await Assert.ThrowsAsync<BillingException>(() => CreateGateway().ListSubscriptionsAsync(1));

        Assert.Equal(expected, ex.Kind);
        Assert.Single(_http.Requests);
    }

    [Fact]
    public async Task RepeatsFailedReads()
    {
        _http.Respond(HttpStatusCode.BadGateway, "<html>");
        _http.Respond(HttpStatusCode.OK, "[]");

        Assert.Empty(await CreateGateway().ListSubscriptionsAsync(1));
        Assert.Equal(2, _http.Requests.Count);
    }

    [Fact]
    public async Task NeverRepeatsAWriteAndFlagsItsOutcomeAsUnknown()
    {
        var gate = new MaxioRequestGate { InvoiceCollectionMethod = "remittance" };
        _http.Respond(HttpStatusCode.BadGateway, "");

        var ex = await Assert.ThrowsAsync<BillingException>(
            () => CreateGateway(gate).CreateSubscriptionAsync(1, "gold", "t"));

        Assert.True(ex.OutcomeUnknown);
        Assert.Single(_http.Requests);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses = new();

        public List<(string Url, string? Authorization, string? Body)> Requests { get; } = new();

        public void Respond(HttpStatusCode status, string body) => _responses.Enqueue((status, body));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(), body));
            var (status, responseBody) = _responses.Dequeue();
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json"),
                RequestMessage = request
            };
        }
    }
}
