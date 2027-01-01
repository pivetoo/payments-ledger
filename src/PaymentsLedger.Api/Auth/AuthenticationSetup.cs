using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authorization;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using OpenIddict.Validation.AspNetCore;
using PaymentsLedger.Infrastructure.Persistence;
using static OpenIddict.Abstractions.OpenIddictConstants;
using Scopes = PaymentsLedger.Api.Auth.Scopes;

namespace PaymentsLedger.Api.Auth;

public static class AuthenticationSetup
{
    private const string TokenPath = "/connect/token";

    public static IServiceCollection AddTokenAuthentication(
        this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        services.AddOpenIddict()
            .AddCore(options => options.UseEntityFrameworkCore().UseDbContext<PaymentsDbContext>())
            .AddServer(options =>
            {
                options.SetTokenEndpointUris(TokenPath)
                    .AllowClientCredentialsFlow()
                    .RegisterScopes(Scopes.PaymentsRead, Scopes.PaymentsWrite, Scopes.LedgerAdmin)
                    .SetAccessTokenLifetime(TimeSpan.FromHours(1))
                    .DisableAccessTokenEncryption()
                    .DisableTokenStorage()
                    // Required by OpenIddict, but only used for token types this API does not issue.
                    .AddEncryptionKey(new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32)));

                // Without a fixed issuer, a token would only be valid on the host name that issued it.
                var issuer = configuration["Auth:Issuer"];
                if (!string.IsNullOrWhiteSpace(issuer))
                {
                    options.SetIssuer(new Uri(issuer));
                }
                else if (!environment.IsDevelopment())
                {
                    throw new InvalidOperationException("Setting 'Auth:Issuer' is required outside development.");
                }

                var aspNetCore = options.UseAspNetCore().EnableTokenEndpointPassthrough();

                if (environment.IsDevelopment())
                {
                    aspNetCore.DisableTransportSecurityRequirement();
                }

                var signingKey = configuration["Auth:SigningKeyPem"];
                if (!string.IsNullOrWhiteSpace(signingKey))
                {
                    options.AddSigningKey(ReadSigningKey(signingKey));
                }
                else if (environment.IsDevelopment())
                {
                    options.AddEphemeralSigningKey();
                }
                else
                {
                    throw new InvalidOperationException(
                        "Setting 'Auth:SigningKeyPem' is required outside development.");
                }
            })
            .AddValidation(options =>
            {
                options.UseLocalServer();
                // URLs end up in logs and browser histories, so tokens are only read from the header.
                options.UseAspNetCore()
                    .DisableAccessTokenExtractionFromQueryString()
                    .DisableAccessTokenExtractionFromBodyForm();
            });

        services.AddAuthentication(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
        services.AddAuthorizationBuilder()
            // Endpoints are closed unless they explicitly allow anonymous access.
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build())
            .AddMerchantPolicy(Scopes.PaymentsRead)
            .AddMerchantPolicy(Scopes.PaymentsWrite)
            .AddPolicy(Scopes.LedgerAdmin, policy => policy
                .RequireAuthenticatedUser()
                .RequireAssertion(context =>
                    context.User.HasScope(Scopes.LedgerAdmin) && !context.User.HasClaim(MerchantClaims.MerchantId)));

        return services;
    }

    public static void MapTokenEndpoint(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapPost(TokenPath, IssueTokenAsync).AllowAnonymous().ExcludeFromDescription();

    private static AuthorizationBuilder AddMerchantPolicy(this AuthorizationBuilder builder, string scope) =>
        builder.AddPolicy(scope, policy => policy
            .RequireAuthenticatedUser()
            .RequireClaim(MerchantClaims.MerchantId)
            .RequireAssertion(context => context.User.HasScope(scope)));

    // OpenIddict has already validated the client, its secret and the requested scopes.
    private static async Task<IResult> IssueTokenAsync(
        HttpContext httpContext, IOpenIddictApplicationManager applications, CancellationToken cancellationToken)
    {
        var request = httpContext.GetOpenIddictServerRequest()
            ?? throw new InvalidOperationException("The OpenID Connect request is not available.");
        var application = await applications.FindByClientIdAsync(request.ClientId!, cancellationToken)
            ?? throw new InvalidOperationException("The client no longer exists.");
        var properties = await applications.GetPropertiesAsync(application, cancellationToken);

        var identity = new ClaimsIdentity(
            TokenValidationParameters.DefaultAuthenticationType, Claims.Name, Claims.Role);
        identity.SetClaim(Claims.Subject, request.ClientId);
        // Admins have no merchant, so merchant endpoints reject them.
        if (properties.TryGetValue(MerchantClaims.MerchantId, out var merchantId))
        {
            identity.SetClaim(MerchantClaims.MerchantId, merchantId.GetString());
        }

        identity.SetScopes(request.GetScopes());
        identity.SetDestinations(_ => [Destinations.AccessToken]);

        return Results.SignIn(
            new ClaimsPrincipal(identity),
            authenticationScheme: OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    private static RsaSecurityKey ReadSigningKey(string pem)
    {
        var rsa = RSA.Create();
        rsa.ImportFromPem(pem);
        return new RsaSecurityKey(rsa);
    }
}
