using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Wicked.Core.Lsp;

namespace Wicked.Tests.Lsp;

public sealed class LoadingWatchTests
{
    private static JsonElement Progress(string token, string kind) =>
        JsonDocument.Parse($$$"""{"token":"{{{token}}}","value":{"kind":"{{{kind}}}","title":"Loading"}}""").RootElement.Clone();

    [Fact]
    public void AServerIsLoadingUntilItsFirstWorkIsDoneAndNotAgainAfterwards()
    {
        var time = new FakeTimeProvider();
        var watch = new LoadingWatch(time);
        Assert.False(watch.IsLoading);

        // Two steps with a short gap between them are one load.
        watch.Report(Progress("a", "begin"));
        watch.Report(Progress("a", "report"));
        Assert.True(watch.IsLoading);
        watch.Report(Progress("a", "end"));
        time.Advance(LoadingWatch.Quiet / 2);
        watch.Report(Progress("b", "begin"));
        time.Advance(LoadingWatch.Quiet * 3);
        Assert.True(watch.IsLoading);

        watch.Report(Progress("b", "end"));
        time.Advance(LoadingWatch.Quiet * 2);
        Assert.True(SpinWait.SpinUntil(() => !watch.IsLoading, TimeSpan.FromSeconds(5)), "it never finished loading");

        // The check it runs on the next save is not loading.
        watch.Report(Progress("c", "begin"));
        Assert.False(watch.IsLoading);
    }

    [Fact]
    public void AReportThatIsNotWorkInProgressIsPassedOver()
    {
        var watch = new LoadingWatch();
        watch.Report(JsonDocument.Parse("""{"token":1,"value":[1,2]}""").RootElement);
        watch.Report(JsonDocument.Parse("""{"value":{"kind":"begin"}}""").RootElement);
        watch.Report(Progress("a", "end"));
        Assert.False(watch.IsLoading);
    }
}
