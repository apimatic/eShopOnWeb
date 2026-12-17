using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, IOrderPaymentService paymentService, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(from, to, paymentService, cancellationToken);
            })
            .Produces<ReconciliationResponse>()
            .WithTags("OrderPaymentEndpoints");
    }

    public async Task<IResult> HandleAsync(
        string? from,
        string? to,
        IOrderPaymentService paymentService,
        CancellationToken cancellationToken)
    {
        if (!TryParseDate(from, out var fromDate))
        {
            throw new PaymentException(400, "Query parameter 'from' must be an ISO-8601 date-time.", "invalid_from");
        }

        if (!TryParseDate(to, out var toDate))
        {
            throw new PaymentException(400, "Query parameter 'to' must be an ISO-8601 date-time.", "invalid_to");
        }

        var report = await paymentService.ReconcileAsync(fromDate, toDate, cancellationToken);
        return Results.Ok(new ReconciliationResponse
        {
            From = report.From,
            To = report.To,
            PayPalTransactions = report.PayPalTransactions,
            EshopOrders = report.EshopOrders,
            UnmatchedPayPalTransactions = report.UnmatchedPayPalTransactions,
            UnmatchedEshopOrders = report.UnmatchedEshopOrders,
            Truncated = report.Truncated,
            PagesFetched = report.PagesFetched,
            TotalPages = report.TotalPages,
            PayPalReturnedNoTransactions = report.PayPalReturnedNoTransactions,
            Note = report.Note
        });
    }

    private static bool TryParseDate(string? value, out DateTimeOffset result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out result);
    }
}

public class ReconciliationResponse : BaseResponse
{
    public DateTimeOffset From { get; set; }
    public DateTimeOffset To { get; set; }
    public System.Collections.Generic.List<Microsoft.eShopWeb.ApplicationCore.Models.Payments.PayPalTransactionRecord> PayPalTransactions { get; set; } = new();
    public System.Collections.Generic.List<Microsoft.eShopWeb.ApplicationCore.Models.Payments.EshopOrderReconciliationRecord> EshopOrders { get; set; } = new();
    public System.Collections.Generic.List<Microsoft.eShopWeb.ApplicationCore.Models.Payments.PayPalTransactionRecord> UnmatchedPayPalTransactions { get; set; } = new();
    public System.Collections.Generic.List<Microsoft.eShopWeb.ApplicationCore.Models.Payments.EshopOrderReconciliationRecord> UnmatchedEshopOrders { get; set; } = new();
    public bool Truncated { get; set; }
    public int PagesFetched { get; set; }
    public int? TotalPages { get; set; }
    public bool PayPalReturnedNoTransactions { get; set; }
    public string? Note { get; set; }
}
