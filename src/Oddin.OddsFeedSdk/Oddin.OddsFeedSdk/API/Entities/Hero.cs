using Oddin.OddsFeedSdk.API.Entities.Abstractions;

namespace Oddin.OddsFeedSdk.API.Entities;

internal class Hero : IHero
{
    public Hero(long id, string name, string key, string iconPath)
    {
        Id = id;
        Name = name;
        Key = key;
        IconPath = iconPath;
    }

    public long Id { get; }
    public string Name { get; }
    public string Key { get; }
    public string IconPath { get; }
}
