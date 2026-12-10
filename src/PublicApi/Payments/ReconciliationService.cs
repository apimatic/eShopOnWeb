using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed record ReconciliationEntry(string Source, string? TransactionId, string? Kind, int? OrderId, decimal? Amount, string? Currency, string? Status, string? At, string? MatchedBy);

public sealed record ReconciliationReport(
    DateTimeOffset From,
    DateTimeOffset To,
    bool Complete,
    int Windows,
    int PagesFetched,
    int PayPalTransactions,
    IReadOnlyList<ReconciliationEntry> Matched,
    IReadOnlyList<ReconciliationEntry> PayPalOnly,
    IReadOnlyList<ReconciliationEntry> EshopOnly);

/// <summary>Lines PayPal's own transaction record up against eShop orders for a date range.</summary>
public sealed class ReconciliationService
{
    // SearchTransactions documents a 31 day maximum per call; stay under it and walk the range in windows.
    private static readonly TimeSpan Window = TimeSpan.FromDays(30);
    private const int PageSize = 100;
    private const int MaxPagesPerWindow = 1000; // a backstop; hitting it fails the report instead of truncating it

    private readonly CatalogContext _db;
    private readonly IPayPalGateway _paypal;

    public ReconciliationService(CatalogContext db, IPayPalGateway paypal)
    {
        _db = db;
        _paypal = paypal;
    }

    private sealed record EshopRecord(int OrderId, string Kind, string Id, decimal? Amount, string? Currency, string? Status, DateTimeOffset? At);

    public async Task<ReconciliationReport> BuildAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        if (to <= from)
        {
            throw PaymentException.BadRequest("'to' must be after 'from'.");
        }

        // ---- PayPal side: every window, every page; any failure fails the report (no silent truncation)
        var transactions = new Dictionary<string, PayPalTransaction>();
        var windows = 0;
        var pages = 0;
        try
        {
            for (var start = from; start < to; start += Window)
            {
                windows++;
                var end = start + Window < to ? start + Window : to;
                var page = 1;
                var totalPages = 1;
                do
                {
                    var result = await _paypal.SearchTransactionsAsync(start, end, page, PageSize, ct);
                    pages++;
                    totalPages = result.TotalPages;
                    foreach (var t in result.Items)
                    {
                        transactions[t.TransactionId ?? Guid.NewGuid().ToString()] = t;
                    }

                    page++;
                    if (page > MaxPagesPerWindow)
                    {
                        throw new PaymentException(502, "report_too_large", "The PayPal result is too large to reconcile in one report; use a shorter date range.");
                    }
                }
                while (page <= totalPages);
            }
        }
        catch (PayPalException ex)
        {
            throw PaymentException.FromPayPal(ex, "PayPal's transaction report could not be read.");
        }
        catch (PayPalConnectionException ex)
        {
            throw new PaymentException(502, "paypal_unreachable", "PayPal did not answer while reading its transaction report.", null, ex);
        }

        // ---- eShop side
        var payments = await _db.OrderPayments.AsNoTracking().ToListAsync(ct);
        var refunds = await _db.RefundRecords.AsNoTracking().Where(r => r.PayPalRefundId != null).ToListAsync(ct);
        var records = new List<EshopRecord>();
        foreach (var p in payments)
        {
            if (p.AuthorizationId is not null)
            {
                records.Add(new EshopRecord(p.OrderId, "authorization", p.AuthorizationId, p.Amount, p.Currency, p.AuthorizationStatus, p.AuthorizedAt));
            }

            if (p.CaptureId is not null)
            {
                records.Add(new EshopRecord(p.OrderId, "capture", p.CaptureId, p.CapturedAmount, p.Currency, p.CaptureStatus, p.CapturedAt));
            }
        }

        records.AddRange(refunds.Select(r => new EshopRecord(r.OrderId, "refund", r.PayPalRefundId!, r.Amount, r.Currency, r.Status, r.CreatedAt)));
        var byId = records.GroupBy(r => r.Id).ToDictionary(g => g.Key, g => g.First());
        var tags = payments.ToDictionary(p => $"eshop-order-{p.OrderId}-{p.Nonce}", p => p.OrderId);
        int? TagToOrder(string? tag) => tag is not null && tags.TryGetValue(tag, out var id) ? id : null;

        var matched = new List<ReconciliationEntry>();
        var paypalOnly = new List<ReconciliationEntry>();
        var matchedEshopIds = new HashSet<string>();

        foreach (var t in transactions.Values.OrderBy(t => t.InitiatedAt, StringComparer.Ordinal))
        {
            EshopRecord? hit = null;
            string? how = null;
            if (t.TransactionId is not null && byId.TryGetValue(t.TransactionId, out var r1))
            {
                hit = r1;
                how = "transaction_id";
            }
            else if (t.ReferenceId is not null && byId.TryGetValue(t.ReferenceId, out var r2))
            {
                hit = r2;
                how = "reference_id";
            }

            int? orderFromTag = TagToOrder(t.CustomField) ?? TagToOrder(t.InvoiceId);
            if (hit is not null)
            {
                matchedEshopIds.Add(hit.Id);
                matched.Add(new ReconciliationEntry("both", t.TransactionId, hit.Kind, hit.OrderId, t.Amount, t.Currency, t.Status, t.InitiatedAt, how));
            }
            else if (orderFromTag is int oid)
            {
                // PayPal and eShop agree on the order but not (yet) on a stored payment id
                matched.Add(new ReconciliationEntry("both", t.TransactionId, null, oid, t.Amount, t.Currency, t.Status, t.InitiatedAt, "custom_field"));
            }
            else
            {
                paypalOnly.Add(new ReconciliationEntry("paypal", t.TransactionId, t.EventCode, orderFromTag, t.Amount, t.Currency, t.Status, t.InitiatedAt, null));
            }
        }

        var eshopOnly = records
            .Where(r => r.At is not null && r.At >= from && r.At < to && !matchedEshopIds.Contains(r.Id)
                        && !matched.Any(m => m.OrderId == r.OrderId && m.Kind is null))
            .Select(r => new ReconciliationEntry("eshop", r.Id, r.Kind, r.OrderId, r.Amount, r.Currency, r.Status, r.At?.ToString("o"), null))
            .ToList();

        return new ReconciliationReport(from, to, true, windows, pages, transactions.Count, matched, paypalOnly, eshopOnly);
    }

}
