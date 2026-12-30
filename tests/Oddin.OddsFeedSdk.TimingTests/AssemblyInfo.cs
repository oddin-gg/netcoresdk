using Xunit.Sdk;
using Xunit.v3;

// xunit.v3 4.0 replaced CollectionBehavior.DisableTestParallelization with ParallelizationAttribute.
[assembly: Parallelization(Mode = ParallelMode.None)]
