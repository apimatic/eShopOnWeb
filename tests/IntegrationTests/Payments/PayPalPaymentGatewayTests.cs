using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.Infrastructure.Payments.PayPal;
using Microsoft.Extensions.Logging.Abstractions;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Payments;

/// <summary>Stub at the SDK's HttpClient seam: records every request (body read while still readable).</summary>
public sealed class StubHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, string?, HttpResponseMessage> _responder;

    public StubHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder) => _responder = responder;

    public List<HttpRequestMessage> Requests { get; } = new();
    public List<string?> Bodies { get; } = new();

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content?.ReadAsStringAsync(cancellationToken).Result;
        Requests.Add(request);
        Bodies.Add(body);
        var response = _responder(request, body);
        response.RequestMessage = request;
        return Task.FromResult(response);
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}

public class PayPalPaymentGatewayTests
{
    private const string BaseUrl = "https://paypal.test.local";
    private const string Token = """{"access_token":"t0k","token_type":"Bearer","expires_in":32400}""";

    private static (PayPalPaymentGateway Gateway, StubHandler Handler) Create(Func<HttpRequestMessage, string?, HttpResponseMessage> api)
    {
        var handler = new StubHandler((req, body) => req.RequestUri!.AbsolutePath == "/v1/oauth2/token"
            ? StubHandler.Json(HttpStatusCode.OK, Token)
            : api(req, body));
        var options = new PayPalServerSdkClientOptions
        {
            Oauth2 = new OAuth2ClientCredentials { ClientId = "test-id", ClientSecret = "test-secret" },
            Retry = RetryOptions.Disabled(),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance },
        };
        options.Server.Default.Sandbox.BaseUrl = BaseUrl;
        var client = new PayPalServerSdkClient(new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }, options);
        return (new PayPalPaymentGateway(client, NullLogger<PayPalPaymentGateway>.Instance), handler);
    }

    private const string CaptureJson = """
        {"id":"CAP123","status":"COMPLETED","amount":{"currency_code":"USD","value":"44.99"},"final_capture":true,
         "seller_receivable_breakdown":{"gross_amount":{"currency_code":"USD","value":"44.99"},
           "paypal_fee":{"currency_code":"USD","value":"1.60"},"net_amount":{"currency_code":"USD","value":"43.39"}},
         "create_time":"2026-12-01T12:00:00Z"}
        """;

    [Fact]
    public async Task Capture_SendsFinalCaptureWithIdempotencyKey_ToTheBaseUrlOverride_AndReadsFeeAndNet()
    {
        var (gateway, handler) = Create((_, _) => StubHandler.Json(HttpStatusCode.Created, CaptureJson));

        var capture = await gateway.CaptureAsync("AUTH1", 44.99m, "USD", "eshop-capture-AUTH1", default);

        Assert.Equal("CAP123", capture.Id);
        Assert.Equal(44.99m, capture.Amount);
        Assert.Equal(1.60m, capture.PayPalFee);
        Assert.Equal(43.39m, capture.NetAmount);

        // Token request and the API call both go to PayPal:BaseUrl.
        Assert.All(handler.Requests, r => Assert.Equal("paypal.test.local", r.RequestUri!.Host));
        Assert.Equal("/v1/oauth2/token", handler.Requests[0].RequestUri!.AbsolutePath);
        var call = handler.Requests[1];
        Assert.Equal(HttpMethod.Post, call.Method);
        Assert.Equal("/v2/payments/authorizations/AUTH1/capture", call.RequestUri!.AbsolutePath);
        Assert.Equal("eshop-capture-AUTH1", call.Headers.GetValues("PayPal-Request-Id").Single());
        Assert.Equal("return=representation", call.Headers.GetValues("Prefer").Single());
        Assert.Contains("\"final_capture\":true", handler.Bodies[1]);
        Assert.Contains("\"value\":\"44.99\"", handler.Bodies[1]);
    }

    [Fact]
    public async Task Capture_ConnectionDropped_IsSettledByReplayingTheSameRequestId()
    {
        var calls = 0;
        var (gateway, handler) = Create((_, _) => ++calls == 1
            ? throw new HttpRequestException("connection reset")
            : StubHandler.Json(HttpStatusCode.Created, CaptureJson));

        var capture = await gateway.CaptureAsync("AUTH1", 44.99m, "USD", "eshop-capture-AUTH1", default);

        Assert.Equal("CAP123", capture.Id);
        var posts = handler.Requests.Where(r => r.RequestUri!.AbsolutePath.EndsWith("/capture")).ToList();
        Assert.Equal(2, posts.Count);
        Assert.All(posts, p => Assert.Equal("eshop-capture-AUTH1", p.Headers.GetValues("PayPal-Request-Id").Single()));
    }

    [Fact]
    public async Task Capture_ConnectionDroppedTwice_SurfacesAsUnknownOutcome_NotAFailure()
    {
        var (gateway, _) = Create((_, _) => throw new HttpRequestException("connection reset"));

        await Assert.ThrowsAsync<PaymentOutcomeUnknownException>(() => gateway.CaptureAsync("AUTH1", 44.99m, "USD", "eshop-capture-AUTH1", default));
    }

    [Fact]
    public async Task Capture_Unprocessable_IsRejectedWithPayPalIssuesAndDebugId()
    {
        var (gateway, _) = Create((_, _) => StubHandler.Json(HttpStatusCode.UnprocessableEntity, """
            {"name":"UNPROCESSABLE_ENTITY","message":"The requested action could not be performed.","debug_id":"dbg42",
             "details":[{"issue":"AUTHORIZATION_EXPIRED","description":"Authorization has expired."}]}
            """));

        var ex = await Assert.ThrowsAsync<PaymentGatewayException>(() => gateway.CaptureAsync("AUTH1", 1m, "USD", "k", default));

        Assert.Equal(PaymentGatewayErrorKind.Rejected, ex.Kind);
        Assert.Equal("dbg42", ex.DebugId);
        Assert.Contains("AUTHORIZATION_EXPIRED", ex.Issues);
        Assert.Contains("Authorization has expired.", ex.Message);
    }

    [Fact]
    public async Task Refund_Conflict_IsResentUnderTheSameRequestId()
    {
        var calls = 0;
        var (gateway, handler) = Create((_, _) => ++calls == 1
            ? StubHandler.Json(HttpStatusCode.Conflict, """{"name":"RESOURCE_CONFLICT","message":"busy","debug_id":"d1","details":[{"issue":"PREVIOUS_REQUEST_IN_PROGRESS"}]}""")
            : StubHandler.Json(HttpStatusCode.Created, """{"id":"REF1","status":"COMPLETED","amount":{"currency_code":"USD","value":"5.00"}}"""));

        var refund = await gateway.RefundAsync("CAP1", 5m, "USD", "eshop-refund-CAP1-k-1", "custom", default);

        Assert.Equal("REF1", refund.Id);
        Assert.True(refund.IsCompleted);
        var posts = handler.Requests.Where(r => r.RequestUri!.AbsolutePath.EndsWith("/refund")).ToList();
        Assert.Equal(2, posts.Count);
        Assert.All(posts, p => Assert.Equal("eshop-refund-CAP1-k-1", p.Headers.GetValues("PayPal-Request-Id").Single()));
    }

    [Fact]
    public async Task Authorize_CreatesAnAuthorizeIntentOrder_ThenAuthorizesIt()
    {
        var (gateway, handler) = Create((req, _) => req.RequestUri!.AbsolutePath switch
        {
            "/v2/checkout/orders" => StubHandler.Json(HttpStatusCode.Created,
                """{"id":"ORD1","status":"CREATED","intent":"AUTHORIZE"}"""),
            "/v2/checkout/orders/ORD1/authorize" => StubHandler.Json(HttpStatusCode.Created, """
                {"id":"ORD1","status":"COMPLETED","payment_source":{"card":{"last_digits":"1111","brand":"VISA"}},
                 "purchase_units":[{"payments":{"authorizations":[{"id":"AUTH1","status":"CREATED",
                   "amount":{"currency_code":"USD","value":"44.99"},"create_time":"2026-12-01T12:00:00Z","expiration_time":"2026-12-30T12:00:00Z"}]}}]}
                """),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });

        var result = await gateway.AuthorizeAsync(new GatewayAuthorizeRequest("pay-INV", 44.99m, "USD", "INV", "7",
            PaymentTestHost.TestCard, null, null), default);

        Assert.Equal(GatewayAuthorizationOutcome.Authorized, result.Outcome);
        Assert.Equal("AUTH1", result.Authorization!.Id);
        Assert.Equal(44.99m, result.Authorization.Amount);
        Assert.Equal("1111", result.CardLastDigits);
        var create = handler.Bodies[handler.Requests.FindIndex(r => r.RequestUri!.AbsolutePath == "/v2/checkout/orders")];
        Assert.Contains("\"intent\":\"AUTHORIZE\"", create);
        Assert.Contains("\"value\":\"44.99\"", create);
        Assert.Equal("pay-INV-create", handler.Requests.Single(r => r.RequestUri!.AbsolutePath == "/v2/checkout/orders").Headers.GetValues("PayPal-Request-Id").Single());
        Assert.Equal("pay-INV-authorize", handler.Requests.Single(r => r.RequestUri!.AbsolutePath.EndsWith("/authorize")).Headers.GetValues("PayPal-Request-Id").Single());
    }

    [Fact]
    public async Task Authorize_PayerActionRequired_IsReportedNotFollowed()
    {
        var (gateway, handler) = Create((_, _) => StubHandler.Json(HttpStatusCode.OK, """{"id":"ORD1","status":"PAYER_ACTION_REQUIRED"}"""));

        var result = await gateway.AuthorizeAsync(new GatewayAuthorizeRequest("pay-INV", 1m, "USD", "INV", "7", PaymentTestHost.TestCard, null, null), default);

        Assert.Equal(GatewayAuthorizationOutcome.PayerActionRequired, result.Outcome);
        Assert.DoesNotContain(handler.Requests, r => r.RequestUri!.AbsolutePath.EndsWith("/authorize"));
    }

    [Fact]
    public async Task Authorize_UnknownAuthorizeOutcome_IsSettledByReadingTheOrder()
    {
        var (gateway, _) = Create((req, _) => req.RequestUri!.AbsolutePath switch
        {
            "/v2/checkout/orders" => StubHandler.Json(HttpStatusCode.Created, """{"id":"ORD1","status":"CREATED"}"""),
            "/v2/checkout/orders/ORD1/authorize" => throw new HttpRequestException("reset"),
            "/v2/checkout/orders/ORD1" => StubHandler.Json(HttpStatusCode.OK, """
                {"id":"ORD1","status":"COMPLETED","purchase_units":[{"payments":{"authorizations":[{"id":"AUTH1","status":"CREATED",
                 "amount":{"currency_code":"USD","value":"1.00"}}]}}]}
                """),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });

        var result = await gateway.AuthorizeAsync(new GatewayAuthorizeRequest("pay-INV", 1m, "USD", "INV", "7", PaymentTestHost.TestCard, null, null), default);

        Assert.Equal("AUTH1", result.Authorization!.Id);
    }

    [Fact]
    public async Task Vault_SavesCardUnderPayPalCustomer_AndNeverReturnsTheNumber()
    {
        var (gateway, handler) = Create((_, _) => StubHandler.Json(HttpStatusCode.Created, """
            {"id":"VAULT1","customer":{"id":"CUST1"},"payment_source":{"card":{"brand":"VISA","last_digits":"1111","expiry":"2030-12"}}}
            """));

        var card = await gateway.VaultCardAsync(PaymentTestHost.TestCard, null, "eshop-abc", "vault-abc-k", default);

        Assert.Equal("VAULT1", card.VaultId);
        Assert.Equal("CUST1", card.PayPalCustomerId);
        Assert.Equal("1111", card.LastDigits);
        Assert.Contains("\"merchant_customer_id\":\"eshop-abc\"", handler.Bodies.Last());
    }

    [Fact]
    public async Task DeleteVaultedCard_NotFoundCountsAsDeleted()
    {
        var (gateway, _) = Create((_, _) => StubHandler.Json(HttpStatusCode.NotFound, """{"name":"RESOURCE_NOT_FOUND","message":"gone","debug_id":"d"}"""));

        await gateway.DeleteVaultedCardAsync("VAULT1", default);
    }

    [Fact]
    public async Task SearchTransactions_MapsRecordsAndPaging()
    {
        var (gateway, handler) = Create((_, _) => StubHandler.Json(HttpStatusCode.OK, """
            {"transaction_details":[{"transaction_info":{"transaction_id":"CAP1","transaction_event_code":"T0006","transaction_status":"S",
              "transaction_amount":{"currency_code":"USD","value":"44.99"},"fee_amount":{"currency_code":"USD","value":"-1.60"},
              "invoice_id":"ESHOP-7-1-abcdef123456","transaction_initiation_date":"2026-12-01T12:00:00+0000"}}],
             "page":2,"total_items":501,"total_pages":2,"last_refreshed_datetime":"2026-12-02T00:00:00+0000"}
            """));

        var page = await gateway.SearchTransactionsAsync(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero),
            new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero), 2, 500, default);

        var t = Assert.Single(page.Transactions);
        Assert.Equal("CAP1", t.TransactionId);
        Assert.Equal(44.99m, t.Amount);
        Assert.Equal(2, page.TotalPages);
        var query = handler.Requests.Last().RequestUri!.Query;
        Assert.Contains("start_date=2026-11-01T00%3A00%3A00Z", query.Replace(":", "%3A"));
        Assert.Contains("page=2", query);
    }

    private static Func<HttpRequestMessage, string?, HttpResponseMessage> FirstPostDrops(Func<HttpRequestMessage, HttpResponseMessage> then)
    {
        var dropped = false;
        return (req, _) =>
        {
            if (req.Method == HttpMethod.Post && !dropped)
            {
                dropped = true;
                throw new HttpRequestException("connection reset");
            }
            return then(req);
        };
    }

    private static List<string> RequestIds(StubHandler handler, string pathSuffix) => handler.Requests
        .Where(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith(pathSuffix))
        .Select(r => r.Headers.GetValues("PayPal-Request-Id").Single()).ToList();

    [Fact]
    public async Task CreateOrder_ConnectionDropped_IsReplayedWithTheSameRequestId()
    {
        var (gateway, handler) = Create(FirstPostDrops(_ => StubHandler.Json(HttpStatusCode.Created, """
            {"id":"ORD1","status":"COMPLETED","purchase_units":[{"payments":{"authorizations":[{"id":"AUTH1","status":"CREATED","amount":{"currency_code":"USD","value":"1.00"}}]}}]}
            """)));

        var result = await gateway.AuthorizeAsync(new GatewayAuthorizeRequest("pay-INV", 1m, "USD", "INV", "7", PaymentTestHost.TestCard, null, null), default);

        Assert.Equal("AUTH1", result.Authorization!.Id);
        Assert.Equal(new[] { "pay-INV-create", "pay-INV-create" }, RequestIds(handler, "/v2/checkout/orders"));
    }

    [Fact]
    public async Task Reauthorize_ConnectionDropped_IsReplayedWithTheSameRequestId()
    {
        var (gateway, handler) = Create(FirstPostDrops(_ => StubHandler.Json(HttpStatusCode.Created,
            """{"id":"AUTH2","status":"CREATED","amount":{"currency_code":"USD","value":"1.00"}}""")));

        var renewed = await gateway.ReauthorizeAsync("AUTH1", 1m, "USD", "eshop-reauth-AUTH1", default);

        Assert.Equal("AUTH2", renewed.Id);
        Assert.Equal(new[] { "eshop-reauth-AUTH1", "eshop-reauth-AUTH1" }, RequestIds(handler, "/reauthorize"));
    }

    [Fact]
    public async Task Void_ConnectionDropped_IsSettledByReadingTheAuthorization()
    {
        var (gateway, handler) = Create(FirstPostDrops(_ => StubHandler.Json(HttpStatusCode.OK, """{"id":"AUTH1","status":"VOIDED"}""")));

        var voided = await gateway.VoidAsync("AUTH1", "eshop-void-AUTH1", default);

        Assert.True(voided.IsVoided);
        Assert.Contains(handler.Requests, r => r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath == "/v2/payments/authorizations/AUTH1");
    }

    [Fact]
    public async Task Refund_ConnectionDropped_IsReplayedWithTheSameRequestId()
    {
        var (gateway, handler) = Create(FirstPostDrops(_ => StubHandler.Json(HttpStatusCode.Created,
            """{"id":"REF1","status":"COMPLETED","amount":{"currency_code":"USD","value":"5.00"}}""")));

        var refund = await gateway.RefundAsync("CAP1", 5m, "USD", "eshop-refund-CAP1-k-1", "custom", default);

        Assert.Equal("REF1", refund.Id);
        Assert.Equal(new[] { "eshop-refund-CAP1-k-1", "eshop-refund-CAP1-k-1" }, RequestIds(handler, "/refund"));
    }

    [Fact]
    public async Task VaultCard_ConnectionDropped_IsReplayedWithTheSameRequestId()
    {
        var (gateway, handler) = Create(FirstPostDrops(_ => StubHandler.Json(HttpStatusCode.Created,
            """{"id":"VAULT1","customer":{"id":"CUST1"},"payment_source":{"card":{"brand":"VISA","last_digits":"1111"}}}""")));

        var card = await gateway.VaultCardAsync(PaymentTestHost.TestCard, null, "eshop-abc", "vault-abc-k", default);

        Assert.Equal("VAULT1", card.VaultId);
        Assert.Equal(new[] { "vault-abc-k", "vault-abc-k" }, RequestIds(handler, "/v3/vault/payment-tokens"));
    }

    [Fact]
    public async Task DeleteVaultedCard_ConnectionDropped_IsSettledByLookingTheTokenUp()
    {
        var (gateway, handler) = Create((req, _) => req.Method == HttpMethod.Delete
            ? throw new HttpRequestException("connection reset")
            : StubHandler.Json(HttpStatusCode.NotFound, """{"name":"RESOURCE_NOT_FOUND","message":"gone","debug_id":"d"}"""));

        await gateway.DeleteVaultedCardAsync("VAULT1", default);

        Assert.Contains(handler.Requests, r => r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath == "/v3/vault/payment-tokens/VAULT1");
    }

    [Fact]
    public async Task RefusedCredentials_SurfaceAsProviderAuthentication()
    {
        var handler = new StubHandler((_, _) => StubHandler.Json(HttpStatusCode.Unauthorized, """{"error":"invalid_client"}"""));
        var options = new PayPalServerSdkClientOptions
        {
            Oauth2 = new OAuth2ClientCredentials { ClientId = "bad", ClientSecret = "bad" },
            Retry = RetryOptions.Disabled(),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance },
        };
        options.Server.Default.Sandbox.BaseUrl = BaseUrl;
        var gateway = new PayPalPaymentGateway(new PayPalServerSdkClient(new HttpClient(handler), options), NullLogger<PayPalPaymentGateway>.Instance);

        var ex = await Assert.ThrowsAsync<PaymentGatewayException>(() => gateway.GetAuthorizationAsync("AUTH1", default));

        Assert.Equal(PaymentGatewayErrorKind.ProviderAuthentication, ex.Kind);
    }
}
