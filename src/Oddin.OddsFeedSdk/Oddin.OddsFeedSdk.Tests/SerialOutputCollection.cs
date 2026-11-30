using Xunit;

namespace Oddin.OddsFeedSdk.Tests;

// Tests that read process-wide state (Console.Out, the shared recording logger) run alone: xunit
// runs the other collections in parallel, and a collection with parallelization disabled runs by itself.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SerialOutputCollection
{
    public const string Name = "Serial output";
}
