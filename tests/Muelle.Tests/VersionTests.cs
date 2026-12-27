using Muelle.Updates;

namespace Muelle.Tests;

public class VersionTests
{
    [Theory]
    [InlineData("1.9.0", "1.10.0 1.9.5 latest 2.0 v3.0.0", "1.10.0")]
    [InlineData("v3.1", "v3.0 v3.2 v3.2.1 3.9", "v3.2")]
    [InlineData("18-alpine", "19 19-alpine 19.1-alpine 20-bookworm", "19-alpine")]
    [InlineData("1.2.3", "2021.12.15 1.2.4-rc1 1.2.3", "")]
    [InlineData("2024.1.0", "2024.10.0", "2024.10.0")]
    [InlineData("latest", "1.0", "")]
    [InlineData("1", "99999999999999999999999", "")]
    public void NewerTag(string tag, string tags, string want) => Assert.Equal(want, Versions.NewerTag(tag, tags.Split(' ')));

    [Theory]
    [InlineData("1.2.3", "24.04", "1.2.3")] // la etiqueta puede venir de la imagen base
    [InlineData("v3.1", "v3.1.7", "v3.1.7")]
    [InlineData("latest", "main", "")]
    [InlineData("18-alpine", null, "18-alpine")]
    public void OfImage(string tag, string? label, string want) =>
        Assert.Equal(want, Versions.OfImage(tag, label == null ? [] : new Dictionary<string, string> { ["org.opencontainers.image.version"] = label }));

    [Theory]
    [InlineData("v3.1.2", "v3.2.1", "v3.1.2 v3.2.1 [v3.2.1 app-3.2.0]")]
    [InlineData("3.1", "3.2", "3.1 3.2 [v3.2.1 app-3.2.0 v3.1.2]")]
    [InlineData("3.1.0-ls1", "3.1.0-ls2", "3.1.0-ls1 3.1.0-ls2 [v3.1.0]")]
    [InlineData("", "v3.2.1", "  [v3.3.0 v3.2.1 app-3.2.0 v3.1.2 v2.11.0]")] // no se sabe la actual
    [InlineData("24.04", "24.04", "  [v3.3.0 v3.2.1 app-3.2.0 v3.1.2 v2.11.0]")]
    public void SelectNotes(string from, string to, string want)
    {
        List<Release> list =
        [
            new() { Tag = "v3.3.0" }, new() { Tag = "v3.3.0-rc1", Prerelease = true }, new() { Tag = "v3.2.1" }, new() { Tag = "app-3.2.0" },
            new() { Tag = "v3.1.2" }, new() { Tag = "v2.11.0" }, new() { Tag = "v3.1.0" },
        ];
        var n = UpdateChecker.SelectNotes(list, from, to);
        Assert.Equal(want, $"{n.From} {n.To} [{string.Join(' ', n.Releases.Select(r => r.Tag))}]");
    }

    [Fact]
    public void LimitsNotes()
    {
        var n = UpdateChecker.SelectNotes([.. Enumerable.Range(0, 40).Select(i => new Release { Tag = $"1.{40 - i}.0" })], "1.1.0", "1.40.0");
        Assert.True(n.More);
        Assert.InRange(n.Releases.Count, 1, 39);
    }
}
