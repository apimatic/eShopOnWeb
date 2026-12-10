using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Specifications;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

/// <summary>A PayPal transaction lined up with the eShop order (and payment step) it belongs to.</summary>
public sealed record ReconciledTransaction(
    ProviderTransaction Transaction,
    int OrderId,
    string EshopReference,
    string MatchedOn,
    decimal? EshopAmount,
    bool AmountMatches);

/// <summary>An eShop payment step (capture or refund) that PayPal's report does not show.</summary>
public sealed record EshopPaymentEvent(
    int OrderId,
    string Kind,
    string ProviderId,
    decimal Amount,
    string Currency,
    DateTimeOffset OccurredAt,
    string Status);

public sealed record ReconciliationReport(
    DateTimeOffset From,
    DateTimeOffset To,
    bool Complete,
    IReadOnlyList<TransactionWindow> TruncatedWindows,
    DateTimeOffset? ProviderDataRefreshedAt,
    int ProviderTransactionCount,
    IReadOnlyList<ReconciledTransaction> Matched,
    IReadOnlyList<ReconciledTransaction> AmountMismatches,
    IReadOnlyList<ProviderTransaction> UnknownToEshop,
    IReadOnlyList<EshopPaymentEvent> MissingAtProvider,
    IReadOnlyList<EshopPaymentEvent> NotYetReportedByProvider);

/// <summary>
/// Lines PayPal's own transaction record for a date range up against eShop orders, so a payment PayPal
/// knows about and eShop doesn't — or the reverse — is visible.
/// </summary>
public class ReconciliationService
{
    /// <summary>Upper bound on a single report's range (bounds the number of PayPal calls one request can make).</summary>
    public static readonly TimeSpan MaxRange = TimeSpan.FromDays(366);

    private readonly IReadRepository<Order> _orders;
    private readonly IPaymentGateway _gateway;

    public ReconciliationService(IReadRepository<Order> orders, IPaymentGateway gateway)
    {
        _orders = orders;
        _gateway = gateway;
    }

    public async Task<ReconciliationReport> BuildAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        if (to <= from)
        {
            throw PaymentException.Invalid("'to' must be later than 'from'.");
        }

        if (to - from > MaxRange)
        {
            throw PaymentException.Invalid($"The range can span at most {MaxRange.TotalDays:0} days.");
        }

        var search = await _gateway.SearchTransactionsAsync(from, to, cancellationToken);
        var orders = await _orders.ListAsync(new OrdersWithPaymentSpecification(to), cancellationToken);

        // Every provider id eShop knows, and what it is.
        var byProviderId = new Dictionary<string, (Order Order, string Kind, decimal? Amount)>(StringComparer.OrdinalIgnoreCase);
        var byInvoiceId = new Dictionary<string, Order>(StringComparer.OrdinalIgnoreCase);
        foreach (var order in orders)
        {
            var payment = order.Payment!;
            byInvoiceId[payment.InvoiceId] = order;
            byProviderId[payment.OriginalAuthorizationId] = (order, "authorization", payment.AuthorizedAmount);
            byProviderId[payment.AuthorizationId] = (order, "authorization", payment.AuthorizedAmount);
            byProviderId[payment.ProviderOrderId] = (order, "paypal-order", payment.AuthorizedAmount);
            if (payment.CaptureId is not null)
            {
                byProviderId[payment.CaptureId] = (order, "capture", payment.CapturedAmount);
            }

            foreach (var refund in payment.Refunds)
            {
                byProviderId[refund.ProviderRefundId] = (order, "refund", refund.Amount);
            }
        }

        var matched = new List<ReconciledTransaction>();
        var unknown = new List<ProviderTransaction>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var txn in search.Transactions)
        {
            seenIds.Add(txn.TransactionId);

            if (byProviderId.TryGetValue(txn.TransactionId, out var hit))
            {
                matched.Add(Reconcile(txn, hit.Order, $"{hit.Kind}:{txn.TransactionId}", "transaction_id", hit.Amount));
            }
            else if (txn.InvoiceId is not null && byInvoiceId.TryGetValue(txn.InvoiceId, out var invoiceOrder))
            {
                matched.Add(Reconcile(txn, invoiceOrder, $"invoice:{txn.InvoiceId}", "invoice_id", null));
            }
            else if (txn.ProviderReferenceId is not null && byProviderId.TryGetValue(txn.ProviderReferenceId, out var refHit))
            {
                matched.Add(Reconcile(txn, refHit.Order, $"{refHit.Kind}:{txn.ProviderReferenceId}", "paypal_reference_id", null));
            }
            else
            {
                unknown.Add(txn);
            }
        }

        // eShop money movements in range that PayPal's report should show (captures and refunds move balance).
        var missing = new List<EshopPaymentEvent>();
        var notYetReported = new List<EshopPaymentEvent>();
        foreach (var order in orders)
        {
            var payment = order.Payment!;
            var events = new List<EshopPaymentEvent>();
            if (payment.CaptureId is not null && payment.CapturedAt is DateTimeOffset capturedAt && InRange(capturedAt, from, to))
            {
                events.Add(new EshopPaymentEvent(order.Id, "capture", payment.CaptureId, payment.CapturedAmount ?? 0m, payment.Currency, capturedAt, payment.CaptureStatus ?? string.Empty));
            }

            events.AddRange(payment.Refunds
                .Where(r => r.CountsAgainstCapture && InRange(r.CreatedAt, from, to))
                .Select(r => new EshopPaymentEvent(order.Id, "refund", r.ProviderRefundId, r.Amount, r.Currency, r.CreatedAt, r.Status)));

            foreach (var evt in events.Where(e => !seenIds.Contains(e.ProviderId)))
            {
                if (search.LastRefreshedAt is DateTimeOffset refreshed && evt.OccurredAt > refreshed)
                {
                    notYetReported.Add(evt);
                }
                else
                {
                    missing.Add(evt);
                }
            }
        }

        return new ReconciliationReport(
            from,
            to,
            search.Complete,
            search.TruncatedWindows,
            search.LastRefreshedAt,
            search.Transactions.Count,
            matched,
            matched.Where(m => !m.AmountMatches).ToList(),
            unknown,
            missing,
            notYetReported);
    }

    private static bool InRange(DateTimeOffset at, DateTimeOffset from, DateTimeOffset to) => at >= from && at <= to;

    private static ReconciledTransaction Reconcile(ProviderTransaction txn, Order order, string reference, string matchedOn, decimal? eshopAmount)
    {
        // PayPal reports refunds as negative amounts; compare magnitudes.
        var amountMatches = eshopAmount is null || txn.Amount is null || Math.Abs(txn.Amount.Value) == Math.Abs(eshopAmount.Value);
        return new ReconciledTransaction(txn, order.Id, reference, matchedOn, eshopAmount, amountMatches);
    }
}
