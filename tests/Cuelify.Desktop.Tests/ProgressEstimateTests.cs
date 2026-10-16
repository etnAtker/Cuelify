using Avalonia.Headless.XUnit;
using Cuelify.Desktop.ViewModels;
using Xunit;

namespace Cuelify.Desktop.Tests;

public sealed class ProgressEstimateTests
{
    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(double seconds) => _ticks += TimeSpan.FromSeconds(seconds).Ticks;
    }

    [AvaloniaFact]
    public void EstimateUsesMeasuredProgressExcludesStartupAndResetsAcrossUnitsTotalsAndSteps()
    {
        var clock = new Clock(); var model = new OperationProgressViewModel(clock);
        using var scope = model.Begin("识别", immediate: true);
        scope.Update("加载模型", new(0, 10), "片");
        clock.Advance(60); Assert.False(model.HasRemaining);
        scope.Update("识别", new(2, 10), "片");
        clock.Advance(8); scope.Update("识别", new(4, 10), "片");
        Assert.Equal("本步骤预计剩余 00:24", model.Remaining);
        scope.Update("下一步骤", reset: true); Assert.False(model.HasRemaining);
        scope.Update("翻译", new(1, 10), "条");
        clock.Advance(2); scope.Update("翻译", new(2, 10), "条");
        Assert.Equal("本步骤预计剩余 00:16", model.Remaining);
        scope.Update("变更总量", new(2, 20), "条"); Assert.False(model.HasRemaining);
        clock.Advance(2); scope.Update("翻译", new(3, 20), "条"); Assert.True(model.HasRemaining);
        scope.Update("下载", new(3, 20), "字节"); Assert.False(model.HasRemaining);
        clock.Advance(2); scope.Update("下载", new(4, 20), "字节"); Assert.True(model.HasRemaining);
        scope.Update("回退", new(1, 20), "字节"); Assert.False(model.HasRemaining);
    }

    [AvaloniaFact]
    public void UnknownShortCachedCompleteFailedAndCancelledOperationsNeverInventRemainingTime()
    {
        var clock = new Clock(); var model = new OperationProgressViewModel(clock);
        using var first = model.Begin("任务");
        clock.Advance(3); first.Update("未知", new(0, 0)); Assert.False(model.HasRemaining);
        first.Update("缓存", new(5, 10), "片");
        clock.Advance(.05); first.Update("缓存", new(9, 10), "片"); Assert.False(model.HasRemaining);
        first.Update("缓存完成", new(10, 10), "片"); Assert.False(model.HasRemaining);
        using var next = model.Begin("新任务");
        first.Update("旧通知", new(1, 10), "片"); Assert.False(model.HasTotal);
        next.Update("识别", new(1, 5), "片");
        clock.Advance(2); next.Update("识别", new(2, 5), "片"); Assert.True(model.HasRemaining);
        next.Update("部分失败", new(2, 5, Failed: 3), "片"); Assert.False(model.HasRemaining);
        next.Update("重试", new(2, 5), "片"); Assert.True(model.HasRemaining);
        model.Cancel(); Assert.False(model.HasRemaining);
        next.Update("晚到通知", new(3, 5), "片"); Assert.False(model.HasRemaining);
        next.Dispose(); Assert.False(model.IsActive); Assert.False(model.HasRemaining);
    }
}
