using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed record MaxioEnrollmentAttempt(long SiteId, string Reference, DateTimeOffset CreatedAt);
