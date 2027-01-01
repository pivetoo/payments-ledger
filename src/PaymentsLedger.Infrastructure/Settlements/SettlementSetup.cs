using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace PaymentsLedger.Infrastructure.Settlements;

public static class SettlementSetup
{
    private const string ExpectedWithinSetting = "Settlements:ExpectedWithin";

    public static IServiceCollection AddSettlements(this IServiceCollection services, IConfiguration configuration)
    {
        var expectedWithin = configuration.GetValue(ExpectedWithinSetting, TimeSpan.FromDays(2));

        if (expectedWithin < TimeSpan.Zero)
        {
            throw new InvalidOperationException($"Setting '{ExpectedWithinSetting}' cannot be negative.");
        }

        services.AddSingleton(new SettlementOptions(expectedWithin));
        services.AddScoped<SettlementImporter>();
        services.AddScoped<ReconciliationReader>();

        return services;
    }
}
