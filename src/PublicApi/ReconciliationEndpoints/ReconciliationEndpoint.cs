using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Services;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.ReconciliationEndpoints;

public class ReconciliationResponse : BaseResponse
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    /// <summary>False when the report could not read every page PayPal has for the range (see IncompleteReason).</summary>
    public bool Complete { get; set; }
    public string? IncompleteReason { get; set; }
    public int PagesRead { get; set; }
    /// <summary>PayPal's reporting lags live activity; transactions after this instant may not be listed yet.</summary>
    public string? PayPalDataRefreshedAt { get; set; }
    public ReconciliationSummary Summary { get; set; } = new();
    public List<TransactionLine> Matched { get; set; } = new();
    /// <summary>Transactions PayPal knows about that eShop does not.</summary>
    public List<TransactionLine> UnknownToEshop { get; set; } = new();
    /// <summary>eShop payments with PayPal activity in the range that PayPal's report does not list.</summary>
    public List<MissingPaymentLine> MissingFromPayPal { get; set; } = new();
}

public class ReconciliationSummary
{
    public int PayPalTransactions { get; set; }
    public int Matched { get; set; }
    public int UnknownToEshop { get; set; }
    public int MissingFromPayPal { get; set; }
    public int Discrepancies { get; set; }
}

public class TransactionLine
{
    public string TransactionId { get; set; } = string.Empty;
    public string? EventCode { get; set; }
    public string? PayPalStatus { get; set; }
    public DateTimeOffset? InitiatedAt { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public decimal? Fee { get; set; }
    public string? InvoiceId { get; set; }
    public string? CustomField { get; set; }
    public string? ReferenceId { get; set; }
    public int? OrderId { get; set; }
    public string? EshopPaymentStatus { get; set; }
    public string? MatchedBy { get; set; }
    public string? Note { get; set; }
}

public class MissingPaymentLine
{
    public int OrderId { get; set; }
    public string PaymentStatus { get; set; } = string.Empty;
    public string? PayPalOrderId { get; set; }
    public string? AuthorizationId { get; set; }
    public string? CaptureId { get; set; }
    public decimal Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateTimeOffset? ActivityAt { get; set; }
    public string? Note { get; set; }
}

/// <summary>
/// Operator report: PayPal's own transaction records for a date range lined up against eShop orders, both ways.
/// </summary>
public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, ReconciliationService service, CancellationToken ct) =>
            {
                return await HandleAsync(from, to, service, ct);
            })
            .Produces<ReconciliationResponse>()
            .WithTags("ReconciliationEndpoints");
    }

    public async Task<IResult> HandleAsync(string? from, string? to, ReconciliationService service, CancellationToken ct)
    {
        var start = ParseInstant(from, "from");
        var end = ParseInstant(to, "to");
        var report = await service.BuildAsync(start, end, ct);

        static TransactionLine Line(ReconciledTransaction r) => new()
        {
            TransactionId = r.Transaction.TransactionId,
            EventCode = r.Transaction.EventCode,
            PayPalStatus = r.Transaction.Status,
            InitiatedAt = r.Transaction.InitiatedAt,
            Amount = r.Transaction.Amount,
            Currency = r.Transaction.Currency,
            Fee = r.Transaction.Fee,
            InvoiceId = r.Transaction.InvoiceId,
            CustomField = r.Transaction.CustomField,
            ReferenceId = r.Transaction.ReferenceId,
            OrderId = r.OrderId,
            EshopPaymentStatus = r.PaymentStatus,
            MatchedBy = r.MatchedBy,
            Note = r.Discrepancy,
        };

        var response = new ReconciliationResponse
        {
            From = report.From,
            To = report.To,
            Complete = report.Complete,
            IncompleteReason = report.IncompleteReason,
            PagesRead = report.PagesRead,
            PayPalDataRefreshedAt = report.ProviderDataRefreshedAt,
            Matched = report.Matched.Select(Line).ToList(),
            UnknownToEshop = report.UnknownToEshop.Select(Line).ToList(),
            MissingFromPayPal = report.MissingFromPayPal.Select(m => new MissingPaymentLine
            {
                OrderId = m.OrderId,
                PaymentStatus = m.PaymentStatus,
                PayPalOrderId = m.ProviderOrderId,
                AuthorizationId = m.AuthorizationId,
                CaptureId = m.CaptureId,
                Amount = m.Amount,
                Currency = m.Currency,
                ActivityAt = m.ActivityAt,
                Note = m.Note,
            }).ToList(),
        };
        response.Summary = new ReconciliationSummary
        {
            PayPalTransactions = response.Matched.Count + response.UnknownToEshop.Count,
            Matched = response.Matched.Count,
            UnknownToEshop = response.UnknownToEshop.Count,
            MissingFromPayPal = response.MissingFromPayPal.Count,
            Discrepancies = response.Matched.Count(m => m.Note is not null),
        };
        return Results.Ok(response);
    }

    private static DateTimeOffset ParseInstant(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)
            || !DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            throw new PaymentValidationException($"'{name}' is required as an ISO-8601 date-time (e.g. 2026-12-01T00:00:00Z).");
        }
        return parsed;
    }
}
