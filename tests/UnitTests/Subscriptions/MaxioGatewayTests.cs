using System.Net;
using System.Text;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Subscriptions;

public sealed class StubHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

    public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

    public List<HttpRequestMessage> Requests { get; } = new();
    public List<string?> Bodies { get; } = new();
    public HttpRequestMessage LastRequest => Requests[^1];
    public string? LastBody => Bodies[^1];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add(request);
        Bodies.Add(request.Content is null ? null : request.Content.ReadAsStringAsync(ct).GetAwaiter().GetResult());
        var response = _responder(request);
        response.RequestMessage = request;
        return Task.FromResult(response);
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };
}

public sealed class MaxioGatewayTests
{
    private static MaxioGateway Gateway(StubHandler handler) =>
        new(new MaxioAdvancedBillingClient(new HttpClient(handler), new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" }
        }), NullLogger<MaxioGateway>.Instance);

    [Fact]
    public async Task CreateSubscription_SendsHandlesCustomerAndRemittance_AndUnwrapsResponse()
    {
        var handler = new StubHandler(_ => StubHandler.Json(HttpStatusCode.OK,
            """
            {"subscription":{"id":123,"state":"active","product_price_in_cents":29900,
             "current_period_ends_at":"2027-01-21T00:00:00Z","reference":"claim-1",
             "product":{"handle":"eshop-pro","name":"Pro Plan"}}}
            """));
        var gateway = Gateway(handler);

        var response = await gateway.CreateSubscriptionAsync(
            "eshop-pro", "price-point-handle", 42, "claim-1", CancellationToken.None);

        Assert.Equal(HttpMethod.Post, handler.LastRequest.Method);
        Assert.EndsWith("/subscriptions.json", handler.LastRequest.RequestUri!.AbsolutePath);
        Assert.Contains("\"product_handle\":\"eshop-pro\"", handler.LastBody);
        Assert.Contains("\"product_price_point_handle\":\"price-point-handle\"", handler.LastBody);
        Assert.Contains("\"customer_id\":42", handler.LastBody);
        Assert.Contains("\"reference\":\"claim-1\"", handler.LastBody);
        Assert.Contains("\"payment_collection_method\":\"remittance\"", handler.LastBody);
        Assert.Equal(123, response.Subscription?.Id);
        Assert.Equal("eshop-pro", response.Subscription?.Product?.Handle);
    }

    [Fact]
    public async Task CreateSubscription_Typed422_IsCallerErrorAndNotUnknown()
    {
        var handler = new StubHandler(_ => StubHandler.Json(HttpStatusCode.UnprocessableEntity,
            """{"errors":["No payment method was on file"]}"""));
        var gateway = Gateway(handler);

        var ex = await Assert.ThrowsAsync<MaxioServiceException>(() =>
            gateway.CreateSubscriptionAsync("eshop-pro", "pp", 42, "claim-1", CancellationToken.None));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, ex.StatusCode);
        Assert.False(ex.OutcomeUnknown);
    }

    [Fact]
    public async Task CreateSubscription_ConnectionFailure_IsUnknownOutcome()
    {
        var handler = new StubHandler(_ => throw new HttpRequestException("connection reset"));
        var gateway = Gateway(handler);

        var ex = await Assert.ThrowsAsync<MaxioServiceException>(() =>
            gateway.CreateSubscriptionAsync("eshop-pro", "pp", 42, "claim-1", CancellationToken.None));

        Assert.True(ex.OutcomeUnknown);
    }

    [Fact]
    public async Task CreateCustomer_PostsCustomerEnvelopeAndReference()
    {
        var handler = new StubHandler(_ => StubHandler.Json(HttpStatusCode.OK,
            """{"customer":{"id":42,"reference":"eshop-user:1"}}"""));
        var gateway = Gateway(handler);

        var response = await gateway.CreateCustomerAsync(
            "eshop-user:1", "demouser@microsoft.com", CancellationToken.None);

        Assert.Contains("\"customer\":", handler.LastBody);
        Assert.Contains("\"email\":\"demouser@microsoft.com\"", handler.LastBody);
        Assert.Contains("\"reference\":\"eshop-user:1\"", handler.LastBody);
        Assert.Equal(42, response.Customer?.Id);
    }

    [Fact]
    public async Task MalformedSuccessBody_IsTranslatedNotLeaked()
    {
        var handler = new StubHandler(_ => StubHandler.Json(HttpStatusCode.OK,
            """{"subscription":"not-an-object"}"""));
        var gateway = Gateway(handler);

        var ex = await Assert.ThrowsAsync<MaxioServiceException>(() =>
            gateway.ReadSubscriptionAsync(123, CancellationToken.None));

        Assert.Equal(HttpStatusCode.OK, ex.StatusCode);
        Assert.IsType<ResponseDeserializationException>(ex.InnerException);
    }
}
