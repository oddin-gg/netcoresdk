using System.Threading.Tasks;
using Oddin.OddsFeedSdk.API.Models;

namespace Oddin.OddsFeedSdk.API.Abstractions;

// Kept apart from the public IApiClient so that adding the call does not break
// the code of clients that implement or mock IApiClient.
internal interface IHeroesApiClient
{
    Task<HeroesModel> GetHeroesAsync();
}
