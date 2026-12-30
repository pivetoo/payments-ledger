using System.Reflection;

namespace PaymentsLedger.UnitTests;

public class ArchitectureTests
{
    [Fact]
    public void Domain_only_references_the_base_class_library()
    {
        var references = Assembly.Load("PaymentsLedger.Domain").GetReferencedAssemblies();

        Assert.All(references, reference => Assert.StartsWith("System.", reference.Name));
    }
}
