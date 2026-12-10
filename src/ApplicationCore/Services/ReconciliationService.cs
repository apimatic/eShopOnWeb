using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.ApplicationCore.Specifications;

namespace Microsoft.eShopWeb.ApplicationCore.Services;

public sealed record ReconciledTransaction(
    ProviderTransaction Transaction,
    int? OrderId,
    string? PaymentStatus,
    string? MatchedBy,
    string? Discrepancy);

public sealed record UnreportedPayment(
    int OrderId,
    string PaymentStatus,
    string? ProviderOrderId,
    string? AuthorizationId,
    string? CaptureId,
    decimal Amount,
    string Currency,
    DateTimeOffset? ActivityAt,
    string Note);

public sealed record ReconciliationReport(
    DateTimeOffset From,
    DateTimeOffset To,
    bool Complete,
    string? IncompleteReason,
    int PagesRead,
    string? ProviderDataRefreshedAt,
    IReadOnlyList<ReconciledTransaction> Matched,
    IReadOnlyList<ReconciledTransaction> UnknownToEshop,
    IReadOnlyList<UnreportedPayment> MissingFromPayPal);

/// <summary>
/// Lines up the provider's own transaction records for a date range against eShop payments, both ways.
/// </summary>
public class ReconciliationService
{
    /// <summary>The provider lists transactions for the previous three years.</summary>
    private static readonly TimeSpan MaxLookback = TimeSpan.FromDays(3 * 365);

    private static readonly Regex InvoicePattern = new("^eshop-([0-9a-f]{32})-[0-9]+$", RegexOptions.Compiled);

    private readonly IPaymentGateway _gateway;
    private readonly IReadRepository<OrderPayment> _payments;

    public ReconciliationService(IPaymentGateway gateway, IReadRepository<OrderPayment> payments)
    {
        _gateway = gateway;
        _payments = payments;
    }

    public async Task<ReconciliationReport> BuildAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (from >= to)
        {
            throw new PaymentValidationException("'from' must be earlier than 'to'.");
        }
        if (to > now) to = now;
        if (from < now - MaxLookback)
        {
            throw new PaymentValidationException("PayPal only reports the previous three years; move 'from' forward.");
        }
        if (from >= to)
        {
            throw new PaymentValidationException("The range lies entirely in the future.");
        }

        var search = await _gateway.SearchTransactionsAsync(from, to, ct);
        var payments = await _payments.ListAsync(new OrderPaymentsWithProviderActivitySpec(), ct);

        // Every provider id eShop knows, mapped to the payment that owns it.
        var byProviderId = new Dictionary<string, (OrderPayment Payment, string Kind)>(StringComparer.OrdinalIgnoreCase);
        void Index(string? id, OrderPayment p, string kind)
        {
            if (!string.IsNullOrEmpty(id)) byProviderId.TryAdd(id, (p, kind));
        }
        foreach (var p in payments)
        {
            Index(p.CaptureId, p, "capture id");
            Index(p.AuthorizationId, p, "authorization id");
            Index(p.ProviderOrderId, p, "PayPal order id");
            foreach (var r in p.Refunds) Index(r.ProviderRefundId, p, "refund id");
        }
        var byReference = payments.ToDictionary(p => p.Reference, StringComparer.OrdinalIgnoreCase);

        var matched = new List<ReconciledTransaction>();
        var unknown = new List<ReconciledTransaction>();
        var seenPayments = new HashSet<int>();

        foreach (var tx in search.Transactions)
        {
            OrderPayment? payment = null;
            string? matchedBy = null;

            if (byProviderId.TryGetValue(tx.TransactionId, out var hit))
            {
                (payment, matchedBy) = (hit.Payment, hit.Kind);
            }
            else if (tx.ReferenceId is not null && byProviderId.TryGetValue(tx.ReferenceId, out var refHit))
            {
                (payment, matchedBy) = (refHit.Payment, $"reference to {refHit.Kind}");
            }
            else if (tx.InvoiceId is not null && InvoicePattern.Match(tx.InvoiceId) is { Success: true } m
                     && byReference.TryGetValue(m.Groups[1].Value, out var invHit))
            {
                (payment, matchedBy) = (invHit, "invoice id");
            }

            if (payment is null)
            {
                unknown.Add(new ReconciledTransaction(tx, null, null, null,
                    tx.InvoiceId is not null && InvoicePattern.IsMatch(tx.InvoiceId)
                        ? "Carries an eShop invoice id, but no eShop payment has that reference (e.g. created by an earlier run or another environment)."
                        : "PayPal has this transaction; eShop has no matching payment."));
                continue;
            }

            seenPayments.Add(payment.Id);
            matched.Add(new ReconciledTransaction(tx, payment.OrderId, payment.Status.ToString(), matchedBy, Discrepancy(tx, payment)));
        }

        var refreshedAt = DateTimeOffset.TryParse(search.LastRefreshed, out var refreshed) ? refreshed : (DateTimeOffset?)null;
        var missing = payments
            .Where(p => !seenPayments.Contains(p.Id))
            .Select(p => (Payment: p, ActivityAt: ActivityWithin(p, from, to)))
            .Where(x => x.ActivityAt is not null)
            .Select(x => new UnreportedPayment(x.Payment.OrderId, x.Payment.Status.ToString(), x.Payment.ProviderOrderId,
                x.Payment.AuthorizationId, x.Payment.CaptureId, x.Payment.Amount, x.Payment.Currency, x.ActivityAt,
                refreshedAt is not null && x.ActivityAt > refreshedAt
                    ? $"Activity is newer than PayPal's reporting data (refreshed {refreshedAt:u}); expected to appear once PayPal catches up."
                    : search.Complete
                        ? "eShop recorded PayPal activity for this order, but PayPal's report for the range does not list it."
                        : "Not found in the pages read; the report is incomplete."))
            .ToList();

        return new ReconciliationReport(from, to, search.Complete, search.IncompleteReason, search.PagesRead, search.LastRefreshed,
            matched, unknown, missing);
    }

    private static string? Discrepancy(ProviderTransaction tx, OrderPayment payment)
    {
        if (tx.Amount is null || tx.TransactionId != payment.CaptureId || payment.CapturedAmount is null) return null;
        var gross = Math.Abs(tx.Amount.Value);
        if (gross != payment.CapturedAmount.Value)
        {
            return $"PayPal reports {gross} {tx.Currency} captured; eShop recorded {payment.CapturedAmount} {payment.Currency}.";
        }
        if (tx.Currency is not null && !string.Equals(tx.Currency, payment.Currency, StringComparison.OrdinalIgnoreCase))
        {
            return $"Currency differs: PayPal {tx.Currency}, eShop {payment.Currency}.";
        }
        return null;
    }

    /// <summary>The latest provider-side activity of the payment that falls inside the range, if any.</summary>
    private static DateTimeOffset? ActivityWithin(OrderPayment p, DateTimeOffset from, DateTimeOffset to)
    {
        var moments = new List<DateTimeOffset?> { p.OriginalAuthorizationAt, p.AuthorizedAt, p.CapturedAt };
        moments.AddRange(p.Refunds.Select(r => (DateTimeOffset?)(r.UpdatedAt ?? r.RequestedAt)));
        if (p.Status == PaymentStatus.Voided) moments.Add(p.UpdatedAt);
        return moments.Where(m => m is not null && m >= from && m <= to).Max();
    }
}
