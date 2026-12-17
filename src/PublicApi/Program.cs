using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using BlazorShared;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Logging;
using Microsoft.eShopWeb.PublicApi;
using Microsoft.eShopWeb.PublicApi.Middleware;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using MinimalApi.Endpoint.Configurations.Extensions;
using MinimalApi.Endpoint.Extensions;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Servers;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddEndpoints();

// Use to force loading of appsettings.json of test project
builder.Configuration.AddConfigurationFile("appsettings.test.json");
builder.Configuration.AddUserSecrets<Program>(optional: true);
MapPayPalEnvironmentVariables(builder.Configuration);
var paypalSettings = new PayPalSettings();
builder.Configuration.GetSection("PayPal").Bind(paypalSettings);
ValidatePayPalSettings(paypalSettings);

builder.Services.AddSingleton(paypalSettings);
builder.Services.AddSingleton<PaymentOperationGate>();
builder.Services.AddScoped<PayPalPaymentGateway>();
builder.Services.AddScoped<OrderPaymentService>();
builder.Services.AddScoped<SavedPaymentMethodService>();
builder.Services.AddScoped<ReconciliationService>();

builder.Services.AddPayPalServerSdkClient(options =>
    {
        options.Oauth2 = new OAuth2ClientCredentials
        {
            ClientId = paypalSettings.ClientId,
            ClientSecret = paypalSettings.ClientSecret
        };
        options.Environment = ServerEnvironment.Sandbox;
        if (!string.IsNullOrWhiteSpace(paypalSettings.BaseUrl))
        {
            options.Server.Default.Sandbox.BaseUrl = paypalSettings.BaseUrl!;
        }
        options.Timeout = TimeSpan.FromSeconds(10);
        options.Retry = new RetryOptions
        {
            MaxRetries = 2,
            Delay = TimeSpan.FromMilliseconds(500),
            BackoffFactor = 2,
            MaxJitter = TimeSpan.FromMilliseconds(100)
        };
        options.Logging = new LoggingOptions
        {
            LogRequestHeaders = false,
            LogResponseHeaders = false,
            LogRequestBody = false
        };
    })
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    });

builder.Logging.AddConsole();

Microsoft.eShopWeb.Infrastructure.Dependencies.ConfigureServices(builder.Configuration, builder.Services);

builder.Services.AddIdentity<ApplicationUser, IdentityRole>()
        .AddEntityFrameworkStores<AppIdentityDbContext>()
        .AddDefaultTokenProviders();

builder.Services.AddScoped(typeof(IRepository<>), typeof(EfRepository<>));
builder.Services.AddScoped(typeof(IReadRepository<>), typeof(EfRepository<>));
builder.Services.Configure<CatalogSettings>(builder.Configuration);
var catalogSettings = builder.Configuration.Get<CatalogSettings>() ?? new CatalogSettings();
builder.Services.AddSingleton<IUriComposer>(new UriComposer(catalogSettings));
builder.Services.AddScoped(typeof(IAppLogger<>), typeof(LoggerAdapter<>));
builder.Services.AddScoped<ITokenClaimsService, IdentityTokenClaimService>();

var configSection = builder.Configuration.GetRequiredSection(BaseUrlConfiguration.CONFIG_NAME);
builder.Services.Configure<BaseUrlConfiguration>(configSection);
var baseUrlConfig = configSection.Get<BaseUrlConfiguration>();

builder.Services.AddMemoryCache();

var key = Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY);
builder.Services.AddAuthentication(config =>
{
    config.DefaultScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(config =>
{
    config.RequireHttpsMetadata = false;
    config.SaveToken = true;
    config.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = new SymmetricSecurityKey(key),
        ValidateIssuer = false,
        ValidateAudience = false
    };
});

const string CORS_POLICY = "CorsPolicy";
builder.Services.AddCors(options =>
{
    options.AddPolicy(name: CORS_POLICY,
        corsPolicyBuilder =>
        {
            corsPolicyBuilder.WithOrigins(baseUrlConfig!.WebBase.Replace("host.docker.internal", "localhost").TrimEnd('/'));
            corsPolicyBuilder.AllowAnyMethod();
            corsPolicyBuilder.AllowAnyHeader();
        });
});

builder.Services.AddControllers();
builder.Services.AddAutoMapper(typeof(MappingProfile).Assembly);
builder.Configuration.AddEnvironmentVariables();

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo { Title = "My API", Version = "v1" });
    c.EnableAnnotations();
    c.SchemaFilter<CustomSchemaFilters>();
    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Description = @"JWT Authorization header using the Bearer scheme. \r\n\r\n 
                      Enter 'Bearer' [space] and then your token in the text input below.
                      \r\n\r\nExample: 'Bearer 12345abcdef'",
        Name = "Authorization",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.ApiKey,
        Scheme = "Bearer"
    });

    c.AddSecurityRequirement(new OpenApiSecurityRequirement()
            {
                    {
                        new OpenApiSecurityScheme
                        {
                            Reference = new OpenApiReference
                            {
                                Type = ReferenceType.SecurityScheme,
                                Id = "Bearer"
                            },
                            Scheme = "oauth2",
                            Name = "Bearer",
                            In = ParameterLocation.Header,

                        },
                        new List<string>()
                    }
            });
});

var app = builder.Build();

app.Logger.LogInformation("PublicApi App created...");

app.Logger.LogInformation("Seeding Database...");

using (var scope = app.Services.CreateScope())
{
    var scopedProvider = scope.ServiceProvider;
    try
    {
        var catalogContext = scopedProvider.GetRequiredService<CatalogContext>();
        await CatalogContextSeed.SeedAsync(catalogContext, app.Logger);

        var userManager = scopedProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var roleManager = scopedProvider.GetRequiredService<RoleManager<IdentityRole>>();
        var identityContext = scopedProvider.GetRequiredService<AppIdentityDbContext>();
        await AppIdentityDbContextSeed.SeedAsync(identityContext, userManager, roleManager);
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "An error occurred seeding the DB.");
    }
}

if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}

app.UseMiddleware<ExceptionMiddleware>();

app.UseHttpsRedirection();

app.UseRouting();

app.UseCors(CORS_POLICY);

app.UseAuthentication();
app.UseAuthorization();

// Enable middleware to serve generated Swagger as a JSON endpoint.
app.UseSwagger();

// Enable middleware to serve swagger-ui (HTML, JS, CSS, etc.), 
// specifying the Swagger JSON endpoint.
app.UseSwaggerUI(c =>
{
    c.SwaggerEndpoint("/swagger/v1/swagger.json", "My API V1");
});

app.MapControllers();
app.MapEndpoints();

app.Logger.LogInformation("LAUNCHING PublicApi");
app.Run();

static void MapPayPalEnvironmentVariables(IConfiguration configuration)
{
    Map("ClientId", "PAYPAL_CLIENT_ID");
    Map("ClientSecret", "PAYPAL_CLIENT_SECRET");
    Map("Environment", "PAYPAL_ENVIRONMENT");
    Map("Currency", "PAYPAL_CURRENCY");
    Map("BaseUrl", "PAYPAL_BASE_URL");

    void Map(string configKey, string environmentVariable)
    {
        var value = Environment.GetEnvironmentVariable(environmentVariable);
        if (!string.IsNullOrWhiteSpace(value))
        {
            configuration[$"PayPal:{configKey}"] = value;
        }
    }
}

static void ValidatePayPalSettings(PayPalSettings settings)
{
    var missing = new List<string>();
    if (string.IsNullOrWhiteSpace(settings.ClientId)) missing.Add("PayPal:ClientId");
    if (string.IsNullOrWhiteSpace(settings.ClientSecret)) missing.Add("PayPal:ClientSecret");
    if (string.IsNullOrWhiteSpace(settings.Environment)) missing.Add("PayPal:Environment");
    if (string.IsNullOrWhiteSpace(settings.Currency)) missing.Add("PayPal:Currency");

    if (missing.Count > 0)
    {
        throw new InvalidOperationException(
            $"PayPal configuration is incomplete. Set the following configuration keys (for example via user-secrets or environment variables): {string.Join(", ", missing)}.");
    }

    if (!string.Equals(settings.Environment.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
    {
        throw new InvalidOperationException(
            "PayPal:Environment is not supported by the installed PayPal Server SDK. Supported value: sandbox.");
    }

    if (!string.IsNullOrWhiteSpace(settings.BaseUrl)
        && !Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out _))
    {
        throw new InvalidOperationException("PayPal:BaseUrl must be an absolute URL when configured.");
    }
}

public partial class Program { }
