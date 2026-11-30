using Phaket.Core.Omrl;

namespace Phaket.Services;

// Loads the declarative game definitions shipped with Phaket.Core.
public static class GameDefinitions
{
    public static IReadOnlyList<GameDefinition> LoadAll() => GameDefinitionLoader.LoadShipped();
}
