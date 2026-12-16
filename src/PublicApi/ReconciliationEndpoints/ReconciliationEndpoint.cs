using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.PaymentEndpoints;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.ReconciliationEndpoints;

public class ReconciliationEndpoint : IEndpoint<IResult, ReconciliationRequest, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, IPaymentService paymentService) =>
            {
                var request = new ReconciliationRequest
                {
                    From = httpContext.Request.Query["from"].FirstOrDefault(),
                    To = httpContext.Request.Query["to"].FirstOrDefault()
                };
                return await HandleAsync(request, paymentService);
            })
            .Produces<ReconciliationResponse>()
            .WithTags("ReconciliationEndpoints");
    }

    public async Task<IResult> HandleAsync(ReconciliationRequest request, IPaymentService paymentService)
    {
        if (string.IsNullOrWhiteSpace(request.From) || string.IsNullOrWhiteSpace(request.To))
        {
            throw new PaymentOperationException(400, "Both 'from' and 'to' ISO-8601 date-time query parameters are required.");
        }

        if (!DateTimeOffset.TryParse(
                request.From,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var from) ||
            !DateTimeOffset.TryParse(
                request.To,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var to))
        {
            throw new PaymentOperationException(400, "'from' and 'to' must be valid ISO-8601 date-times.");
        }

        var result = await paymentService.ReconcileAsync(from, to);
        var response = new ReconciliationResponse
        {
            From = result.From,
            To = result.To,
            PayPalTransactions = result.PayPalTransactions,
            EshopOrders = result.EshopOrders,
            Matched = result.Matched,
            UnmatchedPayPalTransactions = result.UnmatchedPayPalTransactions,
            UnmatchedOrders = result.UnmatchedOrders
        };

        return Results.Ok(response);
    }
}

public class ReconciliationRequest : BaseRequest
{
    public string? From { get; set; }
    public string? To { get; set; }
}
