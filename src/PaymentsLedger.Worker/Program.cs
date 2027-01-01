namespace PaymentsLedger.Worker;

public sealed class Program
{
    public static void Main(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.Services.AddWorker(builder.Configuration, builder.Environment);

        builder.Build().Run();
    }
}
