using JeekRemoteManager.ViewModels;

namespace JeekRemoteManager.Tests;

public sealed class FileBrowserTests
{
    [Theory]
    [InlineData("-rwxr-xr-x", "755")]
    [InlineData("-rwsr-xr-x", "4755")]
    [InlineData("-rwSr-xr-x", "4655")]
    [InlineData("-rwxr-sr-x", "2755")]
    [InlineData("-rwxr-Sr-x", "2745")]
    [InlineData("drwxrwxrwt", "1777")]
    [InlineData("drwxrwxrwT", "1776")]
    public void File_browser_octal_permissions_handle_special_mode_bits(string symbolic, string expected) =>
        Assert.Equal(expected, FileBrowserViewModel.OctalFromPermissions(symbolic));

    [Fact]
    public void FileBrowserViewModel_sanitizes_invalid_local_file_names()
    {
        Assert.Equal("a_b_c", FileBrowserViewModel.SanitizeLocalFileName("a:b*c"));
        Assert.Equal("_", FileBrowserViewModel.SanitizeLocalFileName(".."));
        Assert.Equal("_con.txt", FileBrowserViewModel.SanitizeLocalFileName("con.txt"));
        Assert.Equal(
            Path.Combine("dir_1", "file_name.txt"),
            FileBrowserViewModel.SanitizeLocalRelativePath("dir:1/file?name.txt"));
    }
}
