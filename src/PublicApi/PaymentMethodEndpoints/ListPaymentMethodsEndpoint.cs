using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.PublicApi.OrderPaymentEndpoints;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public class ListPaymentMethodsEndpoint : IEndpoint<IResult, HttpContext>
{
    private readonly IPaymentService _paymentService;

    public ListPaymentMethodsEndpoint(IPaymentService paymentService)
    {
        _paymentService = paymentService;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (HttpContext httpContext, System.Threading.CancellationToken cancellationToken) =>
                await HandleAsync(httpContext))
            .Produces<ListPaymentMethodsResponse>()
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(HttpContext httpContext)
    {
        var ownerId = EndpointIdentity.GetCallerId(httpContext);
        var methods = await _paymentService.GetPaymentMethodsAsync(ownerId, httpContext.RequestAborted);
        var response = new ListPaymentMethodsResponse
        {
            PaymentMethods = methods.Select(paymentMethod => new PaymentMethodDto
            {
                PaymentMethodId = paymentMethod.Id,
                Brand = paymentMethod.Brand ?? "UNKNOWN",
                Last4 = paymentMethod.Last4 ?? string.Empty,
                Expiry = paymentMethod.Expiry ?? string.Empty,
                Alias = paymentMethod.Alias,
                CreatedAt = paymentMethod.CreatedAt
            }).ToList()
        };
        return Results.Ok(response);
    }
}
