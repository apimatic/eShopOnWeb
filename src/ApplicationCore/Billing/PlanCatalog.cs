using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The plans the application offers for subscription.
/// </summary>
/// <param name="ProductFamilyHandle">The billing product family the plans were read from.</param>
/// <param name="Plans">The plans, in the order the billing system returned them.</param>
/// <param name="IsTruncated">
/// True when the read stopped at the application's page cap while more plans may exist; the list is then
/// partial and a plan missing from it is not proof the plan does not exist.
/// </param>
public sealed record PlanCatalog(string ProductFamilyHandle, IReadOnlyList<SubscriptionPlan> Plans, bool IsTruncated);
