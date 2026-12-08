using System;
using System.Net.Http;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Two long-lived Maxio clients. <see cref="Reads"/> keeps the SDK's default retries;
/// <see cref="Writes"/> never resends (retries off), so a write reaches Maxio at most once per call.
/// Options are captured when the singleton is built: a rotated key needs a restart.
/// </summary>
public sealed class MaxioClients
{
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(10);

    public MaxioAdvancedBillingClient Reads { get; }
    public MaxioAdvancedBillingClient Writes { get; }

    public MaxioClients(MaxioSettings settings, ILoggerFactory loggerFactory)
    {
        settings.Validate();
        Reads = Build(settings, loggerFactory, writes: false);
        Writes = Build(settings, loggerFactory, writes: true);
    }

    private static MaxioAdvancedBillingClient Build(MaxioSettings s, ILoggerFactory loggerFactory, bool writes)
    {
        var eu = string.Equals(s.Environment, "EU", StringComparison.OrdinalIgnoreCase);
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!, Password = "x" },
            Environment = eu ? ServerEnvironment.Eu : ServerEnvironment.Us,
            Timeout = AttemptTimeout,
            Retry = writes ? RetryOptions.Disabled() : new RetryOptions(),
            Logging = new LoggingOptions { LoggerFactory = loggerFactory, LogRequestBody = false },
        };

        if (eu)
        {
            options.Server.Production.Eu.Site = s.Subdomain!;
            if (!string.IsNullOrWhiteSpace(s.BaseUrl)) options.Server.Production.Eu.BaseUrl = s.BaseUrl;
        }
        else
        {
            options.Server.Production.Us.Site = s.Subdomain!;
            if (!string.IsNullOrWhiteSpace(s.BaseUrl)) options.Server.Production.Us.BaseUrl = s.BaseUrl;
        }

        var http = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        return new MaxioAdvancedBillingClient(http, options);
    }
}
