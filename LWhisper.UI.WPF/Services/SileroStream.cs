using System.Runtime.InteropServices;
using LWhisper.Core.Models;

namespace LWhisper.UI.WPF.Services;

/// <summary>Сохраняет непрерывный PCM одного блока. Паузы внутри него отделяют только черновики.</summary>
internal sealed class SileroStream(StreamingSettings settings, SileroStream.Score score, Action<AudioData> draft, Action<int, AudioData> block)
{
    internal delegate float Score(ReadOnlySpan<short> frame);
    private const int BytesPerMs = 32;
    private const int Frame = 512 * 2;
    private const int Pad = 30 * BytesPerMs;
    private readonly int _limit = Math.Clamp(settings.MaxSegmentDurationMs, 2000, 25000) * BytesPerMs;
    private readonly int _pre = (Math.Clamp(settings.PreRollBufferMs, 0, 1000) * BytesPerMs) + Pad;
    private readonly int _post = (Math.Clamp(settings.EndSilenceKeepMs, 0, 1000) * BytesPerMs) + Pad;
    private readonly byte[] _pcm = new byte[25000 * BytesPerMs];
    private int _length, _processed, _start = -1, _silence = -1;
    private int _first, _last, _count;
    private bool _continuation;
    private int _confidentFrames;
    internal int SilenceMs { get; private set; }
    internal ReadOnlySpan<byte> Pending => _pcm.AsSpan(_last, _length - _last);

    internal void Feed(ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            int take = Math.Min(Frame - (_length - _processed), data.Length);
            data[..take].CopyTo(_pcm.AsSpan(_length));
            _length += take;
            data = data[take..];
            if (_length - _processed == Frame) ScoreFrame();
        }
    }

    internal void Finish()
    {
        if (_length > _processed) ScoreFrame();
        EndPhrase(_length);
        Commit();
    }

    private void ScoreFrame()
    {
        var frame = MemoryMarshal.Cast<byte, short>(_pcm.AsSpan(_processed, _length - _processed));
        Observe(score(frame));
    }

    private void Observe(float probability)
    {
        if (probability >= 0.5f)
        {
            if (_start < 0) _start = _processed;
            if (probability >= 0.9f) _confidentFrames++;
            _silence = -1;
            SilenceMs = 0;
        }
        else if (probability < 0.35f || _silence >= 0)
        {
            SilenceMs += (_length - _processed) / BytesPerMs;
            if (_start >= 0)
            {
                if (_silence < 0) _silence = _processed;
                if (_length - _silence >= settings.PauseThresholdMs * BytesPerMs)
                    EndPhrase(_silence);
            }
        }
        _processed = _length;

        // На длинной записи завершаем блок в паузе, не дожидаясь Stop.
        if (_count > 0 && _start < 0 && _length >= Math.Min(20000 * BytesPerMs, _limit))
        {
            int cut = _last;
            Commit();
            DiscardPrefix(cut);
        }
        // После среза по паузе остаток не обязательно кратен 512 отсчётам.
        if (_length + Frame <= _limit) return;

        if (_count > 0)
        {
            // Пока говорили, достигнут лимит. Отрезаем по предыдущей паузе, не внутри слова.
            int cut = _last;
            Commit();
            DiscardPrefix(cut);
        }
        else if (_start >= _pre + Frame)
        {
            DiscardPrefix(_start - _pre);
        }
        else if (_start >= 0)
        {
            // Непрерывная речь без пауз: продолжение не должно потерять начало следующего слова.
            EndPhrase(_length);
            Commit();
            DiscardPrefix(_length);
            _continuation = true;
        }
        else DiscardPrefix(_length - Math.Min(_limit / 2, _pre));
    }

    private void EndPhrase(int end)
    {
        // Короткое слово может занимать меньше 250 мс; не отбрасываем его по длине речи без полей.
        if (_start >= 0 && (end - _start >= 250 * BytesPerMs || _confidentFrames >= 5 || _continuation))
        {
            int from = Math.Max(_last, _start - _pre);
            _last = Math.Min(_length, end + _post);
            if (_count++ == 0) _first = from;
            draft(Slice(from, _last));
        }
        _confidentFrames = 0;
        _continuation = false;
        _start = _silence = -1;
    }

    private void Commit()
    {
        // Для единственной фразы черновик уже распознан на том же самом звуке.
        if (_count > 1) block(_count, Slice(_first, _last));
        _first = _last = _count = 0;
    }

    private AudioData Slice(int from, int to) => new()
    {
        RawData = _pcm[from..to],
        Duration = TimeSpan.FromSeconds((to - from) / 32000d)
    };

    private void DiscardPrefix(int bytes)
    {
        _pcm.AsSpan(bytes, _length - bytes).CopyTo(_pcm);
        _length -= bytes;
        _processed = _length;
        if (_start >= 0) _start = Math.Max(0, _start - bytes);
        if (_silence >= 0) _silence = Math.Max(0, _silence - bytes);
    }
}
