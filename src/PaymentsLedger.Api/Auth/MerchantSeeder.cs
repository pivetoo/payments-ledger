using System.Text.Json;
using OpenIddict.Abstractions;
using PaymentsLedger.Domain.Merchants;
using PaymentsLedger.Infrastructure.Persistence;
using static OpenIddict.Abstractions.OpenIddictConstants;
using Scopes = PaymentsLedger.Api.Auth.Scopes;

namespace PaymentsLedger.Api.Auth;

public sealed record SeedMerchant(string Name, string ClientId, string ClientSecret, int FeeBps);

public static class MerchantSeeder
{
    /// <summary>Creates the merchants listed in <c>Seed:Merchants</c>. Existing clients are left unchanged.</summary>
    public static async Task SeedMerchantsAsync(this IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        var applications = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();
        var merchants = scope.ServiceProvider.GetRequiredService<IConfiguration>()
            .GetSection("Seed:Merchants").Get<SeedMerchant[]>() ?? [];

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

            await applications.CreateAsync(new OpenIddictApplicationDescriptor
            {
                ClientId = seed.ClientId,
                ClientSecret = seed.ClientSecret,
                ClientType = ClientTypes.Confidential,
                DisplayName = seed.Name,
                Permissions =
                {
                    Permissions.Endpoints.Token,
                    Permissions.GrantTypes.ClientCredentials,
                    Permissions.Prefixes.Scope + Scopes.PaymentsRead,
                    Permissions.Prefixes.Scope + Scopes.PaymentsWrite
                },
                Properties = { [MerchantClaims.MerchantId] = JsonSerializer.SerializeToElement(merchant.Id) }
            });

            await transaction.CommitAsync();
        }
    }
}
