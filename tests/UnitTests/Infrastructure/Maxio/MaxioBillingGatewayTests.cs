using System.Net;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

public class MaxioBillingGatewayTests
{
    private readonly StubHandler _http = new();

    private MaxioBillingGateway Gateway(MaxioOptions? options = null)
    {
        options ??= new MaxioOptions { ApiKey = "test-key", Subdomain = "acme", ProductFamilyHandle = "plans" };
        var client = new HttpClient(new MaxioRetryHandler { InnerHandler = _http })
        {
            BaseAddress = options.ResolveBaseAddress()
        };
        return new MaxioBillingGateway(client, Options.Create(options),
            NullLogger<MaxioBillingGateway>.Instance);
    }

    [Theory]
    [InlineData(null, "https://acme.chargify.com/")]
    [InlineData("http://localhost:9999/maxio", "http://localhost:9999/maxio/")]
    [InlineData("https://billing.example.test/", "https://billing.example.test/")]
    public void BaseUrlOverridesTheSubdomain(string? baseUrl, string expected)
    {
        var options = new MaxioOptions { Subdomain = "acme", BaseUrl = baseUrl };

        Assert.Equal(expected, options.ResolveBaseAddress()!.AbsoluteUri);
    }

    [Fact]
    public async Task ListsPlansOfTheConfiguredFamilyWithBasicAuth()
    {
        _http.Respond(HttpStatusCode.OK, """
            [{"product":{"handle":"pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false,"archived_at":null}},
             {"product":{"handle":"old","name":"Old","price_in_cents":1,"interval":1,"interval_unit":"month","archived_at":"2020-01-01T00:00:00Z"}},
             {"product":{"handle":null,"name":"No handle","price_in_cents":1,"interval":1,"interval_unit":"month"}}]
            """);

        var plan = Assert.Single(await Gateway().ListPlansAsync());

        Assert.Equal(("pro", 29900L), (plan.Handle, plan.PriceInCents));
        var request = Assert.Single(_http.Requests);
        Assert.Equal("https://acme.chargify.com/product_families/handle:plans/products.json?page=1&per_page=200",
            request.Url);
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:x")), request.Authorization);
    }

    [Fact]
    public async Task SendsTheSubscriptionRequestShapeFromTheSpecification()
    {
        _http.Respond(HttpStatusCode.Created, """
            {"subscription":{"id":7,"state":"active","product_price_in_cents":2900,"currency":"USD",
             "next_assessment_at":"2027-01-31T10:00:00-05:00","reference":"r","product":{"handle":"basic","name":"Basic"}}}
            """);

        var subscription = await Gateway().CreateSubscriptionAsync(42, "basic", "r");

        Assert.Equal((7L, "basic", 2900L), (subscription.Id, subscription.PlanHandle, subscription.PriceInCents));
        Assert.NotNull(subscription.NextBillingAt);
        Assert.Equal(
            """{"subscription":{"product_handle":"basic","customer_id":42,"reference":"r","payment_collection_method":"remittance"}}""",
            Assert.Single(_http.Requests).Body);
    }

    [Fact]
    public async Task ReturnsNoCustomerWhenLookupIsNotFound()
    {
        _http.Respond(HttpStatusCode.NotFound, "");

        Assert.Null(await Gateway().FindCustomerAsync("eshoponweb:a+b@example.com"));
        Assert.EndsWith("customers/lookup.json?reference=eshoponweb%3Aa%2Bb%40example.com",
            Assert.Single(_http.Requests).Url);
    }

    [Theory]
    [InlineData("""{"errors":["First name: cannot be blank."]}""", "First name: cannot be blank.")]
    [InlineData("""{"errors":{"customer":"can't be blank"}}""", "customer: can't be blank")]
    public async Task ReadsBothErrorShapes(string body, string expected)
    {
        _http.Respond(HttpStatusCode.UnprocessableEntity, body);

        var error = await Assert.ThrowsAsync<BillingRejectedException>(
            () => Gateway().CreateCustomerAsync("r", "a", "b", "a@b.c"));

        Assert.Equal(expected, Assert.Single(error.Errors));
    }

    [Fact]
    public async Task RetriesTransientFailuresOnReads()
    {
        _http.Respond(HttpStatusCode.ServiceUnavailable, "");
        _http.Respond(HttpStatusCode.OK, "[]");

        Assert.Empty(await Gateway().ListSubscriptionsAsync(1));
        Assert.Equal(2, _http.Requests.Count);
    }

    [Fact]
    public async Task NeverRepeatsAWrite()
    {
        _http.Respond(HttpStatusCode.ServiceUnavailable, "");

        await Assert.ThrowsAsync<BillingUnavailableException>(() => Gateway().CreateSubscriptionAsync(1, "pro", "r"));
        Assert.Single(_http.Requests);
    }

    [Fact]
    public async Task ReportsRefusedCredentialsWithoutLeakingThem()
    {
        _http.Respond(HttpStatusCode.Unauthorized, "HTTP Basic: Access denied.");

        var error = await Assert.ThrowsAsync<BillingException>(() => Gateway().ListPlansAsync());

        Assert.DoesNotContain("test-key", error.Message);
    }

    [Fact]
    public async Task MakesNoCallWhenNotConfigured()
    {
        await Assert.ThrowsAsync<BillingNotConfiguredException>(
            () => Gateway(new MaxioOptions()).ListPlansAsync());
        Assert.Empty(_http.Requests);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses = new();

        public List<(string Url, string? Authorization, string? Body)> Requests { get; } = new();

        public void Respond(HttpStatusCode status, string body) => _responses.Enqueue((status, body));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString(),
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));

            var (status, body) = _responses.Dequeue();
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
                RequestMessage = request
            };
        }
    }
}
