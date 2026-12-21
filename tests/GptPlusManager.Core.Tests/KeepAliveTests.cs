using GptPlusManager.Core.Models;
using GptPlusManager.Core.Persistence;
using GptPlusManager.Core.Services;

namespace GptPlusManager.Core.Tests;

public sealed class KeepAliveTests : IDisposable
{
    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1800000000);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly TemporaryDirectory _root = new();
    private readonly SettingsRepository _settings;
    private readonly TestClock _clock = new();
    private readonly KeepAliveService _plan;

    public KeepAliveTests()
    {
        _settings = new SettingsRepository(_root.Path);
        _plan = new KeepAliveService(_settings, _clock);
    }

    [Fact]
    public async Task FirstRun_SurvivesRestart_AndMissedIntervalsRunOnlyOnce()
    {
        await _plan.InitializeAsync();
        Assert.Equal(_clock.Now.AddHours(8), _plan.NextRun);
        _clock.Now = _clock.Now.AddHours(4);
        var restarted = new KeepAliveService(_settings, _clock);
        await restarted.InitializeAsync();
        Assert.Equal(_plan.NextRun, restarted.NextRun);
        Assert.Null(await restarted.RunIfDueAsync(_ => throw new Exception("not due")));
        _clock.Now = _clock.Now.AddHours(30);
        var result = await restarted.RunIfDueAsync(_ => Task.FromResult(new KeepAliveRunResult(1, 2)));
        Assert.Equal(3, result!.Attempted);
        Assert.Equal(_clock.Now, restarted.LastRun);
        Assert.Equal(_clock.Now.AddHours(8), restarted.NextRun);
        Assert.Equal(_clock.Now.ToUnixTimeSeconds(), (await _settings.LoadAsync()).LastKeepAlive);
        Assert.False(restarted.IsDue);
    }

    [Fact]
    public async Task Disable_CancelsRunningJobAndBlocksOverlap()
    {
        await _plan.InitializeAsync();
        _clock.Now = _clock.Now.AddHours(8);
        var running = _plan.RunIfDueAsync(async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return new KeepAliveRunResult(1, 0);
        });
        Assert.True(_plan.IsRunning);
        Assert.Null(await _plan.RunIfDueAsync(_ => throw new Exception("overlap")));
        await _plan.ConfigureAsync(false, 12);
        Assert.Null(await running);
        Assert.False(_plan.IsRunning);
        Assert.Null(_plan.LastRun);
        Assert.Null(_plan.NextRun);
        _clock.Now = _clock.Now.AddDays(3);
        Assert.False(_plan.IsDue);
        Assert.False((await _settings.LoadAsync()).Enabled);
        await _plan.ConfigureAsync(true, 12);
        Assert.Equal(_clock.Now.AddHours(12), _plan.NextRun);
    }

    [Fact]
    public async Task LegacyTimestamp_EmptyBatchAndUnexpectedFailure_BackOffWithoutRecordingSuccess()
    {
        await _settings.SaveAsync(new SettingsRecord { LastKeepAlive = _clock.Now.AddHours(-12).ToUnixTimeSeconds() });
        await _plan.InitializeAsync();
        Assert.True(_plan.IsDue);
        var previous = _plan.LastRun;
        Assert.Null(await _plan.RunIfDueAsync(_ => Task.FromResult(new KeepAliveRunResult(0, 0))));
        Assert.False(_plan.IsDue);
        _clock.Now = _clock.Now.AddMinutes(5);
        await Assert.ThrowsAsync<IOException>(() => _plan.RunIfDueAsync(_ => throw new IOException()));
        Assert.Equal(previous, _plan.LastRun);
        Assert.False(_plan.IsDue);
        Assert.Equal(_clock.Now.AddMinutes(5), _plan.NextRun);
    }

    public void Dispose()
    {
        _settings.Dispose();
        _root.Dispose();
    }
}
