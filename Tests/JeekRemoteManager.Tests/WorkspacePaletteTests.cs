using JeekRemoteManager.Services;

namespace JeekRemoteManager.Tests;

public class WorkspacePaletteTests
{
    [Fact]
    public void Palette_roams_independently_of_brightness_and_defaults_to_ocean()
    {
        var directory = Directory.CreateTempSubdirectory("jrm-colors-");
        try
        {
            var machine = Path.Combine(directory.FullName, "machine.json");
            var roaming = Path.Combine(directory.FullName, "roaming.json");
            File.WriteAllText(roaming, """{"Theme":"Dark"}""");
            var settings = new SettingsService(machine, roaming);
            Assert.Equal("Ocean", WorkspacePalette.FromCode(settings.Settings.Palette).Code);
            Assert.Equal("Ocean", WorkspacePalette.FromCode("unknown").Code);

            foreach (var palette in WorkspacePalette.All)
            {
                settings.Settings.Palette = palette.Code;
                Assert.True(settings.SaveIfChanged());
                var reloaded = new SettingsService(machine, roaming);
                Assert.Equal(palette.Code, reloaded.Settings.Palette);
                Assert.Equal("Dark", reloaded.Settings.Theme);
                Assert.DoesNotContain("Palette", File.Exists(machine) ? File.ReadAllText(machine) : "");
            }
        }
        finally { directory.Delete(recursive: true); }
    }
}
