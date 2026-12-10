using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

/// <summary>
/// Operator action: reconciles PayPal's transaction record against eShop orders for a range.
/// </summary>
public class ReconciliationEndpoint : IEndpoint<IResult, ReconciliationRequest, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
                    AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (DateTimeOffset? from, DateTimeOffset? to, IPaymentService paymentService) =>
                {
                    return await HandleAsync(new ReconciliationRequest { From = from, To = to }, paymentService);
                })
            .Produces<ReconciliationResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(ReconciliationRequest request, IPaymentService paymentService)
    {
        if (request.From is null || request.To is null)
        {
            return Results.BadRequest(new { message = "Both 'from' and 'to' ISO-8601 date-times are required." });
        }

        if (request.To < request.From)
        {
            return Results.BadRequest(new { message = "'to' must be on or after 'from'." });
        }

        var report = await paymentService.ReconcileAsync(
            request.From.Value,
            request.To.Value,
            CancellationToken.None);

        return Results.Ok(PaymentResponseMapper.ToResponse(report));
    }
}
