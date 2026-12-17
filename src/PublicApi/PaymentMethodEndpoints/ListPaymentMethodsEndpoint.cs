using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Payments;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentMethodEndpoints;

public class ListPaymentMethodsEndpoint : IEndpoint<IResult, PaymentEndpoints.ListPaymentMethodsRequest>
{
    private readonly PaymentService _payments;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public ListPaymentMethodsEndpoint(PaymentService payments, IHttpContextAccessor httpContextAccessor)
    {
        _payments = payments;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async () =>
            {
                return await HandleAsync(new PaymentEndpoints.ListPaymentMethodsRequest());
            })
            .Produces<PaymentEndpoints.ListPaymentMethodsResponse>()
            .WithTags("PaymentMethods");
    }

    public async Task<IResult> HandleAsync(PaymentEndpoints.ListPaymentMethodsRequest request)
    {
        var buyerId = PaymentEndpoints.EndpointIdentity.RequireBuyerId(_httpContextAccessor);
        var methods = await _payments.ListPaymentMethodsAsync(
            buyerId,
            _httpContextAccessor.HttpContext?.RequestAborted ?? default);

        return Results.Ok(new PaymentEndpoints.ListPaymentMethodsResponse
        {
            PaymentMethods = methods
                .Select(PaymentEndpoints.PaymentApiMapping.ToPaymentMethodResponse)
                .ToList()
        });
    }
}
