using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Payments;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Payments;

public class PaymentFlowTests
{
    private static PayCommand Card() => new(new CardInput("A B", "4111111111111111", "2030-12", "123", null), null);

    [Fact]
    public async Task BaseUrlIsUsedVerbatimForTheTokenRequestAndEveryCall()
    {
        using var h = new PaymentHarness("http://paypal.stub:8089/gateway/");
        h.Stub.Responder = c => c.Path.EndsWith("/v2/checkout/orders") ? (HttpStatusCode.Created, PaymentHarness.OrderWithAuthorization()) : null;
        var id = await h.SeedOrder("buyer");
        using var s = h.Scope();
        await s.ServiceProvider.GetRequiredService<PaymentService>().PayAsync("buyer", id, Card());

        Assert.All(h.Stub.Calls, c => Assert.Equal("paypal.stub:8089", c.Uri.Authority));
        Assert.Equal("/gateway/v1/oauth2/token", h.Stub.Calls[0].Path);
        Assert.Contains(h.Stub.Calls, c => c.Path == "/gateway/v2/checkout/orders");
    }

    [Fact]
    public async Task PayAuthorizesExactlyTheOrderTotalAndRecordsTheHold()
    {
        using var h = new PaymentHarness();
        h.Stub.Responder = c => c.Path.EndsWith("/v2/checkout/orders") ? (HttpStatusCode.Created, PaymentHarness.OrderWithAuthorization()) : null;
        var id = await h.SeedOrder("buyer");   // 2 x 19.50
        using var s = h.Scope();
        var view = await s.ServiceProvider.GetRequiredService<PaymentService>().PayAsync("buyer", id, Card());

        var create = h.Stub.Calls.Single(c => c.Path.EndsWith("/v2/checkout/orders"));
        using var doc = JsonDocument.Parse(create.Body!);
        var pu = doc.RootElement.GetProperty("purchase_units")[0].GetProperty("amount");
        Assert.Equal("39.00", pu.GetProperty("value").GetString());
        Assert.Equal("USD", pu.GetProperty("currency_code").GetString());
        Assert.Equal("AUTHORIZE", doc.RootElement.GetProperty("intent").GetString());
        Assert.NotNull(create.RequestId);
        Assert.Equal("Authorized", view.Status);
        Assert.Equal("AUTH1", view.Payment!.AuthorizationId);
        Assert.Equal("1111", view.Payment.CardLast4);
    }

    [Fact]
    public async Task RepeatedPayDoesNotAuthorizeTwice()
    {
        using var h = new PaymentHarness();
        h.Stub.Responder = c => c.Path.EndsWith("/v2/checkout/orders") ? (HttpStatusCode.Created, PaymentHarness.OrderWithAuthorization()) : null;
        var id = await h.SeedOrder("buyer");
        using var s = h.Scope();
        var svc = s.ServiceProvider.GetRequiredService<PaymentService>();
        await Task.WhenAll(svc.PayAsync("buyer", id, Card()), Task.Run(() => svc.PayAsync("buyer", id, Card())));
        await svc.PayAsync("buyer", id, Card());
        Assert.Single(h.Stub.Calls, c => c.Path.EndsWith("/v2/checkout/orders"));
    }

    [Fact]
    public async Task AnotherShopperCannotPayOrFindMyOrder()
    {
        using var h = new PaymentHarness();
        var id = await h.SeedOrder("buyer");
        using var s = h.Scope();
        var ex = await Assert.ThrowsAsync<PaymentException>(() => s.ServiceProvider.GetRequiredService<PaymentService>().PayAsync("mallory", id, Card()));
        Assert.Equal(PaymentErrorKind.NotFound, ex.Kind);
    }

    [Fact]
    public async Task PayerActionRequiredStopsWithoutAuthorizing()
    {
        using var h = new PaymentHarness();
        h.Stub.Responder = c => c.Path.EndsWith("/v2/checkout/orders")
            ? (HttpStatusCode.Created, """{"id":"PPORDER1","status":"PAYER_ACTION_REQUIRED","links":[{"href":"https://x/approve","rel":"payer-action"}]}""") : null;
        var id = await h.SeedOrder("buyer");
        using var s = h.Scope();
        var ex = await Assert.ThrowsAsync<PaymentException>(() => s.ServiceProvider.GetRequiredService<PaymentService>().PayAsync("buyer", id, Card()));
        Assert.Equal(PaymentErrorKind.PayerActionRequired, ex.Kind);
        Assert.DoesNotContain(h.Stub.Calls, c => c.Path.Contains("/authorize"));
        Assert.Equal(OrderStatus.AwaitingPayment, (await s.ServiceProvider.GetRequiredService<CatalogContext>().Orders.SingleAsync()).Status);
    }

    private const string CaptureJson = """{"id":"CAP1","status":"COMPLETED","amount":{"currency_code":"USD","value":"39.00"},"seller_receivable_breakdown":{"gross_amount":{"currency_code":"USD","value":"39.00"},"paypal_fee":{"currency_code":"USD","value":"1.54"},"net_amount":{"currency_code":"USD","value":"37.46"}}}""";

    private static async Task<(PaymentHarness, int)> AuthorizedOrder(Func<StubCall, (HttpStatusCode, string)?>? extra = null)
    {
        var h = new PaymentHarness();
        h.Stub.Responder = c =>
        {
            if (c.Path.EndsWith("/v2/checkout/orders")) return (HttpStatusCode.Created, PaymentHarness.OrderWithAuthorization());
            return extra?.Invoke(c);
        };
        var id = await h.SeedOrder("buyer");
        h.Clock.Now = DateTimeOffset.Parse("2026-01-01T00:00:05Z");
        using var s = h.Scope();
        await s.ServiceProvider.GetRequiredService<PaymentService>().PayAsync("buyer", id, Card());
        return (h, id);
    }

    [Fact]
    public async Task FulfilCapturesAndRecordsFeeAndNet()
    {
        var (h, id) = await AuthorizedOrder(c =>
            c.Path.EndsWith("/v2/payments/authorizations/AUTH1") ? (HttpStatusCode.OK, PaymentHarness.Auth) :
            c.Path.EndsWith("/v2/payments/authorizations/AUTH1/capture") ? (HttpStatusCode.Created, CaptureJson) : null);
        using var _ = h;
        using var s = h.Scope();
        var view = await s.ServiceProvider.GetRequiredService<PaymentService>().FulfilAsync(id);
        Assert.Equal("Fulfilled", view.Status);
        Assert.Equal(1.54m, view.Payment!.PayPalFee);
        Assert.Equal(37.46m, view.Payment.NetAmount);
        Assert.Equal(39.00m, view.Payment.CapturedAmount);
        var capture = h.Stub.Calls.Single(c => c.Path.EndsWith("/capture"));
        Assert.Equal("return=representation", capture.Prefer);
    }

    [Fact]
    public async Task StaleAuthorizationIsReauthorizedThenCaptured()
    {
        var captures = 0;
        var (h, id) = await AuthorizedOrder(c =>
        {
            if (c.Path.EndsWith("/authorizations/AUTH1") && c.Method == HttpMethod.Get) return (HttpStatusCode.OK, PaymentHarness.Auth);
            if (c.Path.EndsWith("/authorizations/AUTH1/capture"))
                return ++captures == 1 ? (HttpStatusCode.UnprocessableEntity, """{"name":"UNPROCESSABLE_ENTITY","message":"x","debug_id":"d","details":[{"issue":"AUTHORIZATION_EXPIRED"}]}""")
                                       : (HttpStatusCode.Created, CaptureJson);
            if (c.Path.EndsWith("/authorizations/AUTH1/reauthorize")) return (HttpStatusCode.Created, """{"id":"AUTH2","status":"CREATED","expiration_time":"2026-02-15T00:00:00Z"}""");
            if (c.Path.EndsWith("/authorizations/AUTH2/capture")) { captures++; return (HttpStatusCode.Created, CaptureJson); }
            return null;
        });
        using var _ = h;
        h.Clock.Now = DateTimeOffset.Parse("2026-01-10T00:00:00Z");   // past the 3 day honor period
        using var s = h.Scope();
        var view = await s.ServiceProvider.GetRequiredService<PaymentService>().FulfilAsync(id);
        Assert.Equal("Fulfilled", view.Status);
        Assert.Contains(h.Stub.Calls, c => c.Path.EndsWith("/AUTH1/reauthorize"));
        Assert.Contains(h.Stub.Calls, c => c.Path.EndsWith("/AUTH2/capture"));
    }

    [Fact]
    public async Task UnrenewableAuthorizationSaysWhatTheOperatorCanDo()
    {
        var (h, id) = await AuthorizedOrder(c =>
        {
            if (c.Path.EndsWith("/authorizations/AUTH1") && c.Method == HttpMethod.Get) return (HttpStatusCode.OK, PaymentHarness.Auth);
            if (c.Path.EndsWith("/capture") || c.Path.EndsWith("/reauthorize"))
                return (HttpStatusCode.UnprocessableEntity, """{"name":"UNPROCESSABLE_ENTITY","message":"x","debug_id":"d","details":[{"issue":"AUTHORIZATION_EXPIRED"}]}""");
            return null;
        });
        using var _ = h;
        h.Clock.Now = DateTimeOffset.Parse("2026-01-10T00:00:00Z");
        using var s = h.Scope();
        var ex = await Assert.ThrowsAsync<PaymentException>(() => s.ServiceProvider.GetRequiredService<PaymentService>().FulfilAsync(id));
        Assert.Equal(PaymentErrorKind.AuthorizationExpired, ex.Kind);
        Assert.Contains("cancel", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(OrderStatus.Authorized, (await s.ServiceProvider.GetRequiredService<CatalogContext>().Orders.SingleAsync()).Status);
    }

    [Fact]
    public async Task RefundsAreIdempotentAndNeverExceedTheCapture()
    {
        var refunds = 0;
        var (h, id) = await AuthorizedOrder(c =>
        {
            if (c.Path.EndsWith("/authorizations/AUTH1") && c.Method == HttpMethod.Get) return (HttpStatusCode.OK, PaymentHarness.Auth);
            if (c.Path.EndsWith("/authorizations/AUTH1/capture")) return (HttpStatusCode.Created, CaptureJson);
            if (c.Path.EndsWith("/captures/CAP1/refund")) { refunds++; return (HttpStatusCode.Created, $$$"""{"id":"REF{{{refunds}}}","status":"COMPLETED","amount":{"currency_code":"USD","value":"{{{JsonDocument.Parse(c.Body!).RootElement.GetProperty("amount").GetProperty("value").GetString()}}}"}}"""); }
            return null;
        });
        using var _ = h;
        using var s = h.Scope();
        var svc = s.ServiceProvider.GetRequiredService<PaymentService>();
        await svc.FulfilAsync(id);

        var first = await svc.RefundAsync("buyer", id, 10m, "k1");
        var replay = await svc.RefundAsync("buyer", id, 10m, "k1");
        var second = await svc.RefundAsync("buyer", id, 20m, "k2");
        Assert.Equal(first.RefundId, replay.RefundId);
        Assert.True(replay.Replayed);
        Assert.NotEqual(first.RefundId, second.RefundId);
        Assert.Equal(2, refunds);
        Assert.Equal(9m, second.RefundableAmount);

        await Assert.ThrowsAsync<PaymentException>(() => svc.RefundAsync("buyer", id, 9.01m, "k3"));
        await Assert.ThrowsAsync<PaymentException>(() => svc.RefundAsync("buyer", id, 5m, "k1"));   // same key, different amount
        var rest = await svc.RefundAsync("buyer", id, null, "k4");
        Assert.Equal(9m, rest.Amount);
        Assert.Equal("Refunded", rest.OrderStatus);
        Assert.Equal(3, refunds);
    }

    [Fact]
    public async Task CancelVoidsTheHoldAndIsRepeatable()
    {
        var voids = 0;
        var (h, id) = await AuthorizedOrder(c =>
        {
            if (c.Path.EndsWith("/authorizations/AUTH1") && c.Method == HttpMethod.Get) return (HttpStatusCode.OK, PaymentHarness.Auth);
            if (c.Path.EndsWith("/authorizations/AUTH1/void")) { voids++; return (HttpStatusCode.OK, """{"id":"AUTH1","status":"VOIDED"}"""); }
            return null;
        });
        using var _ = h;
        using var s = h.Scope();
        var svc = s.ServiceProvider.GetRequiredService<PaymentService>();
        Assert.Equal("Cancelled", (await svc.CancelAsync(id)).Status);
        Assert.Equal("Cancelled", (await svc.CancelAsync(id)).Status);
        Assert.Equal(1, voids);
        Assert.DoesNotContain(h.Stub.Calls, c => c.Path.EndsWith("/capture"));
    }
}

public class DroppedConnectionTests
{
    [Fact]
    public async Task ADroppedCreateIsSettledByResendingUnderTheSameKey()
    {
        using var h = new PaymentHarness();
        var creates = 0;
        string?[] ids = new string?[2];
        h.Stub.Responder = c =>
        {
            if (!c.Path.EndsWith("/v2/checkout/orders")) return null;
            ids[creates++] = c.RequestId;
            if (creates == 1) throw new HttpRequestException("connection reset");   // PayPal may have acted
            return (HttpStatusCode.Created, PaymentHarness.OrderWithAuthorization());
        };
        var orderId = await h.SeedOrder("buyer");
        using var s = h.Scope();
        var view = await s.ServiceProvider.GetRequiredService<PaymentService>()
            .PayAsync("buyer", orderId, new PayCommand(new CardInput("A", "4111111111111111", "2030-12", "123", null), null));
        Assert.Equal("Authorized", view.Status);
        Assert.Equal(2, creates);
        Assert.Equal(ids[0], ids[1]);
        Assert.NotNull(ids[0]);
    }

    [Fact]
    public async Task AnUnansweredCreateLeavesTheOrderPayableWithTheSameKey()
    {
        using var h = new PaymentHarness();
        h.Stub.Responder = c => c.Path.EndsWith("/v2/checkout/orders") ? throw new HttpRequestException("down") : null;
        var orderId = await h.SeedOrder("buyer");
        using var s = h.Scope();
        var svc = s.ServiceProvider.GetRequiredService<PaymentService>();
        var ex = await Assert.ThrowsAsync<PaymentException>(() => svc.PayAsync("buyer", orderId, new PayCommand(new CardInput("A", "4111111111111111", "2030-12", "123", null), null)));
        Assert.Equal(PaymentErrorKind.OutcomeUnknown, ex.Kind);
        Assert.Equal(0, (await s.ServiceProvider.GetRequiredService<CatalogContext>().OrderPayments.SingleAsync()).AttemptCount);
    }
}
