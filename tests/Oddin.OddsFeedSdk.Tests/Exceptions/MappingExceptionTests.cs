using Oddin.OddsFeedSdk.Exceptions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Exceptions;

public class MappingExceptionTests
{
    [Fact]
    public void CarriesMessageInnerExceptionAndTheBaseOfOneOneThirtyNine()
    {
        var inner = new InvalidOperationException("inner");
        var exception = new MappingException("mapping failed", inner);

        Assert.Equal("mapping failed", exception.Message);
        Assert.Same(inner, exception.InnerException);
        Assert.Equal(typeof(SdkException), typeof(MappingException).BaseType);
        Assert.IsAssignableFrom<SdkException>(exception);
    }
}
