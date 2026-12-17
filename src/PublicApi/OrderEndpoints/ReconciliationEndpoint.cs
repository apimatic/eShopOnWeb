using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

public class ReconciliationEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext context, IPaymentService paymentService) =>
            {
                var fromRaw = context.Request.Query["from"].FirstOrDefault();
                var toRaw = context.Request.Query["to"].FirstOrDefault();
                if (string.IsNullOrWhiteSpace(fromRaw) || string.IsNullOrWhiteSpace(toRaw))
                {
                    throw new ApiException(400, "Both 'from' and 'to' ISO-8601 date-times are required.", "INVALID_DATE_RANGE");
                }

                if (!DateTimeOffset.TryParse(fromRaw, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var from) ||
                    !DateTimeOffset.TryParse(toRaw, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var to))
                {
                    throw new ApiException(400, "'from' and 'to' must be valid ISO-8601 date-times.", "INVALID_DATE_RANGE");
                }

                var result = await paymentService.GetReconciliationAsync(from, to, context.RequestAborted);
                var transactions = result.PayPalTransactions.Select(PaymentApiHelpers.ToTransactionResponse).ToList();
                var orders = result.EshopOrders.Select(PaymentApiHelpers.ToOrderResponse).ToList();
                var matched = result.Matched.Select(match => new Dictionary<string, object?>
                {
                    ["orderId"] = match.OrderId,
                    ["paypalTransactionId"] = match.PayPalTransactionId,
                    ["paypalReferenceId"] = match.PayPalReferenceId,
                    ["transactionAmount"] = match.TransactionAmount,
                    ["orderTotal"] = match.OrderTotal,
                    ["status"] = match.Status
                }).ToList();
                var unmatchedTransactions = result.UnmatchedPayPalTransactions.Select(PaymentApiHelpers.ToTransactionResponse).ToList();
                var unmatchedOrders = result.UnmatchedEshopOrders.Select(PaymentApiHelpers.ToOrderResponse).ToList();

                var response = new Dictionary<string, object?>
                {
                    ["from"] = result.From,
                    ["to"] = result.To,
                    ["transactions"] = transactions,
                    ["paypalTransactions"] = transactions,
                    ["orders"] = orders,
                    ["eshopOrders"] = orders,
                    ["matched"] = matched,
                    ["unmatchedPayPalTransactions"] = unmatchedTransactions,
                    ["unmatchedTransactions"] = unmatchedTransactions,
                    ["unmatchedEshopOrders"] = unmatchedOrders,
                    ["unmatchedOrders"] = unmatchedOrders
                };
                return Results.Ok(response);
            })
            .WithTags("OrderEndpoints");
    }
}
