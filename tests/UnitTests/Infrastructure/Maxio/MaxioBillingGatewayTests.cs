using System.Net;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

public class MaxioBillingGatewayTests
{
    private const string SubscriptionJson = """
        {"subscription":{"id":7,"state":"active","reference":"r","product_price_in_cents":2900,"currency":"USD",
         "next_assessment_at":"2027-01-31T10:00:00-05:00","payment_collection_method":"remittance",
         "product":{"handle":"basic","name":"Basic","interval":1,"interval_unit":"month","product_family":{"handle":"family"}}}}
        """;

    private static readonly SubscriptionPlan NoCardPlan = new(2, "basic", "Basic", null, 2900, 1, "month", false);

    private readonly StubHandler _http = new();
    private readonly MaxioOptions _options = new() { ApiKey = "test-key", Subdomain = "acme", ProductFamilyHandle = "family" };

    private MaxioBillingGateway Gateway()
    {
        var options = Options.Create(_options);
        var client = new MaxioApiClient(new HttpClient(_http), options, NullLogger<MaxioApiClient>.Instance);
        return new MaxioBillingGateway(client, options);
    }

    [Fact]
    public async Task DerivesTheServerFromTheSubdomainAndAuthenticatesWithTheApiKey()
    {
        _http.Respond(HttpStatusCode.OK, "[]");

        await Gateway().ListPlansAsync();

        var request = Assert.Single(_http.Requests);
        Assert.Equal("https://acme.chargify.com/product_families/handle:family/products.json?page=1&per_page=200", request.Url);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x")), request.Authorization);
    }

    [Fact]
    public async Task UsesAConfiguredBaseUrlIncludingItsPath()
    {
        _options.BaseUrl = "http://localhost:9999/mock/";
        _http.Respond(HttpStatusCode.OK, "[]");

        await Gateway().ListSubscriptionsAsync(42);

        Assert.Equal("http://localhost:9999/mock/customers/42/subscriptions.json", _http.Requests[0].Url);
    }

    [Theory]
    [InlineData("acme.chargify.com")]
    [InlineData("/relative/path")]
    public async Task RejectsABaseUrlThatIsNotAbsolute(string baseUrl)
    {
        _options.BaseUrl = baseUrl;

        await Assert.ThrowsAsync<BillingConfigurationException>(() => Gateway().ListPlansAsync());
        Assert.Empty(_http.Requests);
    }

    [Fact]
    public async Task ListsOnlyPlansThatAreNotArchived()
    {
        _http.Respond(HttpStatusCode.OK, """
            [{"product":{"id":1,"handle":"basic","name":"Basic","price_in_cents":2900,"interval":1,"interval_unit":"month","require_credit_card":false}},
             {"product":{"id":2,"handle":"old","name":"Old","archived_at":"2020-01-01T00:00:00Z"}}]
            """);

        var plans = await Gateway().ListPlansAsync();

        var plan = Assert.Single(plans);
        Assert.Equal(("basic", 2900L, "month"), (plan.Handle, plan.PriceInCents, plan.IntervalUnit));
    }

    [Fact]
    public async Task ReturnsNoCustomerWhenTheReferenceIsUnknown()
    {
        _http.Respond(HttpStatusCode.NotFound, "");

        Assert.Null(await Gateway().FindCustomerByReferenceAsync("a+b@example.com"));
        Assert.Equal("https://acme.chargify.com/customers/lookup.json?reference=a%2Bb%40example.com", _http.Requests[0].Url);
    }

    [Theory]
    [InlineData("true", "remittance")]
    [InlineData("false", "invoice")]
    public async Task AsksToBeInvoicedForAPlanThatNeedsNoCard(string relationshipInvoicing, string expected)
    {
        _http.Respond(HttpStatusCode.OK, "{\"site\":{\"relationship_invoicing_enabled\":" + relationshipInvoicing + "}}");
        _http.Respond(HttpStatusCode.Created, SubscriptionJson);

        var subscription = await Gateway().CreateSubscriptionAsync(new NewSubscription(42, NoCardPlan, "r"));

        Assert.Equal(
            """{"subscription":{"product_handle":"basic","customer_id":42,"reference":"r","payment_collection_method":"METHOD"}}"""
                .Replace("METHOD", expected),
            _http.Requests[1].Body);
        Assert.Equal((7, "active", 2900L), (subscription.Id, subscription.State, subscription.PriceInCents));
    }

    [Fact]
    public async Task LeavesTheCollectionMethodToTheSiteForAPlanThatNeedsACard()
    {
        _http.Respond(HttpStatusCode.Created, SubscriptionJson);

        await Gateway().CreateSubscriptionAsync(new NewSubscription(42, NoCardPlan with { RequiresPaymentMethod = true }, "r"));

        Assert.DoesNotContain("payment_collection_method", Assert.Single(_http.Requests).Body);
    }

    [Theory]
    [InlineData("""{"errors":["Payment profile: cannot be blank."]}""", "Payment profile: cannot be blank.")]
    [InlineData("""{"errors":{"customer":"can't be blank"}}""", "customer: can't be blank")]
    public async Task ReportsTheReasonsForARejection(string body, string expected)
    {
        _http.Respond(HttpStatusCode.UnprocessableEntity, body);

        var exception = await Assert.ThrowsAsync<BillingRejectedException>(() =>
            Gateway().CreateCustomerAsync(new NewBillingCustomer("r", "a", "b", "a@example.com")));

        Assert.Equal(expected, exception.Message);
    }

    [Fact]
    public async Task TreatsRefusedCredentialsAsAConfigurationFault()
    {
        _http.Respond(HttpStatusCode.Unauthorized, "");

        await Assert.ThrowsAsync<BillingConfigurationException>(() => Gateway().ListPlansAsync());
    }

    [Fact]
    public async Task RetriesAReadThatFailsTransiently()
    {
        _http.Respond(HttpStatusCode.TooManyRequests, "");
        _http.Respond(HttpStatusCode.BadGateway, "");
        _http.Respond(HttpStatusCode.OK, "[]");

        Assert.Empty(await Gateway().ListPlansAsync());
        Assert.Equal(3, _http.Requests.Count);
    }

    [Fact]
    public async Task NeverRetriesAWrite()
    {
        _http.Respond(HttpStatusCode.InternalServerError, "");

        await Assert.ThrowsAsync<BillingUnavailableException>(() =>
            Gateway().CreateCustomerAsync(new NewBillingCustomer("r", "a", "b", "a@example.com")));
        Assert.Single(_http.Requests);
    }

    [Fact]
    public async Task ReportsAnUnreadableResponseAsUnavailable()
    {
        _http.Respond(HttpStatusCode.OK, "<html>maintenance</html>");

        await Assert.ThrowsAsync<BillingUnavailableException>(() => Gateway().ListPlansAsync());
    }

    [Fact]
    public async Task SendsNothingWithoutAnApiKey()
    {
        _options.ApiKey = "";

        await Assert.ThrowsAsync<BillingConfigurationException>(() => Gateway().ListPlansAsync());
        Assert.Empty(_http.Requests);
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
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
            };
        }
    }
}
