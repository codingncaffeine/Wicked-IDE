using Wicked.Core.Models;

namespace Wicked.Tests.Models;

public sealed class ModelSpeedsTests
{
    [Fact]
    public async Task AModelsSpeedIsKeptAcrossRestartsAndOneOddReplyDoesNotOwnIt()
    {
        using var profile = new TempProfile();
        var path = Path.Combine(profile.Paths.State, "model-speeds.json");
        var speeds = new ModelSpeeds(path);
        var heard = new List<string>();
        speeds.Changed += heard.Add;
        Assert.Null(speeds.Get("a/chat:Q4_K_M"));

        speeds.Record("a/chat:Q4_K_M", 40, 200);
        Assert.Equal(40, speeds.Get("a/chat:Q4_K_M")!.TokensPerSecond);
        // The first reply after a load is slow: the figure moves a third of the way, not all the way.
        speeds.Record("a/chat:Q4_K_M", 10, 200);
        Assert.Equal(30, speeds.Get("a/chat:Q4_K_M")!.TokensPerSecond, 3);
        Assert.Equal(2, speeds.Get("a/chat:Q4_K_M")!.Replies);
        speeds.Record("b/other:Q8_0", 3.26, 64);
        Assert.Equal(["a/chat:Q4_K_M", "a/chat:Q4_K_M", "b/other:Q8_0"], heard);

        await speeds.FlushAsync();
        var again = new ModelSpeeds(path);
        Assert.Equal(30, again.Get("a/chat:Q4_K_M")!.TokensPerSecond, 3);
        Assert.Equal(3.26, again.Get("b/other:Q8_0")!.TokensPerSecond, 3);
    }

    [Theory]
    [InlineData(null, 200)]
    [InlineData(0.0, 200)]
    [InlineData(-5.0, 200)]
    [InlineData(double.NaN, 200)]
    [InlineData(double.PositiveInfinity, 200)]
    [InlineData(50.0, 23)] // too short a reply to say anything about speed
    public void AReplyThatSaysNothingAboutSpeedIsLeftOut(double? speed, int tokens)
    {
        using var profile = new TempProfile();
        var speeds = new ModelSpeeds(Path.Combine(profile.Paths.State, "model-speeds.json"));
        speeds.Record("a/chat:Q4_K_M", 40, 200);

        speeds.Record("a/chat:Q4_K_M", speed, tokens);

        Assert.Equal(new ModelSpeed(40, 1, speeds.Get("a/chat:Q4_K_M")!.Measured), speeds.Get("a/chat:Q4_K_M"));
    }

    [Fact]
    public void ADamagedFileStartsAgainInsteadOfFailing()
    {
        using var profile = new TempProfile();
        var path = Path.Combine(profile.Paths.State, "model-speeds.json");
        Directory.CreateDirectory(profile.Paths.State);
        File.WriteAllText(path, "{ not json");
        var speeds = new ModelSpeeds(path);

        Assert.Null(speeds.Get("a/chat:Q4_K_M"));
        speeds.Record("a/chat:Q4_K_M", 12, 100);
        Assert.Equal(12, speeds.Get("a/chat:Q4_K_M")!.TokensPerSecond);
    }

    [Theory]
    [InlineData(1.52, "1.5 tok/s")]
    [InlineData(9.96, "10.0 tok/s")]
    [InlineData(37.6, "38 tok/s")]
    [InlineData(290.2, "290 tok/s")]
    public void TheFigureReadsAsACardShowsIt(double speed, string text) => Assert.Equal(text, ModelSpeeds.Text(speed));
}
