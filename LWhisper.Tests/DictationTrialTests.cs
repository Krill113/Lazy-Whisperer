using System.Text.Json;
using LWhisper.Core.Models;
using LWhisper.UI.WPF.Services;
using Xunit;

namespace LWhisper.Tests;

public class DictationTrialTests
{
    [Fact]
    public void FractionalDelaySurvivesSettingsRoundTrip()
    {
        var settings = JsonSerializer.Deserialize<AppSettings>("""{"AutoInsertDelaySeconds":0.5}""")!;
        Assert.Equal(0.5, SettingsManager.Clone(settings).AutoInsertDelaySeconds);
    }

    [Fact]
    public void EmbeddedSileroAcceptsMicrophoneFramesAndDoesNotInventSpeechOnSilence()
    {
        using var vad = new SileroVad();
        var first = vad.Score(new short[512]);
        vad.Reset();
        Assert.Equal(first, vad.Score(new short[512]));
        Assert.InRange(first, 0f, 0.49f);
        var audio = new List<AudioData>();
        var stream = new SileroStream(new StreamingSettings(), vad.Score, audio.Add, (_, block) => audio.Add(block));
        for (int i = 0; i < 120; i++) stream.Feed(new byte[960]);
        stream.Feed(new byte[122]);
        stream.Finish();
        Assert.Empty(audio);
    }

    [Fact]
    public void FullBlockRetainsMiddlePauseAndTrimsOnlyOuterSilence()
    {
        var settings = new StreamingSettings { PauseThresholdMs = 600, PreRollBufferMs = 400 };
        var drafts = new List<AudioData>();
        var blocks = new List<(int Count, AudioData Audio)>();
        var stream = new SileroStream(settings, frame => frame[0] > 0 ? 1 : 0, drafts.Add,
            (count, audio) => blocks.Add((count, audio)));
        var pcm = new byte[150 * 1024];
        Array.Fill(pcm, (byte)1, 32 * 1024, 16 * 1024);
        Array.Fill(pcm, (byte)2, 88 * 1024, 16 * 1024);
        foreach (var chunk in pcm.Chunk(960)) stream.Feed(chunk);
        Assert.Equal(2, drafts.Count);
        stream.Finish();
        var block = Assert.Single(blocks);
        Assert.Equal(2, block.Count);
        Assert.Equal(pcm[(32 * 1024 - 430 * 32)..(104 * 1024 + 230 * 32)], block.Audio.RawData);
        Assert.Equal(block.Audio.RawData.Length, block.Audio.Duration.TotalSeconds * 32000, 3);
    }

    [Fact]
    public void LongDictationCommitsAtPauseBeforeStopWithoutLosingNextPhrase()
    {
        var drafts = new List<AudioData>();
        var blocks = new List<AudioData>();
        var stream = new SileroStream(new StreamingSettings(), frame => frame[0] > 0 ? 1 : 0,
            drafts.Add, (_, audio) => blocks.Add(audio));
        var pcm = new byte[870 * 1024];
        Array.Fill(pcm, (byte)1, 0, 250 * 1024);
        Array.Fill(pcm, (byte)2, 300 * 1024, 250 * 1024);
        Array.Fill(pcm, (byte)3, 600 * 1024, 270 * 1024);
        stream.Feed(pcm);
        var first = Assert.Single(blocks);
        Assert.Equal(pcm[..(550 * 1024 + 230 * 32)], first.RawData);
        stream.Finish();
        Assert.Equal(3, drafts.Count);
        Assert.Single(blocks);
        Assert.Equal(270 * 1024, drafts[2].RawData.Count(x => x == 3));
    }

    [Fact]
    public void ContinuousSpeechSurvivesHardLimitAndPartialFinalFrame()
    {
        var drafts = new List<AudioData>();
        var stream = new SileroStream(new StreamingSettings(), _ => 1, drafts.Add, (_, _) => Assert.Fail());
        var pcm = new byte[781 * 1024 + 126];
        new Random(7).NextBytes(pcm);
        stream.Feed(pcm);
        stream.Finish();
        Assert.Equal(2, drafts.Count);
        Assert.Equal(pcm, drafts.SelectMany(x => x.RawData));
        Assert.All(drafts, d => Assert.True(d.Duration.TotalSeconds <= 25));
    }

    [Fact]
    public void LongSpeechAfterInitialSilenceNeverOverrunsOrDropsSamples()
    {
        var drafts = new List<AudioData>();
        var stream = new SileroStream(new StreamingSettings { PreRollBufferMs = 400 },
            frame => frame[0] == 0 ? 0 : 1, drafts.Add, (_, _) => Assert.Fail());
        var pcm = new byte[1000 * 1024];
        Array.Fill(pcm, (byte)1, 80 * 1024, 920 * 1024);
        stream.Feed(pcm);
        stream.Finish();
        Assert.Equal(920 * 1024, drafts.Sum(x => x.RawData.Count(b => b == 1)));
        Assert.All(drafts, d => Assert.True(d.Duration.TotalSeconds <= 25));
    }

    [Fact]
    public void ShortConfidentWordSurvivesButASingleSpikeDoesNot()
    {
        var drafts = new List<AudioData>();
        var stream = new SileroStream(new StreamingSettings(), frame => frame[0] > 0 ? 1 : 0,
            drafts.Add, (_, _) => Assert.Fail());
        var pcm = new byte[100 * 1024];
        Array.Fill(pcm, (byte)1, 10 * 1024, 1024);
        Array.Fill(pcm, (byte)2, 60 * 1024, 5 * 1024);
        stream.Feed(pcm);
        stream.Finish();
        Assert.Equal(5 * 1024, Assert.Single(drafts).RawData.Count(x => x == 2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyOrFailedBlockDoesNotEraseDraft(bool throws)
    {
        using var pass = new JointFinal((_, _) => throws ? throw new InvalidOperationException() : Task.FromResult(""));
        pass.Add(1, 2, new AudioData());
        var texts = new Dictionary<int, string> { [1] = "Один", [2] = "два" };
        await pass.ApplyAsync(texts);
        Assert.Equal("Один два", string.Join(" ", texts.Values));
    }

    [Theory]
    [InlineData("0,5", 0.5)]
    [InlineData("0.5", 0.5)]
    [InlineData("1", 1)]
    [InlineData("0", 0)]
    public void DelayAcceptsBothDecimalSeparators(string input, double seconds)
    {
        Assert.True(UI.WPF.Views.SettingsWindow.TryParseDelay(input, out var actual));
        Assert.Equal(seconds, actual);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1,2.3")]
    [InlineData("NaN")]
    [InlineData("-1")]
    public void InvalidDelayIsRejected(string input) =>
        Assert.False(UI.WPF.Views.SettingsWindow.TryParseDelay(input, out _));

    [Fact]
    public async Task FullResultReplacesDraftWordsAndRemovesSpuriousTail()
    {
        using var pass = new JointFinal((_, _) => Task.FromResult("Проверь диаметр трубы."));
        pass.Add(1, 2, new AudioData { RawData = new byte[64000], Duration = TimeSpan.FromSeconds(2) });
        var texts = new Dictionary<int, string> { [1] = "Проверить диаметр трубы.", [2] = "Лишний текст." };
        await pass.ApplyAsync(texts);
        Assert.Equal("Проверь диаметр трубы.", string.Join(" ", texts.Values));
    }

    [Fact]
    public async Task UnresponsiveDecoderCannotHoldTheFinalText()
    {
        var stuck = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var pass = new JointFinal((_, _) => stuck.Task);
        pass.Add(1, 2, new AudioData { RawData = new byte[64000], Duration = TimeSpan.FromSeconds(2) });
        var texts = new Dictionary<int, string> { [1] = "Не.", [2] = "Меняй." };
        try { await pass.ApplyAsync(texts).WaitAsync(TimeSpan.FromSeconds(2)); }
        finally { stuck.SetResult("Не меняй."); }
        Assert.Equal("Не. Меняй.", string.Join(" ", texts.Values));
    }
}
