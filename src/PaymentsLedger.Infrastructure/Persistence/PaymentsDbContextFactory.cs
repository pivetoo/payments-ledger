using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace PaymentsLedger.Infrastructure.Persistence;

/// <summary>Used only by dotnet-ef to generate migrations. It never connects to a database.</summary>
internal sealed class PaymentsDbContextFactory : IDesignTimeDbContextFactory<PaymentsDbContext>
{
    public PaymentsDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<PaymentsDbContext>().UseNpgsql();
        PaymentsDbContext.ConfigureModel(options);
        return new PaymentsDbContext(options.Options);
    }
}
