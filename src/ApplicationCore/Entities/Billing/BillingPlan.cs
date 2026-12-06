using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

/// <summary>A subscription plan the shop offers. Backed by a Maxio product.</summary>
public class BillingPlan : BaseEntity, IAggregateRoot
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public decimal MonthlyPrice { get; set; }
    public int CatalogBrandId { get; set; }
    public int MaxioProductId { get; set; }
    public int MaxioProductFamilyId { get; set; }
    public int? MaxioDefaultPricePointId { get; set; }
}

/// <summary>Claim on a plan handle; its primary key refuses a second concurrent plan creation.</summary>
public class BillingPlanClaim
{
    public string Handle { get; set; } = string.Empty;
}

/// <summary>Claim on a (user, plan) subscribe in flight; its primary key refuses a concurrent duplicate.</summary>
public class BillingSubscriptionClaim
{
    public string UserId { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
}

/// <summary>Claim on a (plan, currency) price; its primary key refuses a second price for the same currency.</summary>
public class BillingCurrencyPriceClaim
{
    public int PlanId { get; set; }
    public string Currency { get; set; } = string.Empty;
}
