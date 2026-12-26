using JeekRemoteManager.Services;
using SvcSystems.UI.Terminal;

namespace JeekRemoteManager.Tests;

public class TerminalAppearanceTests
{
    [Theory]
    [InlineData("no such scheme", TerminalAppearance.DefaultSchemeName)]
    [InlineData("dracula", "Dracula")]
    public void Scheme_names_are_normalized(string input, string expected) =>
        Assert.Equal(expected, TerminalAppearance.NormalizeSchemeName(input));

    [Fact]
    public void Every_scheme_has_a_full_palette() =>
        Assert.All(TerminalAppearance.Schemes, scheme => Assert.Equal(16, scheme.Palette.Count));

    [Theory]
    [InlineData(0, TerminalAppearance.DefaultScrollbackLines)]
    [InlineData(5, 100)]
    [InlineData(5000, 5000)]
    [InlineData(10_000_000, 200_000)]
    public void Scrollback_is_clamped(int input, int expected) =>
        Assert.Equal(expected, TerminalAppearance.NormalizeScrollback(input));

    [Fact]
    public void The_render_cache_hooks_still_exist() =>
        Assert.True(TerminalAppearance.CanClearRenderCache,
            "SvcSystems.UI.Terminal renamed ClearFormattedTextCache or _surface; scheme switches would leave stale text colors.");

    [Fact]
    public void Monospace_scan_finds_fixed_pitch_fonts_without_bloating_managed_heap()
    {
        var before = GC.GetTotalMemory(forceFullCollection: true);
        var families = TerminalAppearance.MonospaceFamilies;
        var after = GC.GetTotalMemory(forceFullCollection: true);

        Assert.NotEmpty(families);
        Assert.Contains("Consolas", families, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Arial", families, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Segoe UI", families, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Microsoft YaHei", families, StringComparer.OrdinalIgnoreCase);
        // Scanning via Avalonia's GlyphTypeface cache retains >500 MB of glyf byte[] arrays.
        Assert.True(after - before < 32L * 1024 * 1024,
            $"Monospace scan retained {(after - before) / (1024.0 * 1024.0):F1} MiB on the managed heap.");
    }

    [Fact]
    public void Scrollback_release_clears_buffer_lines_while_model_reference_is_still_held()
    {
        var model = new TerminalControlModel(new TerminalOptions
        {
            Cols = 120,
            Rows = 30,
            Scrollback = 2000,
        });

        var chunk = string.Concat(Enumerable.Repeat(new string('x', 80) + "\r\n", 100));
        for (var i = 0; i < 10; i++)
            model.Feed(chunk);

        Assert.True(model.Terminal.Buffer.Lines.Length > 100);

        TerminalScrollbackReset.Release(model);

        Assert.Equal(0, model.Terminal.Buffer.Lines.Length);
    }
}
