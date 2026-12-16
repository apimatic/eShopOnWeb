using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.OrderEndpoints;

/// <summary>
/// Operator report comparing PayPal transactions against eShop orders for a date range.
/// </summary>
public class ReconciliationEndpoint : IEndpoint<IResult, ReconciliationRequest, HttpContext>
{
    private readonly IPaymentService _paymentService;

    public ReconciliationEndpoint(IPaymentService paymentService)
    {
        _paymentService = paymentService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/reconciliation",
            [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext) =>
            {
                var request = new ReconciliationRequest
                {
                    From = httpContext.Request.Query["from"].ToString(),
                    To = httpContext.Request.Query["to"].ToString()
                };
                return await HandleAsync(request, httpContext);
            })
            .Produces<ReconciliationResponse>()
            .WithTags("OrderEndpoints");
    }

    public async Task<IResult> HandleAsync(ReconciliationRequest request, HttpContext httpContext)
    {
        var from = EndpointHelpers.ParseIsoDateTime(request.From, "from");
        var to = EndpointHelpers.ParseIsoDateTime(request.To, "to");
        var response = await _paymentService.ReconcileAsync(from, to, httpContext.RequestAborted);
        return Results.Ok(response);
    }
}
