#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Payments;

public class PayPalPaymentGatewayTests
{
    private const string CaptureJson = """
        {"id":"CAP1","status":"COMPLETED","amount":{"currency_code":"USD","value":"51.00"},"final_capture":true,
         "seller_receivable_breakdown":{"gross_amount":{"currency_code":"USD","value":"51.00"},
           "paypal_fee":{"currency_code":"USD","value":"1.81"},"net_amount":{"currency_code":"USD","value":"49.19"}}}
        """;

    private static readonly CardDetails Card = new("4111111111111111", "2030-12", "123", "Test Shopper",
        new BillingAddress("1 Main St", null, "San Jose", "CA", "95131", "US"));

    private static AuthorizePaymentCommand Command(CardDetails? card = null, string? vault = null) =>
        new("ref-a0", 51.00m, "USD", "eshop-ref-0", "eshop-order-1", "order 1", card, vault);

    private static string OrderJson(string status, string authStatus = "CREATED") => """
        {"id":"ORDER1","status":"@STATUS",
         "payment_source":{"card":{"last_digits":"1111","brand":"VISA"}},
         "purchase_units":[{"payments":{"authorizations":[{"id":"AUTH1","status":"@AUTH",
            "amount":{"currency_code":"USD","value":"51.00"},
            "create_time":"2026-12-10T07:00:00Z","expiration_time":"2027-01-08T07:00:00Z"}]}}]}
        """.Replace("@STATUS", status).Replace("@AUTH", authStatus);

    [Fact]
    public async Task AuthorizeSendsCardWithIdempotencyKeyAndReturnsHold()
    {
        var stub = new PayPalStub((req, body) => PayPalStub.Json(HttpStatusCode.Created, OrderJson("COMPLETED")));
        var gateway = PayPalStub.Gateway(stub);

        var result = await gateway.AuthorizeAsync(Command(Card), CancellationToken.None);

        Assert.Equal(AuthorizationOutcome.Authorized, result.Outcome);
        Assert.Equal("AUTH1", result.AuthorizationId);
        Assert.Equal(51.00m, result.Amount);
        Assert.Equal("1111", result.CardLastDigits);
        var call = Assert.Single(stub.Calls);
        Assert.Equal("ref-a0", call.RequestId);
        Assert.Equal("return=representation", call.Prefer);
        Assert.Contains("\"intent\":\"AUTHORIZE\"", call.Body);
        Assert.Contains("\"value\":\"51.00\"", call.Body);
        Assert.DoesNotContain("verification", call.Body); // nothing asks for a 3-D Secure challenge
    }

    [Fact]
    public async Task AuthorizeWithSavedCardSendsOnlyTheVaultId()
    {
        var stub = new PayPalStub((req, body) => PayPalStub.Json(HttpStatusCode.Created, OrderJson("COMPLETED")));
        var gateway = PayPalStub.Gateway(stub);

        await gateway.AuthorizeAsync(Command(vault: "VAULT123"), CancellationToken.None);

        var body = stub.Calls.Single().Body!;
        Assert.Contains("\"vault_id\":\"VAULT123\"", body);
        Assert.DoesNotContain("\"number\"", body);
    }

    [Fact]
    public async Task AuthorizeCallsAuthorizeOrderWhenCreateReturnsNoAuthorization()
    {
        var stub = new PayPalStub((req, body) => req.RequestUri!.AbsolutePath.EndsWith("/authorize")
            ? PayPalStub.Json(HttpStatusCode.Created, OrderJson("COMPLETED"))
            : PayPalStub.Json(HttpStatusCode.Created, """{"id":"ORDER1","status":"APPROVED"}"""));
        var gateway = PayPalStub.Gateway(stub);

        var result = await gateway.AuthorizeAsync(Command(Card), CancellationToken.None);

        Assert.Equal(AuthorizationOutcome.Authorized, result.Outcome);
        Assert.Equal(1, stub.Count(HttpMethod.Post, "/ORDER1/authorize"));
        Assert.Equal("authorize-ORDER1", stub.Calls.Last().RequestId);
    }

    [Fact]
    public async Task AuthorizeReportsPayerActionRequiredInsteadOfBuildingAnApprovalFlow()
    {
        var stub = new PayPalStub((req, body) => PayPalStub.Json(HttpStatusCode.OK, """{"id":"ORDER1","status":"PAYER_ACTION_REQUIRED"}"""));
        var gateway = PayPalStub.Gateway(stub);

        var result = await gateway.AuthorizeAsync(Command(Card), CancellationToken.None);

        Assert.Equal(AuthorizationOutcome.PayerActionRequired, result.Outcome);
        Assert.Single(stub.Calls);
    }

    [Fact]
    public async Task AuthorizeReplaysWithTheSameKeyWhenTheConnectionFailsAfterSending()
    {
        var sends = 0;
        var stub = new PayPalStub((req, body) => ++sends == 1
            ? PayPalStub.ConnectionReset()
            : PayPalStub.Json(HttpStatusCode.OK, OrderJson("COMPLETED")));
        var gateway = PayPalStub.Gateway(stub);

        var result = await gateway.AuthorizeAsync(Command(Card), CancellationToken.None);

        Assert.Equal(AuthorizationOutcome.Authorized, result.Outcome);
        Assert.Equal(2, stub.Calls.Count);
        Assert.All(stub.Calls, c => Assert.Equal("ref-a0", c.RequestId)); // a replay, never a second order
    }

    [Fact]
    public async Task AuthorizeReportsUnknownWhenTheReplayAlsoFails()
    {
        var stub = new PayPalStub((req, body) => PayPalStub.ConnectionReset());
        var gateway = PayPalStub.Gateway(stub);

        var result = await gateway.AuthorizeAsync(Command(Card), CancellationToken.None);

        Assert.Equal(AuthorizationOutcome.Unknown, result.Outcome);
    }

    [Fact]
    public async Task DeclineIsRejectedWithPayPalDebugIdAndNoCardData()
    {
        var stub = new PayPalStub((req, body) => PayPalStub.Json(HttpStatusCode.UnprocessableEntity, """
            {"name":"UNPROCESSABLE_ENTITY","message":"The requested action could not be performed.","debug_id":"dbg-123",
             "details":[{"issue":"CARD_EXPIRED","field":"/payment_source/card/number","value":"4111111111111111","description":"The card is expired"}]}
            """));
        var gateway = PayPalStub.Gateway(stub);

        var ex = await Assert.ThrowsAsync<PaymentProviderException>(() => gateway.AuthorizeAsync(Command(Card), CancellationToken.None));

        Assert.Equal(PaymentProviderFailure.Rejected, ex.Failure);
        Assert.Equal(422, ex.ProviderStatusCode);
        Assert.Equal("dbg-123", ex.DebugId);
        Assert.Contains("CARD_EXPIRED: The card is expired", ex.Issues);
        Assert.DoesNotContain("4111111111111111", ex.Message);
    }

    [Fact]
    public async Task MerchantCredentialFailureIsNotTheCallersFault()
    {
        var stub = new PayPalStub((req, body) => PayPalStub.Json(HttpStatusCode.Forbidden,
            """{"name":"NOT_AUTHORIZED","message":"Authorization failed.","debug_id":"dbg-9"}"""));
        var gateway = PayPalStub.Gateway(stub);

        var ex = await Assert.ThrowsAsync<PaymentProviderException>(() => gateway.GetAuthorizationAsync("AUTH1", CancellationToken.None));

        Assert.Equal(PaymentProviderFailure.Unavailable, ex.Failure);
    }

    [Fact]
    public async Task CaptureRequestsFinalCaptureAndReturnsFeeAndNet()
    {
        var stub = new PayPalStub((req, body) => PayPalStub.Json(HttpStatusCode.Created, CaptureJson));
        var gateway = PayPalStub.Gateway(stub);

        var capture = await gateway.CaptureAsync("AUTH1", 51.00m, "USD", "inv-1", "ref-c-AUTH1", "ORDER1", CancellationToken.None);

        Assert.Equal("CAP1", capture.CaptureId);
        Assert.Equal(51.00m, capture.Amount);
        Assert.Equal(1.81m, capture.ProviderFee);
        Assert.Equal(49.19m, capture.NetAmount);
        var call = Assert.Single(stub.Calls);
        Assert.Contains("\"final_capture\":true", call.Body);
        Assert.Equal("ref-c-AUTH1", call.RequestId);
        Assert.Equal("return=representation", call.Prefer);
    }

    [Fact]
    public async Task CaptureWhoseConnectionFailsIsSettledFromTheOrderWithoutCapturingTwice()
    {
        var stub = new PayPalStub((req, body) =>
        {
            if (req.Method == HttpMethod.Post) return PayPalStub.ConnectionReset();
            if (req.RequestUri!.AbsolutePath.EndsWith("/v2/checkout/orders/ORDER1"))
            {
                return PayPalStub.Json(HttpStatusCode.OK, "{\"id\":\"ORDER1\",\"status\":\"COMPLETED\",\"purchase_units\":[{\"payments\":{\"captures\":[" + CaptureJson + "]}}]}");
            }
            return PayPalStub.Json(HttpStatusCode.NotFound, "{}");
        });
        var gateway = PayPalStub.Gateway(stub);

        var capture = await gateway.CaptureAsync("AUTH1", 51.00m, "USD", "inv-1", "ref-c-AUTH1", "ORDER1", CancellationToken.None);

        Assert.Equal("CAP1", capture.CaptureId);
        Assert.Equal(1.81m, capture.ProviderFee);
        Assert.Equal(1, stub.Count(HttpMethod.Post, "/capture"));
    }

    [Fact]
    public async Task CaptureThatCannotBeSettledIsReportedAsUnknownNotFailed()
    {
        var stub = new PayPalStub((req, body) => PayPalStub.ConnectionReset());
        var gateway = PayPalStub.Gateway(stub);

        var ex = await Assert.ThrowsAsync<PaymentProviderException>(() =>
            gateway.CaptureAsync("AUTH1", 51.00m, "USD", "inv-1", "ref-c-AUTH1", "ORDER1", CancellationToken.None));

        Assert.Equal(PaymentProviderFailure.OutcomeUnknown, ex.Failure);
        Assert.All(stub.Calls.Where(c => c.Method == HttpMethod.Post), c => Assert.Equal("ref-c-AUTH1", c.RequestId));
    }

    [Fact]
    public async Task RefundReplaysWithTheSameKeyAfterAConnectionFailure()
    {
        var sends = 0;
        var stub = new PayPalStub((req, body) => ++sends == 1
            ? PayPalStub.ConnectionReset()
            : PayPalStub.Json(HttpStatusCode.Created, """{"id":"REF1","status":"COMPLETED","amount":{"currency_code":"USD","value":"5.00"}}"""));
        var gateway = PayPalStub.Gateway(stub);

        var refund = await gateway.RefundAsync("CAP1", 5.00m, "USD", "ref-rf-k1", "rf-k1", "ORDER1", CancellationToken.None);

        Assert.Equal("REF1", refund.RefundId);
        Assert.Equal(5.00m, refund.Amount);
        Assert.Equal(2, stub.Calls.Count);
        Assert.All(stub.Calls, c => Assert.Equal("ref-rf-k1", c.RequestId));
        Assert.Contains("\"value\":\"5.00\"", stub.Calls[0].Body);
    }

    [Fact]
    public async Task VoidWithUnreadableSuccessBodyIsSettledByReadingTheAuthorization()
    {
        var stub = new PayPalStub((req, body) => req.Method == HttpMethod.Post
            ? PayPalStub.Json(HttpStatusCode.OK, "not json")
            : PayPalStub.Json(HttpStatusCode.OK, """{"id":"AUTH1","status":"VOIDED"}"""));
        var gateway = PayPalStub.Gateway(stub);

        var snapshot = await gateway.VoidAsync("AUTH1", "ref-v-AUTH1", CancellationToken.None);

        Assert.Equal("VOIDED", snapshot.Status);
        Assert.Equal(1, stub.Count(HttpMethod.Post, "/void"));
    }

    [Fact]
    public async Task DeleteWhoseConnectionFailsIsSettledByLookingUpTheToken()
    {
        var stub = new PayPalStub((req, body) => req.Method == HttpMethod.Delete
            ? PayPalStub.ConnectionReset()
            : PayPalStub.Json(HttpStatusCode.NotFound,
                """{"name":"RESOURCE_NOT_FOUND","message":"not found","debug_id":"d1"}"""));
        var gateway = PayPalStub.Gateway(stub);

        await gateway.DeleteVaultedCardAsync("TOKEN1", CancellationToken.None);

        Assert.Equal(1, stub.Count(HttpMethod.Delete, "/payment-tokens/TOKEN1"));
        Assert.Equal(1, stub.Count(HttpMethod.Get, "/payment-tokens/TOKEN1"));
    }

    [Fact]
    public async Task VaultCardReturnsTokenCustomerAndSafeDisplayData()
    {
        var stub = new PayPalStub((req, body) => PayPalStub.Json(HttpStatusCode.Created, """
            {"id":"TOKEN1","customer":{"id":"CUST1"},"payment_source":{"card":{"last_digits":"1111","brand":"VISA","expiry":"2030-12"}}}
            """));
        var gateway = PayPalStub.Gateway(stub);

        var card = await gateway.VaultCardAsync(Card, null, "save-1", CancellationToken.None);

        Assert.Equal(new VaultedCard("TOKEN1", "CUST1", "VISA", "1111", "2030-12"), card);
        Assert.Equal("save-1", stub.Calls.Single().RequestId);
        Assert.DoesNotContain("\"customer\"", stub.Calls.Single().Body);
    }

    [Fact]
    public async Task TransactionSearchWalksEveryWindowAndEveryPage()
    {
        var stub = new PayPalStub((req, body) =>
        {
            if (!req.RequestUri!.Query.Contains("balance_affecting_records_only=N"))
            {
                return PayPalStub.Json(HttpStatusCode.BadRequest, "{}"); // non-balance records (holds, voids) must be requested
            }
            var page = req.RequestUri.Query.Contains("page=2") ? 2 : 1;
            var start = Uri.UnescapeDataString(req.RequestUri.Query.Split("start_date=")[1].Split('&')[0]);
            return PayPalStub.Json(HttpStatusCode.OK, """
                {"transaction_details":[{"transaction_info":{"transaction_id":"T-@START-@PAGE","transaction_amount":{"currency_code":"USD","value":"1.00"}}}],
                 "page":@PAGE,"total_pages":2,"last_refreshed_datetime":"2026-12-10T05:00:00Z"}
                """.Replace("@START", start).Replace("@PAGE", page.ToString()));
        });
        var gateway = PayPalStub.Gateway(stub);
        var to = new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);

        var result = await gateway.SearchTransactionsAsync(to.AddDays(-40), to, CancellationToken.None);

        Assert.True(result.Complete);
        Assert.Equal(4, result.PagesRead); // two ≤31-day windows × two pages
        Assert.Equal(4, result.Transactions.Select(t => t.TransactionId).Distinct().Count());
    }

    [Fact]
    public async Task TransactionSearchSaysSoWhenAPageCapCutsItShort()
    {
        var stub = new PayPalStub((req, body) => PayPalStub.Json(HttpStatusCode.OK,
            """{"transaction_details":[{"transaction_info":{"transaction_id":"T1"}}],"total_pages":50}"""));
        var gateway = PayPalStub.Gateway(stub, s => s.MaxReportPages = 3);
        var to = new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);

        var result = await gateway.SearchTransactionsAsync(to.AddDays(-5), to, CancellationToken.None);

        Assert.False(result.Complete);
        Assert.NotNull(result.IncompleteReason);
        Assert.Equal(3, result.PagesRead);
    }

    [Fact]
    public async Task BaseUrlOverrideIsUsedForEveryCallIncludingTheTokenRequest()
    {
        var hosts = new List<string>();
        var handler = new RecordingHandler(hosts);
        var client = new PayPalServerSdk.PayPalServerSdkClient(new HttpClient(handler), new PayPalServerSdk.PayPalServerSdkClientOptions
        {
            Oauth2 = new PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials.OAuth2ClientCredentials { ClientId = "c", ClientSecret = "s" },
            Retry = PayPalServerSdk.Core.Configuration.RetryOptions.Disabled(),
            Server = { Default = { Sandbox = { BaseUrl = "https://paypal-proxy.example.test/base" } } },
        });
        var gateway = new Microsoft.eShopWeb.Infrastructure.Payments.PayPalPaymentGateway(client,
            Microsoft.Extensions.Options.Options.Create(new Microsoft.eShopWeb.Infrastructure.Payments.PayPalSettings { Currency = "USD" }),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Microsoft.eShopWeb.Infrastructure.Payments.PayPalPaymentGateway>.Instance);

        await gateway.GetAuthorizationAsync("AUTH1", CancellationToken.None);

        Assert.Equal(2, hosts.Count);
        Assert.All(hosts, h => Assert.StartsWith("https://paypal-proxy.example.test/base/", h));
        Assert.EndsWith("/v1/oauth2/token", hosts[0]);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly List<string> _urls;
        public RecordingHandler(List<string> urls) => _urls = urls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _urls.Add(request.RequestUri!.GetLeftPart(UriPartial.Path));
            return Task.FromResult(request.RequestUri.AbsolutePath.EndsWith("/oauth2/token")
                ? PayPalStub.Json(HttpStatusCode.OK, """{"access_token":"t","token_type":"Bearer","expires_in":3600}""")
                : PayPalStub.Json(HttpStatusCode.OK, """{"id":"AUTH1","status":"CREATED"}"""));
        }
    }
}
