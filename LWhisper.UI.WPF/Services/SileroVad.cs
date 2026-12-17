using System.IO;
using Microsoft.ML.OnnxRuntime;

namespace LWhisper.UI.WPF.Services;

/// <summary>Silero v6.2: 512 новых отсчётов PCM16, 64 отсчёта контекста и состояние LSTM.</summary>
internal sealed class SileroVad : IDisposable
{
    private readonly InferenceSession _session;
    private readonly float[] _input = new float[64 + 512];
    private readonly float[] _state = new float[2 * 128];
    private readonly OrtValue[] _values;
    private readonly RunOptions _runOptions = new();
    private static readonly string[] Inputs = ["input", "state", "sr"];
    private static readonly string[] Outputs = ["output", "stateN"];

    internal SileroVad()
    {
        using var stream = typeof(SileroVad).Assembly.GetManifestResourceStream("silero_vad.onnx")
            ?? throw new InvalidDataException("Нет встроенной модели Silero");
        var model = new byte[stream.Length];
        stream.ReadExactly(model);
        using var options = new SessionOptions { InterOpNumThreads = 1, IntraOpNumThreads = 1 };
        _session = new InferenceSession(model, options);
        _values = [OrtValue.CreateTensorValueFromMemory(_input, [1, _input.Length]),
                   OrtValue.CreateTensorValueFromMemory(_state, [2, 1, 128]),
                   OrtValue.CreateTensorValueFromMemory(new long[] { 16000 }, Array.Empty<long>())];
    }

    internal void Reset()
    {
        Array.Clear(_input);
        Array.Clear(_state);
    }

    internal float Score(ReadOnlySpan<short> frame)
    {
        for (int i = 0; i < frame.Length; i++) _input[64 + i] = frame[i] / 32768f;
        _input.AsSpan(64 + frame.Length).Clear();
        using var output = _session.Run(_runOptions, Inputs, _values, Outputs);
        output[1].GetTensorDataAsSpan<float>().CopyTo(_state);
        _input.AsSpan(512, 64).CopyTo(_input);
        return output[0].GetTensorDataAsSpan<float>()[0];
    }

    public void Dispose()
    {
        foreach (var value in _values) value.Dispose();
        _runOptions.Dispose();
        _session.Dispose();
    }
}
