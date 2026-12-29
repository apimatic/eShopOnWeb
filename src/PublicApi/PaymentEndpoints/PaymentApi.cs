using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>Shared plumbing for the payment endpoints: the caller's identity, the call budget and error presentation.</summary>
public static class PaymentApi
{
    /// <summary>Whole-handler budget (covers PayPal calls and any confirming read).</summary>
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(75);

    public static string BuyerId(ClaimsPrincipal user) =>
        user.Identity?.Name ?? throw new PaymentException(401, "unauthenticated", "The token carries no user name.");

    /// <summary>
    /// A read is also cancelled when the caller hangs up. A write runs on the budget alone, so a hang-up never cuts it
    /// after PayPal may already have acted.
    /// </summary>
    public static async Task<IResult> RunAsync(HttpContext http, bool write, Func<CancellationToken, Task<IResult>> work, TimeSpan? budget = null)
    {
        using var cts = write ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        cts.CancelAfter(budget ?? Budget);
        try
        {
            return await work(cts.Token);
        }
        catch (PaymentException ex)
        {
            return Problem(ex);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            return Results.Json(new { error = "timeout", message = write ? "The request timed out; the outcome may be unknown." : "The request timed out." }, statusCode: 504);
        }
    }

    public static IResult Problem(PaymentException ex) =>
        Results.Json(new { error = ex.Code, message = ex.Message, issue = ex.Issue, paypalDebugId = ex.DebugId, outcomeUnknown = ex.OutcomeUnknown ? true : (bool?)null }, statusCode: ex.StatusCode);

    public static object ToDto(Order order, OrderPayment? p) => new
    {
        orderId = order.Id,
        status = order.Status.ToString(),
        orderDate = order.OrderDate,
        total = MoneyFormat.Round(order.Total(), p?.Currency ?? "USD"),
        items = order.OrderItems.Select(i => new { catalogItemId = i.ItemOrdered.CatalogItemId, productName = i.ItemOrdered.ProductName, unitPrice = i.UnitPrice, units = i.Units }),
        payment = p == null ? null : PaymentDto(p),
    };

    public static object PaymentDto(OrderPayment p) => new
    {
        currency = p.Currency,
        amount = p.Amount,
        card = p.CardLastDigits == null ? null : new { brand = p.CardBrand, lastDigits = p.CardLastDigits },
        paypalOrderId = p.PayPalOrderId,
        authorization = p.AuthorizationId == null ? null : new { id = p.AuthorizationId, status = p.AuthorizationStatus, expiresAt = p.AuthorizationExpiresAt, reauthorized = p.Reauthorized },
        capture = p.CaptureId == null ? null : new { id = p.CaptureId, status = p.CaptureStatus, capturedAmount = p.CapturedAmount, paypalFee = p.PayPalFee, netAmount = p.NetAmount, capturedAt = p.CapturedAt },
        refundedAmount = p.RefundedAmount,
        refunds = p.Refunds.OrderBy(r => r.Id).Select(r => RefundDto(r)),
    };

    public static object RefundDto(OrderRefund r) => new { refundId = r.PayPalRefundId, status = r.Status, amount = r.Amount, currency = r.Currency, idempotencyKey = r.IdempotencyKey, createdAt = r.CreatedAt };
}
