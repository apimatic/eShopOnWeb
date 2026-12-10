using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Specifications;

namespace Microsoft.eShopWeb.ApplicationCore.Payments;

public static class ReconciliationMatch
{
    /// <summary>The PayPal transaction is one eShop recorded (same capture/refund id).</summary>
    public const string Matched = "Matched";

    /// <summary>Recorded on both sides but the amounts differ.</summary>
    public const string AmountMismatch = "AmountMismatch";

    /// <summary>PayPal's row carries the invoice id of an eShop order, but eShop has no record of this transaction.</summary>
    public const string MatchedByInvoiceOnly = "MatchedByInvoiceOnly";

    /// <summary>PayPal knows the transaction; eShop does not.</summary>
    public const string MissingInEshop = "MissingInEshop";

    /// <summary>eShop recorded money movement that PayPal's report (as of its last refresh) does not contain.</summary>
    public const string MissingAtPayPal = "MissingAtPayPal";

    /// <summary>eShop recorded it after PayPal's report was last refreshed — expected to appear later.</summary>
    public const string NotYetReportedByPayPal = "NotYetReportedByPayPal";
}

public sealed record ReconciliationLine(
    string Source,
    string Match,
    string? TransactionId,
    string? Kind,
    int? OrderId,
    DateTimeOffset? OccurredAt,
    decimal? PayPalAmount,
    decimal? EshopAmount,
    string? Currency,
    decimal? PayPalFee,
    string? PayPalStatus,
    string? PayPalEventCode,
    string? InvoiceId);

public sealed record ReconciliationReport(
    DateTimeOffset From,
    DateTimeOffset To,
    bool Complete,
    string? IncompleteReason,
    DateTimeOffset? PayPalLastRefreshed,
    int PayPalTransactionCount,
    int EshopTransactionCount,
    int PagesRead,
    IReadOnlyList<ReconciliationLine> Lines)
{
    public int MatchedCount => Lines.Count(l => l.Match == ReconciliationMatch.Matched);
    public int DiscrepancyCount => Lines.Count(l => l.Match is not (ReconciliationMatch.Matched or ReconciliationMatch.NotYetReportedByPayPal));
}

/// <summary>
/// Lines up PayPal's own transaction record for a date range with the money movements eShop recorded, so a payment
/// one side knows about and the other does not is visible. Walks every page of every window of the range.
/// </summary>
public sealed class ReconciliationService
{
    public const int PageSize = 500;
    public const int MaxPagesPerWindow = 200;
    public static readonly TimeSpan MaxRange = TimeSpan.FromDays(3 * 365);
    public static readonly TimeSpan DefaultBudget = TimeSpan.FromSeconds(120);

    private readonly IPaymentGateway _gateway;
    private readonly IReadRepository<Order> _orders;
    private readonly TimeProvider _clock;
    private readonly IAppLogger<ReconciliationService> _logger;

    public ReconciliationService(IPaymentGateway gateway, IReadRepository<Order> orders, TimeProvider clock,
        IAppLogger<ReconciliationService> logger)
    {
        _gateway = gateway;
        _orders = orders;
        _clock = clock;
        _logger = logger;
    }

    public TimeSpan Budget { get; set; } = DefaultBudget;

    public async Task<ReconciliationReport> RunAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        if (to <= from)
            throw new PaymentException(PaymentErrorCode.Validation, "'to' must be after 'from'.");
        if (to - from > MaxRange)
            throw new PaymentException(PaymentErrorCode.Validation, "The range may span at most three years.");

        from = from.ToUniversalTime();
        to = to.ToUniversalTime();
        var now = _clock.GetUtcNow();
        var searchTo = to > now ? now : to; // nothing can have happened in the future

        // PayPal side: every page of every window, within an overall budget.
        var transactions = new List<ProviderTransaction>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        DateTimeOffset? lastRefreshed = null;
        var complete = true;
        string? incompleteReason = null;
        var pagesRead = 0;

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(Budget);

        try
        {
            for (var windowStart = from; windowStart < searchTo && complete; windowStart += _gateway.MaxSearchRange)
            {
                var windowEnd = windowStart + _gateway.MaxSearchRange;
                if (windowEnd > searchTo) windowEnd = searchTo;

                var page = 1;
                while (true)
                {
                    var result = await _gateway.SearchTransactionsAsync(windowStart, windowEnd, page, PageSize, budget.Token);
                    pagesRead++;
                    if (result.LastRefreshed is not null && (lastRefreshed is null || result.LastRefreshed < lastRefreshed))
                        lastRefreshed = result.LastRefreshed;

                    foreach (var tx in result.Transactions)
                    {
                        // Windows meet at their boundary; never count one transaction twice.
                        if (seen.Add($"{tx.TransactionId}|{tx.EventCode}"))
                            transactions.Add(tx);
                    }

                    if (page >= result.TotalPages || result.Transactions.Count == 0)
                        break;
                    if (page >= MaxPagesPerWindow)
                    {
                        complete = false;
                        incompleteReason = $"PayPal returned more than {MaxPagesPerWindow} pages for {windowStart:u} – {windowEnd:u}; narrow the range.";
                        break;
                    }
                    page++;
                }
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            complete = false;
            incompleteReason = $"PayPal's transaction search did not finish within {Budget.TotalSeconds:0} seconds; narrow the range.";
        }
        catch (PaymentException ex) when (ex.Code is PaymentErrorCode.ProviderUnavailable && transactions.Count > 0)
        {
            complete = false;
            incompleteReason = $"PayPal's transaction search failed part-way ({ex.Message}); the report covers only the pages read.";
        }

        // eShop side: every money movement it recorded in the range.
        var orders = await _orders.ListAsync(new PaymentActivityInRangeSpecification(from, to), cancellationToken);
        var expected = new List<(string Id, string Kind, int OrderId, DateTimeOffset At, decimal Amount, string Currency, string? InvoiceId)>();
        var invoiceToOrder = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var order in orders)
        {
            var p = order.Payment!;
            if (p.InvoiceId is not null) invoiceToOrder[p.InvoiceId] = order.Id;
            if (p.CaptureId is not null && p.CapturedAt >= from && p.CapturedAt <= to)
                expected.Add((p.CaptureId, "capture", order.Id, p.CapturedAt!.Value, p.CapturedAmount ?? 0m, p.Currency, p.InvoiceId));
            foreach (var r in p.Refunds.Where(r => r.CreatedAt >= from && r.CreatedAt <= to && r.CountsAgainstBalance))
                expected.Add((r.ProviderRefundId, "refund", order.Id, r.CreatedAt, r.Amount, r.Currency, p.InvoiceId));
        }

        var expectedById = expected.ToDictionary(e => e.Id, StringComparer.Ordinal);
        var matchedIds = new HashSet<string>(StringComparer.Ordinal);
        var lines = new List<ReconciliationLine>();

        foreach (var tx in transactions.OrderBy(t => t.InitiatedAt))
        {
            if (expectedById.TryGetValue(tx.TransactionId, out var e))
            {
                matchedIds.Add(e.Id);
                var sameAmount = tx.Amount is not null && Math.Abs(tx.Amount.Value) == e.Amount &&
                                 string.Equals(tx.Currency, e.Currency, StringComparison.OrdinalIgnoreCase);
                lines.Add(Line("PayPal", sameAmount ? ReconciliationMatch.Matched : ReconciliationMatch.AmountMismatch, tx, e.Kind, e.OrderId, e.Amount));
            }
            else if (tx.InvoiceId is not null && invoiceToOrder.TryGetValue(tx.InvoiceId, out var orderId))
            {
                lines.Add(Line("PayPal", ReconciliationMatch.MatchedByInvoiceOnly, tx, null, orderId, null));
            }
            else
            {
                lines.Add(Line("PayPal", ReconciliationMatch.MissingInEshop, tx, null, null, null));
            }
        }

        foreach (var e in expected.Where(e => !matchedIds.Contains(e.Id)).OrderBy(e => e.At))
        {
            var notYetReported = complete && (lastRefreshed is null || e.At > lastRefreshed);
            var match = notYetReported ? ReconciliationMatch.NotYetReportedByPayPal : ReconciliationMatch.MissingAtPayPal;
            lines.Add(new ReconciliationLine("eShop", match, e.Id, e.Kind, e.OrderId, e.At, null, e.Amount, e.Currency,
                null, null, null, e.InvoiceId));
        }

        _logger.LogInformation("Reconciliation {From} – {To}: {PayPalCount} PayPal transaction(s), {EshopCount} eShop movement(s), complete={Complete}.",
            from, to, transactions.Count, expected.Count, complete);

        return new ReconciliationReport(from, to, complete, incompleteReason, lastRefreshed, transactions.Count,
            expected.Count, pagesRead, lines);
    }

    private static ReconciliationLine Line(string source, string match, ProviderTransaction tx, string? kind, int? orderId,
        decimal? eshopAmount) =>
        new(source, match, tx.TransactionId, kind, orderId, tx.InitiatedAt, tx.Amount, eshopAmount, tx.Currency, tx.Fee,
            tx.Status, tx.EventCode, tx.InvoiceId);
}
