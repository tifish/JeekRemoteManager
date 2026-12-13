using JeekRemoteManager.Services;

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
}
