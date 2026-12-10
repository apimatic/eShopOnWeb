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
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PayPalServerSdk;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Payments;

/// <summary>Stub transport: answers by path and keeps every request with its body (read while still readable).</summary>
public sealed class StubHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, int, HttpResponseMessage> _responder;
    private readonly Dictionary<string, int> _counts = new();

    public StubHandler(Func<HttpRequestMessage, int, HttpResponseMessage> responder) => _responder = responder;

    public List<(HttpRequestMessage Request, string? Body)> Requests { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add((request, body));
        var key = request.Method + " " + request.RequestUri!.AbsolutePath;
        _counts[key] = _counts.TryGetValue(key, out var n) ? n + 1 : 1;
        var response = _responder(request, _counts[key]);
        response.RequestMessage = request;
        return response;
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Token() =>
        Json(HttpStatusCode.OK, """{"access_token":"test-token","token_type":"Bearer","expires_in":3600}""");

    public IEnumerable<(HttpRequestMessage Request, string? Body)> To(string pathSuffix) =>
        Requests.Where(r => r.Request.RequestUri!.AbsolutePath.EndsWith(pathSuffix, StringComparison.Ordinal));
}

public class PayPalPaymentGatewayTests
{
    private static readonly Dictionary<string, string?> ValidSettings = new()
    {
        ["PayPal:ClientId"] = "test-client-id",
        ["PayPal:ClientSecret"] = "test-client-secret",
        ["PayPal:Environment"] = "sandbox",
        ["PayPal:Currency"] = "USD",
    };

    private static IPaymentGateway BuildGateway(StubHandler stub, Dictionary<string, string?>? overrides = null)
    {
        var values = new Dictionary<string, string?>(ValidSettings);
        foreach (var kv in overrides ?? new()) values[kv.Key] = kv.Value;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddLogging();
        services.AddPayPalPayments(configuration);
        // Swap the transport of the SDK's own named HttpClient for the stub (the real registration stays in place).
        services.AddHttpClient(PayPalServerSdk.ServiceCollectionExtensions.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => stub);
        return services.BuildServiceProvider().GetRequiredService<IPaymentGateway>();
    }

    private const string AuthorizedOrderJson = """
        {"id":"ORDER1","status":"COMPLETED",
         "payment_source":{"card":{"last_digits":"1111","brand":"VISA"}},
         "purchase_units":[{"payments":{"authorizations":[{"id":"AUTH1","status":"CREATED",
            "amount":{"currency_code":"USD","value":"36.50"},
            "create_time":"2026-12-01T12:00:00Z","expiration_time":"2026-12-30T12:00:00Z"}]}}]}
        """;

    private static AuthorizePaymentCommand Command(string? vaultId = null) =>
        new("rid-123", 7, "eshop-7-rid-123", 36.50m, "USD", "eShopOnWeb order 7",
            vaultId is null ? PaymentTestHarness.TestCard() : null, vaultId);

    [Fact]
    public async Task Authorize_SendsIdempotencyKeyAndRepresentation_AndMapsTheHold()
    {
        var stub = new StubHandler((req, _) => req.RequestUri!.AbsolutePath switch
        {
            "/v1/oauth2/token" => StubHandler.Token(),
            "/v2/checkout/orders" => StubHandler.Json(HttpStatusCode.Created, AuthorizedOrderJson),
            _ => StubHandler.Json(HttpStatusCode.NotFound, "{}"),
        });

        var result = await BuildGateway(stub).AuthorizeAsync(Command(), CancellationToken.None);

        Assert.Equal("AUTH1", result.AuthorizationId);
        Assert.Equal("CREATED", result.AuthorizationStatus);
        Assert.Equal(36.50m, result.Amount);
        Assert.Equal("VISA", result.CardBrand);

        var (request, body) = stub.To("/v2/checkout/orders").Single();
        Assert.Equal("rid-123", request.Headers.GetValues("PayPal-Request-Id").Single());
        Assert.Equal("return=representation", request.Headers.GetValues("Prefer").Single());
        Assert.Contains("\"intent\":\"AUTHORIZE\"", body);
        Assert.Contains("\"value\":\"36.50\"", body);
        Assert.Contains("\"invoice_id\":\"eshop-7-rid-123\"", body);
    }

    [Fact]
    public async Task Authorize_WithSavedCard_SendsOnlyTheVaultId()
    {
        var stub = new StubHandler((req, _) => req.RequestUri!.AbsolutePath == "/v1/oauth2/token"
            ? StubHandler.Token()
            : StubHandler.Json(HttpStatusCode.Created, AuthorizedOrderJson));

        await BuildGateway(stub).AuthorizeAsync(Command(vaultId: "TOKEN9"), CancellationToken.None);

        var body = stub.To("/v2/checkout/orders").Single().Body!;
        Assert.Contains("\"vault_id\":\"TOKEN9\"", body);
        Assert.DoesNotContain("\"number\"", body);
    }

    [Fact]
    public async Task Authorize_PayerActionRequired_StopsWithoutAuthorizing()
    {
        var stub = new StubHandler((req, _) => req.RequestUri!.AbsolutePath == "/v1/oauth2/token"
            ? StubHandler.Token()
            : StubHandler.Json(HttpStatusCode.OK, """{"id":"ORDER2","status":"PAYER_ACTION_REQUIRED"}"""));

        var ex = await Assert.ThrowsAsync<PaymentException>(() => BuildGateway(stub).AuthorizeAsync(Command(), CancellationToken.None));

        Assert.Equal(PaymentErrorCode.PayerActionRequired, ex.Code);
        Assert.Empty(stub.To("/authorize"));
    }

    [Fact]
    public async Task Authorize_DeniedAuthorization_IsADecline()
    {
        var denied = AuthorizedOrderJson.Replace("\"status\":\"CREATED\"", "\"status\":\"DENIED\"");
        var stub = new StubHandler((req, _) => req.RequestUri!.AbsolutePath == "/v1/oauth2/token"
            ? StubHandler.Token()
            : StubHandler.Json(HttpStatusCode.Created, denied));

        var ex = await Assert.ThrowsAsync<PaymentException>(() => BuildGateway(stub).AuthorizeAsync(Command(), CancellationToken.None));
        Assert.Equal(PaymentErrorCode.Declined, ex.Code);
    }

    private const string CaptureJson = """
        {"id":"CAP1","status":"COMPLETED","amount":{"currency_code":"USD","value":"36.50"},
         "seller_receivable_breakdown":{"gross_amount":{"currency_code":"USD","value":"36.50"},
            "paypal_fee":{"currency_code":"USD","value":"1.56"},"net_amount":{"currency_code":"USD","value":"34.94"}},
         "create_time":"2026-12-01T12:00:00Z"}
        """;

    [Fact]
    public async Task Capture_ConnectionDropped_IsReplayedWithTheSamePayPalRequestId()
    {
        var stub = new StubHandler((req, n) =>
        {
            if (req.RequestUri!.AbsolutePath == "/v1/oauth2/token") return StubHandler.Token();
            if (n == 1) throw new HttpRequestException("connection reset");
            return StubHandler.Json(HttpStatusCode.Created, CaptureJson);
        });

        var capture = await BuildGateway(stub).CaptureAsync("AUTH1", 36.50m, "USD", "inv", "capture-AUTH1", CancellationToken.None);

        Assert.Equal("CAP1", capture.CaptureId);
        Assert.Equal(1.56m, capture.ProviderFee);
        Assert.Equal(34.94m, capture.NetAmount);
        var sends = stub.To("/v2/payments/authorizations/AUTH1/capture").ToList();
        Assert.Equal(2, sends.Count);
        Assert.All(sends, s => Assert.Equal("capture-AUTH1", s.Request.Headers.GetValues("PayPal-Request-Id").Single()));
        Assert.Contains("\"final_capture\":true", sends[0].Body);
    }

    [Fact]
    public async Task Capture_StillInconclusiveAfterReplay_IsAnUnknownOutcome()
    {
        var stub = new StubHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/v1/oauth2/token") return StubHandler.Token();
            throw new HttpRequestException("connection reset");
        });

        var ex = await Assert.ThrowsAsync<PaymentException>(() =>
            BuildGateway(stub).CaptureAsync("AUTH1", 36.50m, "USD", "inv", "capture-AUTH1", CancellationToken.None));

        Assert.Equal(PaymentErrorCode.OutcomeUnknown, ex.Code);
        Assert.Equal(2, stub.To("/capture").Count());
    }

    [Fact]
    public async Task Void_ConnectionDropped_IsSettledByReadingTheAuthorizationBack()
    {
        var stub = new StubHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/v1/oauth2/token") return StubHandler.Token();
            if (req.Method == HttpMethod.Post) throw new HttpRequestException("connection reset");
            return StubHandler.Json(HttpStatusCode.OK, """{"id":"AUTH1","status":"VOIDED"}""");
        });

        var state = await BuildGateway(stub).VoidAsync("AUTH1", "void-AUTH1", CancellationToken.None);

        Assert.Equal("VOIDED", state.Status);
        Assert.Single(stub.To("/v2/payments/authorizations/AUTH1/void")); // settled by the read, not re-sent
    }

    [Fact]
    public async Task DeleteCard_ConnectionDropped_IsSettledByReadingTheTokenBack()
    {
        var stub = new StubHandler((req, _) =>
        {
            if (req.RequestUri!.AbsolutePath == "/v1/oauth2/token") return StubHandler.Token();
            if (req.Method == HttpMethod.Delete) throw new HttpRequestException("connection reset");
            return StubHandler.Json(HttpStatusCode.NotFound,
                """{"name":"RESOURCE_NOT_FOUND","message":"not found","debug_id":"dbg"}""");
        });

        await BuildGateway(stub).DeleteSavedCardAsync("TOKEN1", CancellationToken.None); // no throw: 404 means deleted

        Assert.Contains(stub.Requests, r => r.Request.Method == HttpMethod.Get && r.Request.RequestUri!.AbsolutePath == "/v3/vault/payment-tokens/TOKEN1");
    }

    [Fact]
    public async Task Refund_Rejected_CarriesPayPalIssueAndDebugId()
    {
        var stub = new StubHandler((req, _) => req.RequestUri!.AbsolutePath == "/v1/oauth2/token"
            ? StubHandler.Token()
            : StubHandler.Json(HttpStatusCode.UnprocessableEntity,
                """{"name":"UNPROCESSABLE_ENTITY","message":"The requested action could not be performed.","debug_id":"dbg-42","details":[{"issue":"REFUND_AMOUNT_EXCEEDED","description":"too much"}]}"""));

        var ex = await Assert.ThrowsAsync<PaymentException>(() =>
            BuildGateway(stub).RefundAsync("CAP1", 999m, "USD", "inv", "refund-1", null, CancellationToken.None));

        Assert.Equal(PaymentErrorCode.ProviderRejected, ex.Code);
        Assert.Equal("dbg-42", ex.ProviderDebugId);
        Assert.Equal("REFUND_AMOUNT_EXCEEDED", ex.ProviderIssue);
        Assert.Single(stub.To("/refund")); // a definite refusal is never replayed
    }

    [Fact]
    public async Task BaseUrlOverride_IsUsedForEveryCall_IncludingTheTokenRequest()
    {
        var stub = new StubHandler((req, _) => req.RequestUri!.AbsolutePath == "/mock/v1/oauth2/token"
            ? StubHandler.Token()
            : StubHandler.Json(HttpStatusCode.Created, AuthorizedOrderJson));

        await BuildGateway(stub, new() { ["PayPal:BaseUrl"] = "https://paypal-proxy.example.test/mock" })
            .AuthorizeAsync(Command(), CancellationToken.None);

        Assert.All(stub.Requests, r => Assert.Equal("paypal-proxy.example.test", r.Request.RequestUri!.Host));
        Assert.Contains(stub.Requests, r => r.Request.RequestUri!.AbsolutePath == "/mock/v1/oauth2/token");
        Assert.Contains(stub.Requests, r => r.Request.RequestUri!.AbsolutePath == "/mock/v2/checkout/orders");
    }

    [Fact]
    public async Task SaveCard_CreatesSetupTokenThenPaymentToken()
    {
        var stub = new StubHandler((req, _) => req.RequestUri!.AbsolutePath switch
        {
            "/v1/oauth2/token" => StubHandler.Token(),
            "/v3/vault/setup-tokens" => StubHandler.Json(HttpStatusCode.Created,
                """{"id":"SETUP1","status":"APPROVED","customer":{"id":"CUST1"},"payment_source":{"card":{"last_digits":"1111","brand":"VISA","expiry":"2030-12"}}}"""),
            "/v3/vault/payment-tokens" => StubHandler.Json(HttpStatusCode.Created,
                """{"id":"TOKEN1","customer":{"id":"CUST1"},"payment_source":{"card":{"last_digits":"1111","brand":"VISA","expiry":"2030-12"}}}"""),
            _ => StubHandler.Json(HttpStatusCode.NotFound, "{}"),
        });

        var saved = await BuildGateway(stub).SaveCardAsync(PaymentTestHarness.TestCard(), null, "rid", CancellationToken.None);

        Assert.Equal("TOKEN1", saved.TokenId);
        Assert.Equal("CUST1", saved.CustomerId);
        Assert.Equal("1111", saved.LastDigits);
        var tokenBody = stub.To("/v3/vault/payment-tokens").Single().Body!;
        Assert.Contains("\"SETUP1\"", tokenBody);
        Assert.Contains("\"SETUP_TOKEN\"", tokenBody);
    }

    [Theory]
    [InlineData("PayPal:ClientSecret")]
    [InlineData("PayPal:ClientId")]
    [InlineData("PayPal:Currency")]
    [InlineData("PayPal:Environment")]
    public void MissingSetting_RefusesToStart_NamingTheKeyButNoValue(string key)
    {
        var values = new Dictionary<string, string?>(ValidSettings) { [key] = " " };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        var ex = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddPayPalPayments(configuration));

        Assert.Contains(key, ex.Message);
        Assert.DoesNotContain("test-client-secret", ex.Message);
        Assert.DoesNotContain("test-client-id", ex.Message);
    }

    [Fact]
    public void NonSandboxEnvironment_WithoutBaseUrl_RefusesToStart()
    {
        var values = new Dictionary<string, string?>(ValidSettings) { ["PayPal:Environment"] = "live" };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        var ex = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddPayPalPayments(configuration));
        Assert.Contains("PayPal:BaseUrl", ex.Message);
    }

    [Fact]
    public void SearchTimes_AreWholeSecondRfc3339InUtc()
    {
        var t = new DateTimeOffset(2026, 12, 1, 10, 30, 15, 500, TimeSpan.FromHours(2));
        Assert.Equal("2026-12-01T08:30:15Z", PayPalPaymentGateway.FormatSearchTime(t, roundUp: false));
        Assert.Equal("2026-12-01T08:30:16Z", PayPalPaymentGateway.FormatSearchTime(t, roundUp: true));
        Assert.Equal("36.50", PayPalPaymentGateway.FormatAmount(36.5m));
    }
}
