using TagShelf.Core.Models;
using TagShelf.Core.Services;
using Windows.Foundation;
using Xunit;

namespace TagShelf.Core.Tests;

public sealed class ViewportOptimizationTests
{
    [Fact]
    public async Task ThumbnailRequestsShareWorkAndOneCancelledRowDoesNotCancelAnother()
    {
        int loads = 0;
        CancellationToken producer = default;
        var buffered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new SharedAsyncRequests<string, int>((_, token) =>
        {
            loads++;
            producer = token;
            return buffered.Task;
        }, StringComparer.OrdinalIgnoreCase);

        using var cancelledRow = new CancellationTokenSource();
        var leaving = requests.GetAsync("96|photo.jpg", cancelledRow.Token);
        var staying = requests.GetAsync("96|PHOTO.JPG", CancellationToken.None);
        Assert.Equal(1, loads);

        cancelledRow.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leaving);
        Assert.False(producer.IsCancellationRequested);

        buffered.SetResult(42);
        Assert.Equal(42, await staying.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task LastLeavingConsumerCancelsItsLoadAndNewRequestsGetFreshWork()
    {
        var started = new List<(CancellationToken Token, TaskCompletionSource<int> Result)>();
        var requests = new SharedAsyncRequests<string, int>((_, token) =>
        {
            var result = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            started.Add((token, result));
            return result.Task;
        });
        using var visibility = new CancellationTokenSource();
        var abandoned = requests.GetAsync("photo", visibility.Token);
        visibility.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        Assert.True(Assert.Single(started).Token.IsCancellationRequested);

        var replacement = requests.GetAsync("photo", CancellationToken.None);
        Assert.Equal(2, started.Count);
        started[0].Result.SetResult(1);
        var joined = requests.GetAsync("photo", CancellationToken.None);
        Assert.Equal(2, started.Count);
        started[1].Result.SetResult(2);
        var thumbnails = await Task.WhenAll(replacement, joined).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal([2, 2], thumbnails);
    }

    [Fact]
    public async Task InvalidatingPendingThumbnailsCancelsWaitersAndKeepsSizesIndependent()
    {
        var loads = new List<(int Size, CancellationToken Token, TaskCompletionSource<int> Result)>();
        var requests = new SharedAsyncRequests<(string Path, int Size), int>((key, token) =>
        {
            var output = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            loads.Add((key.Size, token, output));
            return output.Task;
        });
        var small = requests.GetAsync(("photo.jpg", 96), CancellationToken.None);
        var large = requests.GetAsync(("photo.jpg", 256), CancellationToken.None);
        Assert.Equal([96, 256], loads.Select(load => load.Size));

        requests.CancelAll();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => small);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => large);
        Assert.All(loads, load => Assert.True(load.Token.IsCancellationRequested));
        var fresh = requests.GetAsync(("photo.jpg", 96), CancellationToken.None);
        loads[0].Result.SetResult(1);
        loads[1].Result.SetResult(2);
        loads[2].Result.SetResult(3);
        Assert.Equal(3, await fresh.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task LeavingAViewportClearsTheRowAndRejectsTheOldResultOnReturn()
    {
        var loads = new List<(CancellationToken Token, TaskCompletionSource<int> Result)>();
        var firstPublished = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        int clears = 0;
        var work = new ViewportWork<int>(token =>
        {
            var output = new TaskCompletionSource<int>();
            loads.Add((token, output));
            return output.Task;
        }, result => firstPublished.TrySetResult(result), () => clears++);

        work.SetVisible(false);
        Assert.Empty(loads);
        work.SetVisible(true);
        work.SetVisible(true);
        Assert.Single(loads);
        work.SetVisible(false);
        Assert.True(loads[0].Token.IsCancellationRequested);
        Assert.Equal(1, clears);
        work.SetVisible(true);
        loads[0].Result.SetResult(10);
        loads[1].Result.SetResult(20);
        Assert.Equal(20, await firstPublished.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        work.SetVisible(false);
        Assert.Equal(2, clears);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IndexedViewportReturnsTheSameTilesAndOrderAsTheFullScan(bool masonry)
    {
        const int width = 100;
        const int columns = 5;
        var boxes = new Rect[40_000];
        var heights = new double[columns];
        for (int index = 0; index < boxes.Length; index++)
        {
            if (masonry)
            {
                int column = Array.IndexOf(heights, heights.Min());
                double height = index % 7 == 0 ? 500 : 40 + (index * 137) % 320;
                boxes[index] = new Rect(column * width, heights[column], width, height);
                heights[column] += height + 6;
            }
            else
            {
                int row = index / columns;
                boxes[index] = new Rect(index % columns * width, row * 116, width, 110);
            }
        }
        var viewportIndex = new GalleryViewportIndex(boxes, masonry);
        var visible = new List<int>();
        var viewportTops = new[] { -300d, boxes[5].Top, boxes[7].Bottom, boxes[45].Top }
            .Concat(Enumerable.Range(1, 32).Select(page => boxes[(boxes.Length - 1) * page / 32].Top))
            .Append(boxes.Max(box => box.Bottom) + 20);
        foreach (var top in viewportTops)
        {
            double bottom = top + 512;
            var expected = Enumerable.Range(0, boxes.Length)
                .Where(index => boxes[index].Bottom >= top && boxes[index].Top <= bottom);
            viewportIndex.CollectVisible(top, bottom, visible);
            Assert.Equal(expected, visible);
        }

        new GalleryViewportIndex([], masonry).CollectVisible(0, 512, visible);
        Assert.Empty(visible);
    }
}
