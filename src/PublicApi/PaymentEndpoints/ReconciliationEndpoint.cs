using System;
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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string? from, string? to, IPaymentService paymentService, CancellationToken cancellationToken) =>
            {
                if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to))
                {
                    throw new PaymentOperationException("The 'from' and 'to' query parameters are required in ISO-8601 date-time format.", 400, "INVALID_DATE_RANGE");
                }
                if (!PaymentEndpointHelpers.TryParseIsoDate(from, out var fromDate)
                    || !PaymentEndpointHelpers.TryParseIsoDate(to, out var toDate))
                {
                    throw new PaymentOperationException("The 'from' and 'to' query parameters must be valid ISO-8601 date-times.", 400, "INVALID_DATE_RANGE");
                }

                var report = await paymentService.ReconcileAsync(fromDate, toDate, cancellationToken);
                var response = new ReconciliationResponse
                {
                    From = report.From,
                    To = report.To,
                    PayPalTransactions = report.PayPalTransactions.Select(PaymentEndpointHelpers.ToTransactionDto).ToList(),
                    EshopOrders = report.EshopOrders.Select(PaymentEndpointHelpers.ToReconciliationOrderDto).ToList(),
                    Matched = report.Matched.Select(m => new ReconciliationMatchDto
                    {
                        OrderId = m.OrderId,
                        TransactionId = m.TransactionId,
                        Basis = m.Basis,
                        TransactionAmount = m.TransactionAmount,
                        Currency = m.Currency,
                        OrderStatus = m.OrderStatus
                    }).ToList(),
                    OnlyInPayPal = report.OnlyInPayPal.Select(PaymentEndpointHelpers.ToTransactionDto).ToList(),
                    OnlyInEshop = report.OnlyInEshop.Select(PaymentEndpointHelpers.ToReconciliationOrderDto).ToList()
                };
                response.UnmatchedPayPalTransactions = response.OnlyInPayPal;
                response.UnmatchedEshopOrders = response.OnlyInEshop;
                return Results.Ok(response);
            })
            .Produces<ReconciliationResponse>()
            .WithTags("PaymentEndpoints");
    }
}
