using System.Text.Json;
using ZenkaiBooster.Core;

namespace ZenkaiBooster.Tests;

public class ConfigDefaultsTests
{
    [Fact]
    public void Documented_default_config_matches_the_built_in_defaults()
    {
        // src/ZenkaiBooster/config.default.json documents the defaults that BoosterConfig writes on first start.
        // It is not read at runtime, so it must not drift from the code.
        string path = Path.Combine(RepoPaths.Root, "src", "ZenkaiBooster", "config.default.json");
        var documented = JsonSerializer.Deserialize<BoosterConfig>(File.ReadAllText(path));
        Assert.NotNull(documented);
        Assert.Equal(JsonSerializer.Serialize(new BoosterConfig()), JsonSerializer.Serialize(documented));
    }
}
