using Oddin.OddsFeedSdk.Exceptions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Exceptions;

public class ItemNotFoundExceptionTests
{
    [Fact]
    public void CarriesIdMessageInnerExceptionAndTheBaseOfOneOneThirtyNine()
    {
        var inner = new InvalidOperationException("inner");
        var withCause = new ItemNotFoundException("id-1", "not found", inner);

        Assert.Equal("id-1", withCause.Id);
        Assert.Equal("not found", withCause.Message);
        Assert.Same(inner, withCause.InnerException);
        Assert.Equal(typeof(SdkException), typeof(ItemNotFoundException).BaseType);
        Assert.IsAssignableFrom<SdkException>(withCause);

        var plain = new ItemNotFoundException("id-2", "missing");
        Assert.Equal("id-2", plain.Id);
        Assert.Equal("missing", plain.Message);
        Assert.Null(plain.InnerException);

        Assert.Null(new ItemNotFoundException(null, "no id").Id);
    }
}
