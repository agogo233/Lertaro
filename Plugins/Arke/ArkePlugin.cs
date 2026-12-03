using Lertaro.PluginSdk.Abstractions;
using Lertaro.PluginSdk.Abstractions.Plugins;
using Lertaro.PluginSdk.Services;

namespace Lertaro.Plugins.Arke;

public sealed class ArkePlugin : IPlugin, IConfigurable, ITranslationProvider
{
    internal const string Id = "Lertaro.Plugins.Arke";
    public string Name => "arke";
    public string Description => TranslationService.Get("Arke_Description");
    public IReadOnlyList<string> SupportedCultures => TranslationService.GetSupportedCultures(typeof(ArkePlugin).Assembly);
    public IReadOnlyDictionary<string, string> GetTranslations(string cultureName) =>
        TranslationService.LoadEmbeddedTranslations(typeof(ArkePlugin).Assembly, cultureName, "Plugin");

    public PluginConfigSchema GetConfigSchema() => new() { Fields = [
        new() { Key = "ExecutablePath", FieldType = ConfigFieldType.FilePath, LabelKey = "Arke_Path", DefaultValue = "" },
    ] };
}
