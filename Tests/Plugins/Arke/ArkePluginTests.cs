namespace Lertaro.Plugins.Arke.Tests;

[TestClass]
public sealed class ArkePluginTests
{
    [TestMethod]
    public void EveryShippedCultureResolvesThePluginAndSettingsLabels()
    {
        var plugin = new ArkePlugin();
        foreach (var culture in new[] { "en-US", "es-ES", "ja-JP", "ko-KR", "zh-CN", "zh-HK", "zh-TW" })
        {
            var strings = plugin.GetTranslations(culture);
            foreach (var key in plugin.GetConfigSchema().Fields.Select(field => field.LabelKey)
                .Concat(["Arke_Description"]))
                Assert.IsFalse(string.IsNullOrWhiteSpace(strings.GetValueOrDefault(key)), $"{culture}: {key}");
        }
    }
}
