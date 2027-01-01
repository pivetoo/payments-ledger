using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace PaymentsLedger.Infrastructure.Settlements;

public static class SettlementSetup
{
    public static IServiceCollection AddSettlements(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(new SettlementOptions(
            ExpectedWithin: GetPeriod(configuration, "Settlements:ExpectedWithin", TimeSpan.FromDays(2)),
            ImportWait: GetPeriod(configuration, "Settlements:ImportWait", TimeSpan.FromSeconds(30))));
        services.AddScoped<SettlementImporter>();
        services.AddScoped<ReconciliationReader>();

        return services;
    }

    private static TimeSpan GetPeriod(IConfiguration configuration, string name, TimeSpan defaultValue)
    {
        var value = configuration.GetValue(name, defaultValue);

        return value >= TimeSpan.Zero
            ? value
            : throw new InvalidOperationException($"Setting '{name}' cannot be negative.");
    }
}
