using Microsoft.Extensions.Time.Testing;
using Oddin.OddsFeedSdk.API.Models;
using Oddin.OddsFeedSdk.Internal.Producers;
using Xunit;
using ProducersStore = Oddin.OddsFeedSdk.Internal.Producers.Producers;

namespace Oddin.OddsFeedSdk.Tests.Internal.Producers;

public class ProducerDescriptionTest
{
    [Theory]
    [InlineData("name")]
    [InlineData("description")]
    [InlineData("api_url")]
    [InlineData("scope")]
    public void AMissingTextStaysNullForTheProducerListCheck(string attribute)
    {
        var model = new producer
        {
            id = 1,
            name = "pre",
            description = "Prematch feed",
            api_url = "https://api.example.invalid/v1/pre",
            active = true,
            scope = "prematch",
            stateful_recovery_window_in_minutes = 4320,
        };
        switch (attribute)
        {
            case "name":
                model.name = null;
                break;
            case "description":
                model.description = null;
                break;
            case "api_url":
                model.api_url = null;
                break;
            default:
                model.scope = null;
                break;
        }

        ProducerDescription description = ProducerDescription.From(model);

        Assert.Null(attribute switch
        {
            "name" => description.Name,
            "description" => description.Description,
            "api_url" => description.ApiUrl,
            _ => description.Scopes,
        });
        var thrown = Assert.Throws<InvalidOperationException>(
            () => new ProducersStore([description], new FakeTimeProvider()));
        Assert.Equal(
            "Failed to init odds feed: the producer list answered producer 1 without " + attribute,
            thrown.Message);
    }
}
