using System;

namespace Microsoft.eShopWeb.Infrastructure.Data;

public sealed record SubscriptionEnrollment(long SiteId, string Reference, DateTimeOffset CreatedAtUtc);
