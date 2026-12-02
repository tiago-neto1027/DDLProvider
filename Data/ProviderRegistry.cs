using DatabaseDdlMcp.Config;
using DatabaseDdlMcp.Providers;

namespace DatabaseDdlMcp.Data;

public sealed class ProviderRegistry
{
    private readonly IReadOnlyDictionary<string, IDatabaseProvider> _providers;

    public ProviderRegistry(IEnumerable<IDatabaseProvider> providers)
    {
        _providers = providers.ToDictionary(provider => provider.Name, StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<string> Names => _providers.Keys.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
    public IReadOnlyList<ProviderInfo> List() => _providers.Values
        .OrderBy(provider => provider.Name, StringComparer.OrdinalIgnoreCase)
        .Select(provider => new ProviderInfo(provider.Name, provider.Description))
        .ToArray();

    public IDatabaseProvider Get(string name)
    {
        if (TryGet(name, out var provider))
        {
            return provider;
        }

        throw new ConfigurationException($"Provider '{name}' is not available. Available providers: {string.Join(", ", Names)}.");
    }

    public bool TryGet(string name, out IDatabaseProvider provider) =>
        _providers.TryGetValue(name ?? "", out provider!);
}
