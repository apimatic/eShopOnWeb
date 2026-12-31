using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioBillingGatewayTests
{
    private readonly StubHandler _stub = new();

    private MaxioBillingGateway CreateGateway(MaxioOptions? options = null)
    {
        options ??= new MaxioOptions { ApiKey = "key", Subdomain = "site", ProductFamilyHandle = "family" };
        var handler = new MaxioHttpHandler(new MaxioThrottle(), NullLogger<MaxioHttpHandler>.Instance)
        {
            InnerHandler = _stub
        };
        var client = new HttpClient(handler) { BaseAddress = options.ResolveBaseAddress() };
        return new MaxioBillingGateway(client, options, new MaxioSiteCache(), NullLogger<MaxioBillingGateway>.Instance);
    }

    [Theory]
    [InlineData(null, "site", "https://site.chargify.com/")]
    [InlineData("http://localhost:9999/api/v1/billing", "site", "http://localhost:9999/api/v1/billing/")]
    [InlineData("https://other.example/", null, "https://other.example/")]
    [InlineData(null, "evil.example/x", null)]
    [InlineData("not a url", "site", null)]
    public void ResolvesTheBaseAddress(string? baseUrl, string? subdomain, string? expected)
    {
        var options = new MaxioOptions { BaseUrl = baseUrl, Subdomain = subdomain };

        Assert.Equal(expected, options.ResolveBaseAddress()?.ToString());
    }

    [Fact]
    public async Task ReportsMissingConfiguration()
    {
        var gateway = CreateGateway(new MaxioOptions());

        await Assert.ThrowsAsync<BillingNotConfiguredException>(() => gateway.ListPlansAsync());
        Assert.Empty(_stub.Requests);
    }

    [Fact]
    public async Task CreatesAnInvoicedSubscriptionAndMapsTheResponse()
    {
        _stub.Respond(HttpStatusCode.Created, """
            {"subscription":{"id":5,"state":"active","reference":"r","product_price_in_cents":29900,"currency":"USD",
             "next_assessment_at":"2027-01-31T22:00:00+05:00","customer":{"id":7},
             "product":{"handle":"pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month"}}}
            """);

        var subscription = await CreateGateway().CreateSubscriptionAsync(7, "pro", "r");

        var (method, path, body) = Assert.Single(_stub.Requests);
        Assert.Equal(HttpMethod.Post, method);
        Assert.Equal("/subscriptions.json", path);
        var sent = JsonDocument.Parse(body!).RootElement.GetProperty("subscription");
        Assert.Equal("pro", sent.GetProperty("product_handle").GetString());
        Assert.Equal(7, sent.GetProperty("customer_id").GetInt64());
        Assert.Equal("r", sent.GetProperty("reference").GetString());
        Assert.Equal("remittance", sent.GetProperty("payment_collection_method").GetString());

        Assert.Equal(29900, subscription.PriceInCents);
        Assert.Equal(7, subscription.CustomerId);
        Assert.Equal("pro", subscription.PlanHandle);
        Assert.Equal(new DateTimeOffset(2027, 1, 31, 22, 0, 0, TimeSpan.FromHours(5)), subscription.NextBillingAt);
    }

    [Fact]
    public async Task RecognizesATakenReference()
    {
        _stub.Respond(HttpStatusCode.UnprocessableEntity, """{"errors":["Reference: must be unique - that value has been taken."]}""");

        await Assert.ThrowsAsync<DuplicateBillingReferenceException>(
            () => CreateGateway().CreateSubscriptionAsync(7, "pro", "r"));
    }

    [Fact]
    public async Task PassesOnValidationErrors()
    {
        _stub.Respond(HttpStatusCode.UnprocessableEntity, """{"errors":{"customer":"can't be blank"}}""");

        var exception = await Assert.ThrowsAsync<BillingRejectedException>(
            () => CreateGateway().CreateSubscriptionAsync(7, "pro", "r"));

        Assert.Equal("customer: can't be blank", Assert.Single(exception.Errors));
    }

    [Fact]
    public async Task TreatsAnUnknownReferenceAsNoCustomer()
    {
        _stub.Respond(HttpStatusCode.NotFound, "");

        Assert.Null(await CreateGateway().FindCustomerByReferenceAsync("eshopweb:a+b@example.com"));
    }

    [Fact]
    public async Task RetriesATransientReadFailure()
    {
        _stub.Respond(HttpStatusCode.ServiceUnavailable, "");
        _stub.Respond(HttpStatusCode.OK, """{"customer":{"id":7,"reference":"r"}}""");

        var customer = await CreateGateway().FindCustomerByReferenceAsync("r");

        Assert.Equal(7, customer!.Id);
        Assert.Equal(2, _stub.Requests.Count);
    }

    [Fact]
    public async Task NeverRetriesAWrite()
    {
        _stub.Respond(HttpStatusCode.ServiceUnavailable, "");

        await Assert.ThrowsAsync<BillingUnavailableException>(
            () => CreateGateway().CreateSubscriptionAsync(7, "pro", "r"));

        Assert.Single(_stub.Requests);
    }

    private class StubHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses = new();

        public List<(HttpMethod Method, string Path, string? Body)> Requests { get; } = new();

        public void Respond(HttpStatusCode status, string body) => _responses.Enqueue((status, body));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri!.AbsolutePath, body));

            var (status, responseBody) = _responses.Dequeue();
            return new HttpResponseMessage(status)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
            };
        }
    }
}
