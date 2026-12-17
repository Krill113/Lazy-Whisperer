using System.Text.Json;
using LWhisper.Core.Models;
using Xunit;

namespace LWhisper.Tests
{
    /// <summary>Дефолты новой установки и сохранение пользовательских параметров при чтении JSON.</summary>
    public class StreamingDefaultsTests
    {
        [Theory]
        [InlineData("{}")]
        [InlineData("{\"Streaming\":{\"Enabled\":true}}")]
        public void NewOrMissingSettings_UseReferenceProfile(string json)
        {
            var settings = JsonSerializer.Deserialize<AppSettings>(json)!;
            Assert.Equal(RecordingMode.Hotkey, settings.RecordingMode);
            Assert.Equal("Ctrl+Shift+Space", settings.HotkeyBinding);
            Assert.Equal("ru", settings.RecognitionLanguage);
            Assert.Equal("large-v3-turbo-q5_0", settings.WhisperModelSize);
            Assert.Equal(LWhisper.UI.WPF.Services.ModelCatalog.DefaultModelId, settings.WhisperModelSize);
            Assert.True(LWhisper.UI.WPF.Services.ModelCatalog.IsValidModelId(settings.WhisperModelSize));
            Assert.True(settings.UseGpu);
            Assert.True(settings.AutoInsertEnabled);
            Assert.Equal(0.5, settings.AutoInsertDelaySeconds);
            Assert.False(settings.AutoUpdateCheckEnabled);
            Assert.Null(settings.SaveLocalDictations);
            Assert.Null(settings.LocalDictationsDirectory);
            Assert.True(settings.Streaming.Enabled);
            Assert.True(settings.Streaming.JointFinalEnabled);
            Assert.False(settings.Streaming.UseBeamSearch);
            Assert.Equal(600, settings.Streaming.PauseThresholdMs);
            Assert.Equal(400, settings.Streaming.PreRollBufferMs);
            Assert.Equal(25000, settings.Streaming.MaxSegmentDurationMs);
            Assert.Equal(1, settings.Streaming.VadAggressiveness);
        }

        [Fact]
        public void ExistingProfile_PreservesExplicitChoices()
        {
            const string json = """
                {"RecordingMode":0,"AutoInsertDelaySeconds":2,"RecognitionLanguage":"auto",
                 "WhisperModelSize":"small","AutoUpdateCheckEnabled":true,
                 "Streaming":{"Enabled":false,"JointFinalEnabled":false,"PreRollBufferMs":500,"PauseThresholdMs":800}}
                """;
            var settings = JsonSerializer.Deserialize<AppSettings>(json)!;
            Assert.Equal(RecordingMode.Toggle, settings.RecordingMode);
            Assert.Equal(2, settings.AutoInsertDelaySeconds);
            Assert.Equal("auto", settings.RecognitionLanguage);
            Assert.Equal("small", settings.WhisperModelSize);
            Assert.True(settings.AutoUpdateCheckEnabled);
            Assert.False(settings.Streaming.Enabled);
            Assert.False(settings.Streaming.JointFinalEnabled);
            Assert.Equal(500, settings.Streaming.PreRollBufferMs);
            Assert.Equal(800, settings.Streaming.PauseThresholdMs);
        }

        /// <summary>Обновление не переписывает явно сохранённые параметры пользователя.</summary>
        [Theory]
        [InlineData(15000, 1500)]
        [InlineData(12000, 2200)]
        public void SavedSegmentationSettings_ArePreserved(int maximum, int pause)
        {
            var original = new AppSettings();
            original.Streaming.MaxSegmentDurationMs = maximum;
            original.Streaming.PauseThresholdMs = pause;
            original.Streaming.Enabled = true;

            var restored = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(original))!;

            Assert.Equal(maximum, restored.Streaming.MaxSegmentDurationMs);
            Assert.Equal(pause, restored.Streaming.PauseThresholdMs);
            Assert.True(restored.Streaming.Enabled);
        }
    }
}
