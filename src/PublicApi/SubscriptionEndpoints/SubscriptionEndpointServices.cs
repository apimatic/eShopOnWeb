using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionEndpointServices(
    SubscriptionBillingService billing,
    AuthenticatedShopperResolver shopperResolver,
    IHttpContextAccessor httpContextAccessor)
{
    public SubscriptionBillingService Billing { get; } = billing;

    public AuthenticatedShopperResolver ShopperResolver { get; } = shopperResolver;

    public IHttpContextAccessor HttpContextAccessor { get; } = httpContextAccessor;
}
