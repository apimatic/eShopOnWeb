using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MaxioSettings
{
    public string ApiKey { get; set; } = "";
    public string Subdomain { get; set; } = "";
    public string ProductFamilyHandle { get; set; } = "";
    public string? BaseUrl { get; set; }
}

/// <summary>Owns the single SDK transport and prevents an automatic write resend.</summary>
public sealed class BillingSdk : IDisposable
{
    private readonly HttpClient _http;
    private readonly WriteOnceHandler _guard;
    public MaxioAdvancedBillingClient Client { get; }

    public BillingSdk(MaxioSettings settings)
        : this(settings, new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { }

    public BillingSdk(MaxioSettings settings, HttpMessageHandler handler)
    {
        _guard = new WriteOnceHandler { InnerHandler = handler };
        _http = new HttpClient(_guard) { Timeout = Timeout.InfiniteTimeSpan };
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" },
            Timeout = TimeSpan.FromSeconds(10),
            Retry = RetryOptions.Disabled(),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false }
        };
        options.Server.Production.Us.Site = settings.Subdomain;
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            options.Server.Production.Us.BaseUrl = settings.BaseUrl;
        Client = new MaxioAdvancedBillingClient(_http, options);
    }

    public IDisposable BeginWrite() => _guard.Begin();
    public void Dispose() => _http.Dispose();

    private sealed class WriteOnceHandler : DelegatingHandler
    {
        private readonly AsyncLocal<WriteScope?> _scope = new();
        public IDisposable Begin()
        {
            if (_scope.Value != null) throw new InvalidOperationException("Nested billing writes are not supported.");
            var scope = new WriteScope(this);
            _scope.Value = scope;
            return scope;
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Get && request.Method != HttpMethod.Head)
            {
                var scope = _scope.Value ?? throw new InvalidOperationException("Billing writes require a write scope.");
                if (Interlocked.Increment(ref scope.Sends) != 1) throw new WriteResendBlockedException();
            }
            return base.SendAsync(request, cancellationToken);
        }
        private sealed class WriteScope(WriteOnceHandler owner) : IDisposable
        {
            public int Sends;
            public void Dispose() => owner._scope.Value = null;
        }
    }
}

public sealed class WriteResendBlockedException : Exception { }
