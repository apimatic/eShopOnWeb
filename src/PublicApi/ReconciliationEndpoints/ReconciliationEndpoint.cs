using System;
using System.Globalization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Services;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.ReconciliationEndpoints;

public sealed class ReconciliationQueryRequest
{
    public string? From { get; set; }
    public string? To { get; set; }
}

public class ReconciliationEndpoint : IEndpoint<IResult, ReconciliationQueryRequest, PaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, PaymentService paymentService) =>
            {
                var request = new ReconciliationQueryRequest
                {
                    From = httpContext.Request.Query["from"].ToString(),
                    To = httpContext.Request.Query["to"].ToString()
                };
                return await HandleAsync(request, paymentService);
            })
            .Produces<ReconciliationResponse>()
            .WithTags("ReconciliationEndpoints");
    }

    public async Task<IResult> HandleAsync(ReconciliationQueryRequest request, PaymentService paymentService)
    {
        if (string.IsNullOrWhiteSpace(request.From) || string.IsNullOrWhiteSpace(request.To))
        {
            throw new PaymentOperationException(400, "Both 'from' and 'to' ISO-8601 date-time query parameters are required.");
        }

        if (!DateTimeOffset.TryParse(
                request.From,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var from) ||
            !DateTimeOffset.TryParse(
                request.To,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var to))
        {
            throw new PaymentOperationException(400, "'from' and 'to' must be valid ISO-8601 date-times.");
        }

        var response = await paymentService.ReconcileAsync(from, to, System.Threading.CancellationToken.None);
        return Results.Ok(response);
    }
}
