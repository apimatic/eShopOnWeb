using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

public class ListPaymentMethodsEndpoint : IEndpoint<IResult>
{
    private readonly IPaymentService _paymentService;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public ListPaymentMethodsEndpoint(IPaymentService paymentService, IHttpContextAccessor httpContextAccessor)
    {
        _paymentService = paymentService;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/payment-methods",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
                    () => await HandleAsync())
            .Produces<ListPaymentMethodsResponse>()
            .WithTags("PaymentMethodEndpoints");
    }

    public async Task<IResult> HandleAsync()
    {
        var httpContext = _httpContextAccessor.HttpContext;
        var username = httpContext?.User.GetRequiredUsername();
        var cancellationToken = httpContext?.RequestAborted ?? default;

        var methods = await _paymentService.GetPaymentMethodsAsync(username!, cancellationToken);
        var response = new ListPaymentMethodsResponse
        {
            PaymentMethods = methods.Select(m => new SavedCardDto
            {
                PaymentMethodId = m.PaymentMethodId,
                Brand = m.Brand,
                Last4 = m.Last4,
                Expiry = m.Expiry,
                CardholderName = m.CardholderName,
                Alias = m.Alias,
                MaskedCard = string.IsNullOrWhiteSpace(m.Last4) ? null : $"**** **** **** {m.Last4}",
                CreatedAt = m.CreatedAt
            }).ToList()
        };
        return Results.Ok(response);
    }
}
