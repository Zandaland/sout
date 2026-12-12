using Sout.Core.App;
using Sout.Core.Settings;
using Sout.Core.Shared;
using Xunit;

public class AccentTests
{
    [Theory]
    [InlineData(3, AppAccentColor.Vermilion, AppAccentColor.Teal)]
    [InlineData(3, AppAccentColor.Cobalt, AppAccentColor.Cobalt)]
    [InlineData(4, AppAccentColor.Vermilion, AppAccentColor.Vermilion)]
    public void UpgradeOnlyReplacesLegacyVermilion(int version, AppAccentColor saved, AppAccentColor expected)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var paths = new AppPaths(root.FullName);
            using var store = new JsonFileStore<GeneralSettings>(paths.GeneralSettingsPath);
            store.Save(new GeneralSettings { SettingsVersion = version, AccentColor = saved });
            using var state = new AppState(paths);
            Assert.Equal(expected, state.GeneralSettings.AccentColor);
            Assert.Equal(4, store.Load().SettingsVersion);
        }
        finally { root.Delete(true); }
    }
}
