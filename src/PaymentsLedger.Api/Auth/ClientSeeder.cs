using System.Text.Json;
using OpenIddict.Abstractions;
using PaymentsLedger.Domain.Merchants;
using PaymentsLedger.Infrastructure.Persistence;
using static OpenIddict.Abstractions.OpenIddictConstants;
using Scopes = PaymentsLedger.Api.Auth.Scopes;

namespace PaymentsLedger.Api.Auth;

public sealed record SeedMerchant(string Name, string ClientId, string ClientSecret, int FeeBps);

public sealed record SeedAdmin(string Name, string ClientId, string ClientSecret);

public static class ClientSeeder
{
    /// <summary>Creates the clients in <c>Seed:Merchants</c> and <c>Seed:Admins</c>. Existing clients are left unchanged.</summary>
    public static async Task SeedClientsAsync(this IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        var applications = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
        var configuration = scope.ServiceProvider.GetRequiredService<IConfiguration>();
        var merchants = configuration.GetSection("Seed:Merchants").Get<SeedMerchant[]>() ?? [];
        var admins = configuration.GetSection("Seed:Admins").Get<SeedAdmin[]>() ?? [];

        foreach (var seed in merchants)
        {
            if (await applications.FindByClientIdAsync(seed.ClientId) is not null)
            {
                continue;
            }

            await using var transaction = await context.Database.BeginTransactionAsync();

            var merchant = new Merchant(Guid.CreateVersion7(), seed.Name, seed.FeeBps);
            context.Merchants.Add(merchant);
            await context.SaveChangesAsync();

            var client = CreateClient(
                seed.Name, seed.ClientId, seed.ClientSecret, Scopes.PaymentsRead, Scopes.PaymentsWrite);
            client.Properties[MerchantClaims.MerchantId] = JsonSerializer.SerializeToElement(merchant.Id);
            await applications.CreateAsync(client);

            await transaction.CommitAsync();
        }

        foreach (var seed in admins)
        {
            if (await applications.FindByClientIdAsync(seed.ClientId) is null)
            {
                await applications.CreateAsync(
                    CreateClient(seed.Name, seed.ClientId, seed.ClientSecret, Scopes.LedgerAdmin));
            }
        }
    }

    private static OpenIddictApplicationDescriptor CreateClient(
        string name, string clientId, string clientSecret, params string[] scopes)
    {
        var client = new OpenIddictApplicationDescriptor
        {
            ClientId = clientId,
            ClientSecret = clientSecret,
            ClientType = ClientTypes.Confidential,
            DisplayName = name,
            Permissions = { Permissions.Endpoints.Token, Permissions.GrantTypes.ClientCredentials }
        };
        client.Permissions.UnionWith(scopes.Select(scope => Permissions.Prefixes.Scope + scope));

        return client;
    }
}
