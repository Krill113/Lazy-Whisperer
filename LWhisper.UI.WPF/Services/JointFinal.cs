using LWhisper.Core.Models;
using Serilog;

namespace LWhisper.UI.WPF.Services;

/// <summary>Один проход по исходному звуку вместо склейки черновиков. Один экземпляр на запись.</summary>
internal sealed class JointFinal(Func<AudioData, CancellationToken, Task<string>> decode) : IDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly List<(int First, int Count, Task<string> Result)> _blocks = new();

    internal void Add(int first, int count, AudioData audio)
    {
        var token = _stop.Token;
        _blocks.Add((first, count, Task.Run(async () =>
        {
            try { return await decode(audio, token); }
            catch (OperationCanceledException) { return string.Empty; }
            catch (Exception ex)
            {
                Log.Warning("Совместный финал пропущен: {Error}", ex.GetType().Name);
                return string.Empty;
            }
        })));
    }

    internal Task Completion => Task.WhenAll(_blocks.Select(b => b.Result));

    internal async Task ApplyAsync(Dictionary<int, string> texts)
    {
        // Нативный декодер может отреагировать на отмену позже. Не задерживаем вставку до его выхода.
        try { await Completion.WaitAsync(TimeSpan.FromMilliseconds(500)); }
        catch (TimeoutException)
        {
            _ = _stop.CancelAsync();
            Log.Debug("Не все блоки готовы за 500 мс, для них остаётся черновик");
        }

        foreach (var (first, count, result) in _blocks)
        {
            if (!result.IsCompletedSuccessfully) continue;
            var candidate = await result;
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            texts[first] = candidate;
            for (int i = 1; i < count; i++) texts.Remove(first + i);
            Log.Debug("Принят непрерывный блок: первый сегмент {First}, фраз {Count}", first, count);
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _stop.Dispose();
    }
}
