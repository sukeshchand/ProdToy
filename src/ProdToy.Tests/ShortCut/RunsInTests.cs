using System.Text.Json;
using ProdToy.Plugins.ShortCutManager;
using Xunit;
using Shortcut = ProdToy.Plugins.ShortCutManager.Shortcut;

namespace ProdToy.Tests.ShortCut;

/// <summary>Where a shortcut runs in the Consolidated Launcher: saved, loaded,
/// and unchanged for a shortcut saved before the choice existed.</summary>
public class RunsInTests
{
    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };

    [Fact]
    public void OldFileWithoutTheField_LoadsAsLog()
    {
        var list = JsonSerializer.Deserialize<List<Shortcut>>(
            """[{"id":"a","name":"Claude","profile":"claude","claudeArgs":"--continue"}]""")!;
        Assert.Equal(RunsIn.Log, list[0].RunsIn);
    }

    [Theory]
    [InlineData("log")]
    [InlineData("terminalTab")]
    [InlineData("outside")]
    public void SavedAsAWord_AndLoadedBack(string word)
    {
        RunsIn value = RunsInJsonConverter.Parse(word);
        Assert.Equal(word, RunsInJsonConverter.ToWord(value));
        string json = JsonSerializer.Serialize(new List<Shortcut> { new() { Id = "a", Name = "n", RunsIn = value } }, Opts);
        Assert.Contains($"\"runsIn\": \"{word}\"", json);
        Assert.Equal(value, JsonSerializer.Deserialize<List<Shortcut>>(json)![0].RunsIn);
    }

    [Fact]
    public void TheThreeWords_AreThreeDifferentValues()
        => Assert.Equal(3, new[] { "log", "terminalTab", "outside" }.Select(RunsInJsonConverter.Parse).Distinct().Count());

    [Theory]
    [InlineData("""[{"id":"a","runsIn":"somethingNewer"}]""")]
    [InlineData("""[{"id":"a","runsIn":7}]""")]
    [InlineData("""[{"id":"a","runsIn":null}]""")]
    [InlineData("""[{"id":"a","runsIn":{"x":1}}]""")]
    public void UnknownValue_LoadsAsLog_AndKeepsTheList(string json)
    {
        var list = JsonSerializer.Deserialize<List<Shortcut>>(json)!;
        Assert.Single(list);
        Assert.Equal(RunsIn.Log, list[0].RunsIn);
    }

    [Fact]
    public void OtherFieldsSurviveBesideIt()
    {
        var list = JsonSerializer.Deserialize<List<Shortcut>>(
            """[{"id":"a","runsIn":"terminalTab","claudeArgs":"--continue","requireAdmin":true}]""")!;
        Assert.Equal(RunsIn.TerminalTab, list[0].RunsIn);
        Assert.Equal("--continue", list[0].Args);
        Assert.True(list[0].RequireAdmin);
    }

    [Theory]
    [InlineData("log", 0)]
    [InlineData("terminalTab", 1)]
    [InlineData("outside", 2)]
    public void EditorRow_RoundTrips(string word, int row)
    {
        RunsIn value = RunsInJsonConverter.Parse(word);
        Assert.Equal(row, ShortcutEditForm.RunsInToIndex(value));
        Assert.Equal(value, ShortcutEditForm.RunsInFromIndex(row));
    }

    [Fact]
    public void EditorRow_OutOfRange_IsLog()
        => Assert.Equal(RunsIn.Log, ShortcutEditForm.RunsInFromIndex(-1));
}
