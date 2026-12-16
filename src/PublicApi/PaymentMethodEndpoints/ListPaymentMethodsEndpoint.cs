using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.PaymentEndpoints;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public class ListPaymentMethodsEndpoint : IEndpoint<IResult, ListPaymentMethodsRequest, IPaymentService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext httpContext, IPaymentService paymentService) =>
            {
                var request = new ListPaymentMethodsRequest
                {
                    CallerId = httpContext.User.Identity?.Name ?? string.Empty
                };
                return await HandleAsync(request, paymentService);
            })
            .Produces<ListPaymentMethodsResponse>()
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync(ListPaymentMethodsRequest request, IPaymentService paymentService)
    {
        if (string.IsNullOrWhiteSpace(request.CallerId))
        {
            return Results.Unauthorized();
        }

        var paymentMethods = await paymentService.GetPaymentMethodsAsync(request.CallerId);
        var response = new ListPaymentMethodsResponse
        {
            PaymentMethods = paymentMethods.Select(pm => new PaymentMethodDto
            {
                PaymentMethodId = pm.Id,
                Alias = pm.Alias,
                Last4 = pm.Last4,
                Brand = pm.Brand,
                Expiry = pm.Expiry,
                CardholderName = pm.CardholderName,
                CreatedAt = pm.CreatedAt,
                LastUsedAt = pm.LastUsedAt
            }).ToList()
        };

        return Results.Ok(response);
    }
}

public class ListPaymentMethodsRequest : BaseRequest
{
    public string CallerId { get; set; } = string.Empty;
}
