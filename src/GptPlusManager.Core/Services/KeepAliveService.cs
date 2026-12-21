using GptPlusManager.Core.Models;
using GptPlusManager.Core.Persistence;

namespace GptPlusManager.Core.Services;

public sealed record KeepAliveRunResult(int Succeeded, int Failed)
{
    public int Attempted => Succeeded + Failed;
}

/// <summary>
/// 由桌面端的时钟驱动。只负责调度，使用已有卡片的查询和提交流程，避免旧快照覆盖用户编辑。
/// 所有入口均由同一 UI 调度线程调用，等待网络时允许取消或修改计划。
/// </summary>
public sealed class KeepAliveService(SettingsRepository repository, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private SettingsRecord _settings = new() { Enabled = false };
    private CancellationTokenSource? _run;
    private readonly SemaphoreSlim _settingsGate = new(1, 1);
    private DateTimeOffset _retryAfter;

    public bool Enabled => _settings.Enabled;
    public double IntervalHours => _settings.IntervalHours;
    public DateTimeOffset? LastRun => _settings.LastKeepAlive > 0
        ? DateTimeOffset.FromUnixTimeSeconds((long)_settings.LastKeepAlive) : null;
    public DateTimeOffset? NextRun
    {
        get
        {
            if (!Enabled) return null;
            var next = DateTimeOffset.FromUnixTimeSeconds(_settings.NextKeepAlive);
            return next > _retryAfter ? next : _retryAfter;
        }
    }
    public bool IsRunning => _run is not null;
    public bool IsDue => !IsRunning && NextRun is { } next && next <= _clock.GetUtcNow();

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _settingsGate.WaitAsync(ct);
        try
        {
            var settings = await repository.LoadAsync(ct);
            var now = _clock.GetUtcNow();
            var latest = now.AddHours(settings.IntervalHours).ToUnixTimeSeconds();
            if (settings.Enabled && (settings.NextKeepAlive <= 0 || settings.NextKeepAlive > latest))
            {
                // 首次启动也持久化计划。频繁关闭再打开不应把首次保活一直往后推。
                settings.NextKeepAlive = settings.LastKeepAlive > 0
                    ? Math.Min(latest, (long)settings.LastKeepAlive + (long)(settings.IntervalHours * 3600))
                    : latest;
                await repository.SaveAsync(settings, ct);
            }
            _settings = settings;
        }
        finally { _settingsGate.Release(); }
    }

    public async Task ConfigureAsync(bool enabled, double hours, CancellationToken ct = default)
    {
        Cancel();
        await _settingsGate.WaitAsync(ct);
        try
        {
            var settings = await repository.LoadAsync(ct);
            settings.Enabled = enabled;
            settings.IntervalHours = hours;
            settings.Normalize();
            settings.NextKeepAlive = enabled ? _clock.GetUtcNow().AddHours(settings.IntervalHours).ToUnixTimeSeconds() : 0;
            await repository.SaveAsync(settings, ct);
            _settings = settings;
            _retryAfter = default;
        }
        finally { _settingsGate.Release(); }
    }

    public void Cancel() => _run?.Cancel();

    public async Task<KeepAliveRunResult?> RunIfDueAsync(Func<CancellationToken, Task<KeepAliveRunResult>> refresh)
    {
        if (!IsDue || _settingsGate.CurrentCount == 0) return null;
        using var run = new CancellationTokenSource();
        _run = run;
        try
        {
            var result = await refresh(run.Token);
            run.Token.ThrowIfCancellationRequested();
            if (result.Attempted == 0)
            {
                _retryAfter = _clock.GetUtcNow().AddMinutes(5);
                return null;
            }

            await _settingsGate.WaitAsync(run.Token);
            try
            {
                var settings = await repository.LoadAsync(run.Token);
                var now = _clock.GetUtcNow();
                settings.LastKeepAlive = now.ToUnixTimeSeconds();
                settings.NextKeepAlive = now.AddHours(settings.IntervalHours).ToUnixTimeSeconds();
                await repository.SaveAsync(settings, run.Token);
                _settings = settings;
            }
            finally { _settingsGate.Release(); }
            return result;
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested) { return null; }
        catch
        {
            _retryAfter = _clock.GetUtcNow().AddMinutes(5);
            throw;
        }
        finally { _run = null; }
    }
}
