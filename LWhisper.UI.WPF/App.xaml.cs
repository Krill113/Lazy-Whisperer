using System.IO;
using System.Windows;
using System.Windows.Interop;
using LWhisper.UI.WPF.Views;
using LWhisper.UI.WPF.Services;
using LWhisper.Core.Interfaces;
using LWhisper.Core.Models;
using LWhisper.SpeechEngine.Diagnostics;
using Serilog;

namespace LWhisper.UI.WPF
{
    /// <summary>
    /// Логика приложения
    /// </summary>
    public partial class App : Application
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        private FloatingMicrophoneWidget? _widget;
        private PreviewWindow? _previewWindow;
        private SettingsWindow? _settingsWindow;
        private ISpeechRecognizer? _speechRecognizer;
        private ITextInjector? _textInjector;
        private IAudioRecorder? _audioRecorder;
        private IHotkeyManager? _hotkeyManager;
        private TrayIconManager? _trayManager;
        private SettingsManager? _settingsManager;
        private AppSettings _settings;
        private bool _isRecording;
        private readonly ReplacementDictionaryStore _dictionaryStore = new(System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LWhisper", "replacement-dictionary.json"));
        private LWhisper.Core.Text.ReplacementDictionary _dictionary = new(Array.Empty<ReplacementRule>());
        private RecognizedTextPublication? _publication;
        private readonly LocalDictationReview _dictationReview = new();
        private readonly CancellationTokenSource _reviewLifetime = new();
        private bool CanReviewDictation => _settings.DictationReviewEnabled
            && _speechRecognizer is LWhisper.SpeechEngine.WhisperSpeechRecognizer { IsUsingGpu: true }
            && _settings.UseGpu && !_effectiveForceCpu && string.Equals(_settings.RecognitionLanguage, "ru", StringComparison.OrdinalIgnoreCase)
            && _dictationReview.IsAvailable;
        private void OnDictionarySaved(DictionarySnapshot snapshot) => _dictionary = new(snapshot.Rules);

        private string _lastRecognizedText = string.Empty; // Для кнопки показа текста
        private Mutex? _singleInstanceMutex;
        private UpdateService? _updateService;
        private UpdateInfo? _availableUpdate;
        // Где фактически работает Whisper — показывается в окне настроек рядом с чекбоксом GPU
        private string _engineDeviceStatus = "не определено";
        // Процесс загрузил только CPU-рантайм Whisper: нативная библиотека грузится один раз на процесс,
        // поэтому включённая в настройках видеокарта заработает только после перезапуска
        private bool _cpuOnlyRuntimePinned;
        private string? _lastGpuDeviceName;
        private bool _lastGpuIsIntegrated;
        // Защита от сбоев драйвера GPU; создаётся в OnStartup после проверки единственного экземпляра
        private GpuSafetyGuard? _gpuGuard;
        // GPU выключен в этом запуске (пользователем, защитой или после неудачной инициализации)
        private bool _effectiveForceCpu;
        // Защита выключила GPU до создания трея — уведомление показывается, когда трей появится
        private bool _gpuDisabledNoticePending;

        // Компоненты потокового режима
        private IVoiceActivityDetector? _vad;
        private SegmentRecognitionManager? _recognitionManager;
        private bool _useStreamingMode = false;

        public App()
        {
            // Updater-режим перехватывается раньше, в Program.Main — сюда попадает только обычный запуск
            _settings = new AppSettings();
            InitializeLogging();
        }

        private void InitializeLogging()
        {
            var logPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "LWhisper", "logs", "log-.txt"
            );

            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Debug()
                .WriteTo.Console()
                .WriteTo.File(logPath,
                    rollingInterval: RollingInterval.Day,
                    fileSizeLimitBytes: 10_000_000,
                    retainedFileCountLimit: 7)
                .CreateLogger();

            Log.Information("LWhisper запущен");
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            // Recovery обновления ДО single-instance проверки: handshake-маркер должен записаться,
            // даже если параллельно живёт другая копия приложения (иначе апдейтер откатит
            // исправное обновление по таймауту)
            UpdateApplier.RunStartupRecovery(UpdateService.CurrentVersion.ToString());

            // Single-instance (F8): второй экземпляр молча выходит.
            // Local\ (не Global\) — на многопользовательских VDI-хостах не блокируем других пользователей
            _singleInstanceMutex = new Mutex(initiallyOwned: true, @"Local\LWhisper-SingleInstance", out var isFirstInstance);
            if (!isFirstInstance)
            {
                Log.Warning("LWhisper уже запущен — второй экземпляр завершается");
                MessageBox.Show("LWhisper уже запущен. Ищите виджет микрофона или иконку в трее.",
                    "LWhisper", MessageBoxButton.OK, MessageBoxImage.Information);
                _singleInstanceMutex.Dispose();
                _singleInstanceMutex = null;
                Shutdown();
                return;
            }

            // Разбор итога прошлого запуска — строго после мьютекса: второй экземпляр иначе засчитал бы
            // сбой и снял маркер живого первого
            _gpuGuard = new GpuSafetyGuard(AppPaths.GpuSafetyFolder);
            _gpuDisabledNoticePending = _gpuGuard.EvaluateStartup();

            try
            {
                _settingsManager = new SettingsManager();
                _settings = _settingsManager.Load();

                // Инициализация речевого движка - Whisper если модель есть, иначе Mock
                InitializeSpeechRecognizer();

                _textInjector = new WindowsTextInjector();
                
                // Инициализация аудио рекордера (потоковый или обычный режим)
                InitializeAudioRecorder();
                
                _hotkeyManager = new WindowsHotkeyManager();

                // Применить настройки аудио устройства
                if (!string.IsNullOrEmpty(_settings.SelectedAudioDevice))
                {
                    _audioRecorder?.SetDevice(_settings.SelectedAudioDevice);
                }

                _trayManager = new TrayIconManager();
                _trayManager.Initialize();
                _trayManager.ShowMicrophoneRequested += OnShowMicrophoneRequested;
                _trayManager.SettingsRequested += OnSettingsRequested;
                _trayManager.ExitRequested += OnExitRequested;
                if (_gpuDisabledNoticePending)
                {
                    _trayManager.ShowGpuDisabledNotification();
                    _gpuDisabledNoticePending = false;
                }

                // Позиция виджета - правый нижний угол по умолчанию
                double defaultX = SystemParameters.PrimaryScreenWidth - 150;
                double defaultY = SystemParameters.PrimaryScreenHeight - 150;

                _widget = new FloatingMicrophoneWidget
                {
                    Left = _settings.WidgetPositionX >= 0 ? _settings.WidgetPositionX : defaultX,
                    Top = _settings.WidgetPositionY >= 0 ? _settings.WidgetPositionY : defaultY
                };

                OnDictionarySaved(_dictionaryStore.Load());
                _widget.RecordingStarted += OnRecordingStarted;
                _widget.RecordingStopped += OnRecordingStopped;
                _widget.PositionChanged += OnWidgetPositionChanged;
                _widget.ShowTextRequested += OnShowTextRequested;
                _widget.RememberTargetWindow += OnRememberTargetWindow;
                _widget.MinimizeRequested += OnMinimizeRequested;
                _widget.CloseRequested += OnCloseRequested;
                _widget.Show();

                var hwnd = new WindowInteropHelper(_widget).Handle;
                
                // Передать окно виджета в TextInjector, чтобы не запоминать его как целевое
                if (_textInjector is WindowsTextInjector winInjector)
                {
                    winInjector.SetOwnWindow(hwnd);
                }
                
                if (_hotkeyManager is WindowsHotkeyManager whm)
                {
                    whm.SetWindowHandle(hwnd);
                }

                if (_settings.RecordingMode == RecordingMode.Hotkey)
                {
                    _hotkeyManager.RegisterHotkey(_settings.HotkeyBinding ?? "Ctrl+Shift+Space", ToggleRecording);
                }

                _updateService = new UpdateService();
                StartBackgroundUpdateCheck();

                Log.Information("Приложение инициализировано");
                Log.Information("[Review] Перепроверка русской диктовки доступна: {Available}", CanReviewDictation);
            }
            catch (Exception ex)
            {
                Log.Fatal(ex, "Ошибка при запуске приложения");
                MessageBox.Show($"Ошибка запуска: {ex.Message}", "LWhisper", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown();
            }
        }

        /// <summary>
        /// Фоновая проверка обновлений при старте (D4): включена по умолчанию,
        /// отключается галочкой в Настройках. Dev-сборки (0.0.0) не проверяют.
        /// При новой версии — баллон из трея (клик открывает Настройки).
        /// </summary>
        private void StartBackgroundUpdateCheck()
        {
            if (!_settings.AutoUpdateCheckEnabled)
            {
                Log.Debug("Авто-проверка обновлений отключена в настройках");
                return;
            }
            if (UpdateService.IsDevBuild)
            {
                Log.Debug("Dev-сборка (0.0.0) — авто-проверка обновлений пропущена");
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    var update = await _updateService!.CheckAsync();
                    if (update == null) return;

                    _availableUpdate = update;
                    await Dispatcher.InvokeAsync(() =>
                    {
                        _trayManager?.ShowUpdateNotification(update.Version.ToString());
                    });
                }
                catch (UpdateCheckException ex)
                {
                    // Сеть/rate-limit — не беспокоим пользователя, просто лог
                    Log.Warning("Авто-проверка обновлений не удалась: {Message} (rate-limited: {RateLimited})",
                        ex.Message, ex.RateLimited);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Неожиданная ошибка авто-проверки обновлений");
                }
            });
        }

        /// <summary>
        /// C2 (CP6): единственная точка расчёта эффективного параллелизма распознавания.
        /// W1: adaptive parallelism — на CPU клиппим до 2, на GPU респектим юзерское значение.
        /// «На CPU» = подсказка прошлого запуска (GpuFailed) ИЛИ GPU выключен сейчас (forceCpu).
        /// При выключенном streaming в полёте всегда один сегмент → параллелизм 1.
        /// Читает только настройки (не поле _useStreamingMode): вызывается в том числе из
        /// InitializeSpeechRecognizer(), который отрабатывает РАНЬШЕ InitializeAudioRecorder().
        /// </summary>
        private static int ComputeEffectiveParallelism(AppSettings settings, bool forceCpu)
        {
            var streaming = settings.Streaming;
            return GpuPolicy.EffectiveParallelism(streaming?.Enabled == true,
                streaming?.MaxParallelRecognitions ?? 1, settings.GpuFailed, forceCpu);
        }

        /// <summary>
        /// Сохранить доказанный итог определения бэкенда как подсказку для параллелизма и обновить
        /// статус для окна настроек. Unknown флаг не трогает: провал сохраняется только доказанным.
        /// Вызывается ДО InitializeAudioRecorder(), поэтому менеджер сегментов сразу получает
        /// параллелизм по факту этого запуска.
        /// </summary>
        private void UpdateGpuHint(LWhisper.SpeechEngine.Diagnostics.GpuDetectionResult? detection, bool gpuAttempted, string? gpuInitError)
        {
            if (detection == null) return;

            // ggml-vulkan перечисляет устройства один раз на процесс — при переинициализации имени в логе нет
            if (detection.DeviceName != null) _lastGpuDeviceName = detection.DeviceName;
            var deviceName = detection.DeviceName ?? _lastGpuDeviceName ?? detection.ModelBackend;
            if (detection.IsIntegrated == true) _lastGpuIsIntegrated = true;
            else if (detection.IsIntegrated == false) _lastGpuIsIntegrated = false;

            var onCpu = detection.Usage == LWhisper.SpeechEngine.Diagnostics.GpuUsage.Cpu;
            _engineDeviceStatus = detection.Usage switch
            {
                LWhisper.SpeechEngine.Diagnostics.GpuUsage.Gpu when _lastGpuIsIntegrated =>
                    $"встроенная видеокарта — {deviceName} (если медленнее процессора, выключите)",
                LWhisper.SpeechEngine.Diagnostics.GpuUsage.Gpu => $"видеокарта — {deviceName}",
                // Выбор пользователя важнее решения защиты: его он и должен увидеть
                _ when onCpu && !_settings.UseGpu => "процессор (видеокарта выключена вами)",
                _ when onCpu && _gpuGuard?.IsDisabled == true =>
                    "процессор (видеокарта выключена после повторных сбоев драйвера — включите, если драйвер обновлён)",
                _ when onCpu && gpuInitError != null => $"процессор (видеокарта не справилась: {gpuInitError})",
                _ when onCpu && _cpuOnlyRuntimePinned => "процессор (видеокарта включится после перезапуска приложения)",
                _ when onCpu => "процессор (подходящая видеокарта не найдена)",
                _ => "не определено"
            };

            // Подсказка лежит в перемещаемом settings.json — пишется только доказанный результат пробы GPU
            if (!GpuPolicy.ShouldUpdateGpuFailedHint(gpuAttempted, detection.Usage)) return;

            if (_settings.GpuFailed != onCpu)
            {
                _settings.GpuFailed = onCpu;
                _settingsManager?.Save(_settings);
                Log.Information("Подсказка GpuFailed обновлена по факту: {GpuFailed}", onCpu);
            }
        }

        /// <summary>
        /// Создать и синхронно инициализировать распознаватель. При работе с GPU инициализация идёт
        /// внутри опасного окна защиты, а вычисления до первого успеха — под GpuComputeTracker.
        /// Управляемое исключение — не сбой драйвера: окно закрывается, исключение уходит наверх.
        /// </summary>
        private LWhisper.SpeechEngine.WhisperSpeechRecognizer CreateWhisperRecognizer(
            string modelPath, string? vocabularyPrompt, int effectiveParallelism, bool forceCpu)
        {
            // Нативная библиотека грузится один раз на процесс: если её впервые грузит CPU-only
            // инициализация, видеокарта в этом процессе уже недоступна
            var runtimeLoadedBefore = Whisper.net.LibraryLoader.RuntimeOptions.LoadedLibrary != null;

            var recognizer = new LWhisper.SpeechEngine.WhisperSpeechRecognizer(modelPath, _settings.RecognitionLanguage,
                forceCpu, _settings.Streaming, vocabularyPrompt, effectiveParallelism);

            try
            {
                using (forceCpu ? null : _gpuGuard?.OpenWindow())
                {
                    // ВАЖНО: Инициализировать асинхронно
                    Task.Run(async () =>
                    {
                        await recognizer.InitializeAsync();
                        Log.Information("WhisperSpeechRecognizer инициализирован и готов к работе");
                    }).Wait(); // Ждем завершения инициализации
                }
            }
            catch
            {
                recognizer.Dispose();
                throw;
            }

            if (forceCpu && !runtimeLoadedBefore) _cpuOnlyRuntimePinned = true;

            var afterInit = GpuPolicy.AfterInit(forceCpu,
                recognizer.GpuDetection?.Usage ?? LWhisper.SpeechEngine.Diagnostics.GpuUsage.Unknown);
            if (_gpuGuard != null && afterInit != GpuPolicy.AfterInitAction.None)
            {
                if (afterInit == GpuPolicy.AfterInitAction.ResetCrashCount)
                {
                    _gpuGuard.ResetCount();
                }
                else
                {
                    var guard = _gpuGuard;
                    recognizer.GpuTracker = new LWhisper.SpeechEngine.Diagnostics.GpuComputeTracker(
                        guard.OpenWindow,
                        () =>
                        {
                            guard.ResetCount();
                            Log.Debug("Первое распознавание на GPU прошло — счётчик сбоев обнулён");
                        });
                }
            }

            return recognizer;
        }

        /// <summary>
        /// Принять настройки из окна. Поля, которые живут вне окна и могли измениться, пока оно было
        /// открыто (позиция виджета, подсказка GPU), берутся из текущих, а не из снимка на момент открытия.
        /// Чекбокс GPU сохраняется только изменением (см. GpuSettingsResolver). Вызывается ДО ApplySettings.
        /// </summary>
        private void AcceptSettings(SettingsWindow window)
        {
            var fromWindow = window.Settings;
            fromWindow.WidgetPositionX = _settings.WidgetPositionX;
            fromWindow.WidgetPositionY = _settings.WidgetPositionY;
            fromWindow.GpuFailed = _settings.GpuFailed;

            var (useGpu, clearGuard) = GpuSettingsResolver.Resolve(_settings.UseGpu, window.GpuCheckboxShown, window.GpuCheckboxNow);
            fromWindow.UseGpu = useGpu;
            if (clearGuard && _gpuGuard?.IsDisabled == true)
            {
                _gpuGuard.ResetCount();
                Log.Information("Видеокарта включена пользователем после выключения защитой — счётчик сбоев обнулён");
            }

            _settings = fromWindow;
        }

        private static string UnwrapMessage(Exception ex) =>
            ((ex as AggregateException)?.InnerException ?? ex).Message;

        /// <summary>
        /// Инициализировать речевой движок (Whisper или Mock)
        /// </summary>
        private void InitializeSpeechRecognizer()
        {
            _engineDeviceStatus = "не определено";

            var model = ModelCatalog.GetById(_settings.WhisperModelSize);
            var modelPath = model != null
                ? ModelCatalog.GetModelPath(model)
                : Path.Combine(Services.AppPaths.ModelsFolder, $"ggml-{_settings.WhisperModelSize}.bin");

            if (File.Exists(modelPath))
            {
                try
                {
                    // D5: загрузить опциональный словарь часто-перевираемых слов из %APPDATA%\LWhisper\vocabulary.txt
                    string? vocabularyPrompt = null;
                    try
                    {
                        var appDataPath = Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                            "LWhisper");
                        var vocabularyFilePath = Path.Combine(appDataPath, "vocabulary.txt");
                        if (File.Exists(vocabularyFilePath))
                        {
                            var lines = File.ReadAllLines(vocabularyFilePath, System.Text.Encoding.UTF8)
                                .Where(l => !string.IsNullOrWhiteSpace(l) && !l.TrimStart().StartsWith("#"))
                                .Select(l => l.Trim())
                                .ToArray();
                            if (lines.Length > 0)
                            {
                                vocabularyPrompt = string.Join(", ", lines);
                                Log.Information("Загружен vocabulary.txt: {Count} слов", lines.Length);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(ex, "Не удалось прочитать vocabulary.txt — продолжаем без prompt");
                    }

                    // GPU выключен выбором пользователя или защитой от сбоев драйвера (решение защиты —
                    // только локально на машине, в перемещаемый settings.json не пишется)
                    var forceCpu = GpuPolicy.ResolveForceCpu(_settings.UseGpu, _gpuGuard?.IsDisabled == true);
                    _effectiveForceCpu = forceCpu;

                    // C2 (CP6): распознаватель получает тот же бюджет параллелизма, что и streaming-путь.
                    // Дыра закрыта явно: общий _processor (цель fallback) при включённом streaming
                    // считает потоки по streaming-бюджету, а не по traditional.
                    // Бюджет считается по подсказке GpuFailed до инициализации; если этот запуск её
                    // опроверг, менеджер сегментов получит уже исправленный параллелизм, а потоки
                    // распознавателя (важны только в режиме divided) — со следующей инициализации.
                    var effectiveParallelism = ComputeEffectiveParallelism(_settings, forceCpu);

                    string? gpuInitError = null;
                    LWhisper.SpeechEngine.WhisperSpeechRecognizer whisperRecognizer;
                    try
                    {
                        whisperRecognizer = CreateWhisperRecognizer(modelPath, vocabularyPrompt, effectiveParallelism, forceCpu);
                    }
                    catch (Exception ex) when (!forceCpu)
                    {
                        // Инициализация на GPU бросила (например, модель не влезла в видеопамять) —
                        // тот же движок на процессоре лучше заглушки
                        gpuInitError = UnwrapMessage(ex);
                        Log.Warning(ex, "Инициализация Whisper на GPU не удалась — повтор на процессоре");
                        _effectiveForceCpu = true;
                        whisperRecognizer = CreateWhisperRecognizer(modelPath, vocabularyPrompt,
                            ComputeEffectiveParallelism(_settings, forceCpu: true), forceCpu: true);
                    }

                    UpdateGpuHint(whisperRecognizer.GpuDetection, gpuAttempted: !forceCpu, gpuInitError);

                    _speechRecognizer = whisperRecognizer;
                    Log.Information("Инициализирован WhisperSpeechRecognizer с моделью: {Model} ({Path})", _settings.WhisperModelSize, modelPath);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Ошибка инициализации Whisper, используется Mock");
                    _speechRecognizer = new MockSpeechRecognizer();
                    _engineDeviceStatus = "тестовая заглушка (модель не загрузилась)";
                    // Файл модели на месте — совет «скачайте» здесь неверен
                    MessageBox.Show($"Не удалось загрузить модель Whisper: {UnwrapMessage(ex)}\n\nИспользуется тестовая заглушка. " +
                        "Проверьте файл модели или выберите другую модель в Настройках.",
                        "LWhisper", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            else
            {
                Log.Warning("Модель Whisper не найдена: {Path}. Используется Mock.", modelPath);
                _speechRecognizer = new MockSpeechRecognizer();
                _engineDeviceStatus = "тестовая заглушка (модель не найдена)";

                // При первом запуске показать окно настроек с инструкцией
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    var result = MessageBox.Show(
                        $"Модель Whisper не найдена.\n\n" +
                        $"Для работы распознавания речи необходимо скачать модель.\n" +
                        $"Текущая модель: {(model?.DisplayName ?? _settings.WhisperModelSize)}\n\n" +
                        $"Открыть окно настроек для скачивания?",
                        "LWhisper - Требуется настройка",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Information);

                    if (result == MessageBoxResult.Yes)
                    {
                        OnSettingsRequested();
                    }
                }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
        }

        /// <summary>
        /// Инициализировать аудио рекордер (потоковый или обычный режим)
        /// </summary>
        private void InitializeAudioRecorder()
        {
            // Проверить, включен ли потоковый режим в настройках
            _useStreamingMode = _settings.Streaming?.Enabled ?? false;
            
            if (_useStreamingMode && _speechRecognizer != null)
            {
                try
                {
                    // Убедиться, что настройки потокового режима не null
                    if (_settings.Streaming == null)
                    {
                        _settings.Streaming = new StreamingSettings();
                    }
                    
                    // Агрессивность VAD из настроек пользователя (0-3)
                    int vadAggressiveness = _settings.Streaming.VadAggressiveness;
                    
                    // Создать VAD
                    _vad = new WebRtcVoiceActivityDetector(aggressiveness: vadAggressiveness);
                    
                    Log.Information("Используется распознаватель: {Recognizer}, агрессивность VAD: {Aggressiveness}",
                        _speechRecognizer.GetType().Name, vadAggressiveness);
                    
                    // Создать потоковый рекордер с VAD
                    var streamingRecorder = new StreamingAudioRecorder(_vad, _settings.Streaming);
                    
                    // Создать менеджер распознавания сегментов
                    // C2 (CP6): формула живёт в ComputeEffectiveParallelism — тот же бюджет уже
                    // получил распознаватель в InitializeSpeechRecognizer(). Дублировать запрещено.
                    int parallelism = ComputeEffectiveParallelism(_settings, _effectiveForceCpu);
                    _recognitionManager = new SegmentRecognitionManager(
                        _speechRecognizer,
                        parallelism,
                        _settings.Streaming
                    );
                    Log.Information("Параллелизм распознавания: {Parallel} (GpuFailed={GpuFailed})", parallelism, _settings.GpuFailed);
                    
                    // Подписаться на события промежуточных сегментов
                    streamingRecorder.SegmentReady += async (audioData) =>
                    {
                        Log.Debug("Получен промежуточный сегмент для распознавания");
                        await _recognitionManager.ProcessSegmentAsync(audioData);
                    };
                    
                    // Подписаться на события финальных сегментов
                    streamingRecorder.FinalSegmentReady += async (audioData) =>
                    {
                        Log.Debug("Получен финальный сегмент для распознавания");
                        await _recognitionManager.ProcessSegmentAsync(audioData);
                    };
                    
                    var presentationManager = _recognitionManager;
                    presentationManager.FullTextUpdated += _ =>
                    {
                        var publication = _publication;
                        Application.Current.Dispatcher.Invoke(() =>
                        {
                            if (publication != null && ReferenceEquals(publication, _publication) &&
                                ReferenceEquals(presentationManager, _recognitionManager))
                                PublishRecognizedText(presentationManager.GetFullText(), isFinal: false);
                        });
                    };

                    // Подписаться на событие автостопа
                    streamingRecorder.RecordingAutoStopped += () =>
                    {
                        Application.Current.Dispatcher.Invoke(() =>
                        {
                            Log.Debug("Получено уведомление об автостопе, вызываем OnRecordingStopped");
                            OnRecordingStopped();
                        });
                    };
                    
                    _audioRecorder = streamingRecorder;
                    _audioRecorder.RecorderReady += OnRecorderReady;

                    Log.Information("Инициализирован потоковый режим с VAD (агрессивность={Aggressiveness}, пауза={Pause}мс, автостоп={AutoStop})",
                        vadAggressiveness, _settings.Streaming.PauseThresholdMs, _settings.Streaming.AutoStopOnLongPause);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "Ошибка инициализации потокового режима, используется обычный NAudioRecorder");
                    _audioRecorder = new NAudioRecorder();
                    _audioRecorder.RecorderReady += OnRecorderReady;
                    _useStreamingMode = false;
                }
            }
            else
            {
                // Обычный режим - весь аудио фрагмент записывается и затем распознается
                _audioRecorder = new NAudioRecorder();
                _audioRecorder.RecorderReady += OnRecorderReady;
                Log.Information("Инициализирован обычный режим записи (потоковый режим отключен)");
            }
        }
        
        private async Task PublishFinalWithReviewAsync(AudioData? audio, string baseline)
        {
            var publication = _publication;
            if (publication == null || _reviewLifetime.IsCancellationRequested) return;
            var text = baseline;
            if (audio?.RawData is { Length: > 0 and <= 3840000 } && CanReviewDictation && publication.CanPresent)
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    text = await _dictationReview.ReviewAsync(audio, baseline, _reviewLifetime.Token);
                    if (string.IsNullOrWhiteSpace(text)) text = baseline;
                    Log.Information("[Review] Финал: изменён={Changed}, ожидание={Elapsed}мс", text != baseline, clock.ElapsedMilliseconds);
                }
                catch (Exception ex) when (!_reviewLifetime.IsCancellationRequested)
                {
                    Log.Warning("[Review] Перепроверка недоступна ({Error}); сохранён исходный текст", ex.GetType().Name);
                }
                catch (OperationCanceledException) { return; }
            }
            if (!_reviewLifetime.IsCancellationRequested && ReferenceEquals(publication, _publication))
                PublishRecognizedText(text, isFinal: true);
        }

        private void PublishRecognizedText(string raw, bool isFinal)
        {
            if (_publication == null || string.IsNullOrWhiteSpace(raw)) return;
            var publication = _publication;
            var text = publication.Publish(raw);
            if (isFinal) _publication = null;
            _lastRecognizedText = text;
            publication.PresentIfAllowed(() =>
            {
                if (_previewWindow == null || !_previewWindow.IsVisible)
                    ShowPreviewWindow(text, startTimer: false);
                _previewWindow?.PublishRecognizedText(text, isFinal, isFinal && _settings.AutoInsertEnabled);
            });
        }

        private void OnShowMicrophoneRequested()
        {
            if (_widget == null) return;

            _widget.Show();
            _widget.Activate();

            // Гарантированный вынос на передний план через WinAPI (per TRAY-02)
            var hwnd = new WindowInteropHelper(_widget).Handle;
            if (hwnd != IntPtr.Zero)
            {
                SetForegroundWindow(hwnd);
            }

            Log.Debug("Показан виджет микрофона (SetForegroundWindow)");
        }

        private void OnMinimizeRequested()
        {
            _widget?.Hide();
            Log.Debug("Виджет свернут в трей по запросу пользователя");
        }

        private void OnCloseRequested()
        {
            Log.Information("Закрытие приложения по кнопке X виджета");
            SaveWidgetPosition();
            Shutdown();
        }

        private void OnSettingsRequested()
        {
            // Немодальное окно уже открыто — второе окно настроек поверх него потеряло бы одно из сохранений
            if (_settingsWindow != null && _settingsWindow.IsVisible)
            {
                _settingsWindow.Activate();
                return;
            }

            try
            {
                var devices = _audioRecorder?.GetAvailableDevices() ?? new List<string>();
                var settingsWindow = new SettingsWindow(_settings, devices, _updateService, _availableUpdate, _engineDeviceStatus, _gpuGuard?.IsDisabled == true,
                    _dictionaryStore, OnDictionarySaved);
                settingsWindow.UpdateFound += update => _availableUpdate = update;

                // Модальное окно тоже регистрируется: немодальный путь (из PreviewWindow) видит его и не
                // откроет второе окно настроек поверх
                _settingsWindow = settingsWindow;
                bool? accepted;
                try { accepted = settingsWindow.ShowDialog(); }
                finally { _settingsWindow = null; }

                if (accepted == true)
                {
                    AcceptSettings(settingsWindow);
                    ApplySettings();
                    _settingsManager?.Save(_settings);
                    Log.Information("Настройки сохранены");
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Ошибка при открытии настроек");
                MessageBox.Show($"Ошибка настроек: {ex.Message}", "LWhisper", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// Открыть настройки немодально (не блокирует запись и PreviewWindow)
        /// </summary>
        private void OpenSettingsNonModal()
        {
            // Если окно настроек уже открыто, просто активировать его
            if (_settingsWindow != null && _settingsWindow.IsVisible)
            {
                _settingsWindow.Activate();
                return;
            }

            try
            {
                var devices = _audioRecorder?.GetAvailableDevices() ?? new List<string>();
                _settingsWindow = new SettingsWindow(_settings, devices, _updateService, _availableUpdate, _engineDeviceStatus, _gpuGuard?.IsDisabled == true,
                    _dictionaryStore, OnDictionarySaved);
                _settingsWindow.UpdateFound += update => _availableUpdate = update;

                _settingsWindow.Closed += (s, e) =>
                {
                    // Проверить SettingsAccepted — DialogResult недоступен для немодальных окон (Show())
                    if (_settingsWindow.SettingsAccepted)
                    {
                        AcceptSettings(_settingsWindow);
                        ApplySettings();
                        _settingsManager?.Save(_settings);
                        Log.Information("Настройки сохранены (из PreviewWindow)");
                    }
                    _settingsWindow = null;
                };

                _settingsWindow.Show(); // Show() вместо ShowDialog() — немодально!
                Log.Debug("Окно настроек открыто немодально");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Ошибка при открытии настроек (немодально)");
                _settingsWindow = null;
            }
        }

        private void ApplySettings()
        {
            _hotkeyManager?.UnregisterHotkey();

            if (_settings.RecordingMode == RecordingMode.Hotkey)
            {
                _hotkeyManager?.RegisterHotkey(_settings.HotkeyBinding ?? "Ctrl+Shift+Space", ToggleRecording);
            }

            // Переинициализировать речевой движок
            if (_speechRecognizer is IDisposable disposable)
            {
                disposable.Dispose();
            }
            InitializeSpeechRecognizer();
            
            // Переинициализировать аудио рекордер (может измениться режим потоковой обработки)
            CleanupAudioRecorder();
            InitializeAudioRecorder();

            // Применить настройки аудио устройства
            if (!string.IsNullOrEmpty(_settings.SelectedAudioDevice))
            {
                _audioRecorder?.SetDevice(_settings.SelectedAudioDevice);
            }

            Log.Information("Настройки применены: режим {Mode}, модель {Model}, потоковый режим {Streaming}", 
                _settings.RecordingMode, _settings.WhisperModelSize, _useStreamingMode);
        }
        
        /// <summary>
        /// Очистить ресурсы аудио рекордера
        /// </summary>
        private void CleanupAudioRecorder()
        {
            try
            {
                if (_audioRecorder is IDisposable disposableRecorder)
                {
                    disposableRecorder.Dispose();
                }
                _audioRecorder = null;
                
                _recognitionManager?.Dispose();
                _recognitionManager = null;
                
                if (_vad is IDisposable disposableVad)
                {
                    disposableVad.Dispose();
                }
                _vad = null;
                
                Log.Debug("Ресурсы аудио рекордера освобождены");
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Ошибка при очистке ресурсов аудио рекордера");
            }
        }

        private void OnExitRequested()
        {
            SaveWidgetPosition();
            Log.Information("Выход из приложения");
            Shutdown();
        }

        private void OnWidgetPositionChanged(double x, double y)
        {
            _settings.WidgetPositionX = x;
            _settings.WidgetPositionY = y;
        }

        private void SaveWidgetPosition()
        {
            if (_widget != null)
            {
                _settings.WidgetPositionX = _widget.Left;
                _settings.WidgetPositionY = _widget.Top;
                _settingsManager?.Save(_settings);
                Log.Debug("Позиция виджета сохранена: X={X}, Y={Y}", _widget.Left, _widget.Top);
            }
        }

        private void ToggleRecording()
        {
            // Если виджет скрыт (свёрнут в трей), сначала показать его (per TRAY-01)
            if (_widget != null && !_widget.IsVisible)
            {
                OnShowMicrophoneRequested();
            }

            if (_isRecording)
            {
                OnRecordingStopped();
            }
            else
            {
                OnRecordingStarted();
            }
        }

        private void OnRememberTargetWindow()
        {
            // Запомнить активное окно при наведении мыши на виджет
            if (_textInjector is WindowsTextInjector winInjector)
            {
                winInjector.RememberActiveWindow();
            }
        }

        /// <summary>
        /// Идёт финализация предыдущей записи: она уже остановлена (<c>_isRecording == false</c>),
        /// но задачи распознавания ещё считаются и результат ещё не собран.
        ///
        /// Без этого флага повторное нажатие хоткея в этом окне (а оно длится секунды — ровно
        /// столько, сколько Whisper дораспознаёт хвост) запускало новую запись и вызывало
        /// <c>SegmentRecognitionManager.Reset()</c> поверх живых задач прошлой записи. Reset не
        /// отменяет их токен и чистит словарь результатов на месте, а счётчик сегментов начинает
        /// заново с единицы — поэтому «догоняющий» результат прошлой фразы попадал в состояние
        /// новой и молча подмешивался в текст, который вставляется в чужое окно.
        /// </summary>
        private volatile bool _isFinalizingRecording;

        private void OnRecordingStarted()
        {
            if (_isRecording) return;

            if (_isFinalizingRecording)
            {
                // Виджет в этот момент показывает состояние Processing — пользователь видит,
                // что приложение занято, поэтому молча игнорируем нажатие, без диалогов.
                Log.Debug("Нажатие проигнорировано: идёт финализация предыдущей записи");
                return;
            }

            try
            {
                // Запомнить активное окно ПЕРЕД началом записи
                // Это гарантирует работу в режиме Hotkey и при быстром клике на виджет
                if (_textInjector is WindowsTextInjector winInjector)
                {
                    winInjector.RememberActiveWindow();
                }

                AudioDumpSink.BeginDictation(UpdateService.IsDevBuild,
                    _settings.SaveLocalDictations, _settings.LocalDictationsDirectory);
                _publication = new RecognizedTextPublication(_dictionary);
                _isRecording = true;
                _widget?.SetState(WidgetState.Initializing);
                _trayManager?.SetIcon(TrayIconState.Recording);
                
                // В потоковом режиме сбросить состояние менеджера распознавания
                if (_useStreamingMode)
                {
                    _recognitionManager?.Reset();
                    _lastRecognizedText = string.Empty;
                    
                    // Показать окно предпросмотра СРАЗУ с информацией о записи
                    ShowPreviewWindow("🎤 Запись... Говорите!", startTimer: false);
                }
                
                if (_audioRecorder is StreamingAudioRecorder streaming)
                    streaming.CaptureReviewAudio = CanReviewDictation;
                _audioRecorder?.StartRecording();
                Log.Debug("Запись начата (потоковый режим: {Streaming})", _useStreamingMode);
            }
            catch (Exception ex)
            {
                _publication = null;
                Log.Error(ex, "Ошибка начала записи");
                _isRecording = false;
                _widget?.SetState(WidgetState.Idle);
                _trayManager?.SetIcon(TrayIconState.Idle);
                MessageBox.Show($"Ошибка записи: {ex.Message}", "LWhisper", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void OnRecorderReady()
        {
            // W0: WaveIn реально начал писать → переключаем UI Initializing → Recording
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_isRecording)  // защита: вдруг юзер уже остановил до ready
                    {
                        _widget?.SetState(WidgetState.Recording);
                        Log.Debug("Виджет переключён Initializing → Recording (рекордер готов)");
                    }
                }));
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Ошибка в OnRecorderReady");
            }
        }

        private async void OnRecordingStopped()
        {
            if (!_isRecording) return;

            _isRecording = false;
            // Закрыть окно для повторного старта на всё время дораспознавания — см. поле.
            _isFinalizingRecording = true;
            _widget?.SetState(WidgetState.Processing);
            _trayManager?.SetIcon(TrayIconState.Processing);

            try
            {
                if (_useStreamingMode)
                {
                    // ПОТОКОВЫЙ РЕЖИМ
                    Log.Debug("Остановка потоковой записи");
                    
                    // Остановить запись (последний сегмент будет отправлен через FinalSegmentReady)
                    var recorder = _audioRecorder!;
                    await recorder.StopRecordingAsync();
                    var audioData = (recorder as StreamingAudioRecorder)?.TakeReviewAudio();
                    
                    // Дождаться завершения всех задач распознавания
                    if (_recognitionManager != null)
                    {
                        await _recognitionManager.WaitAllAsync();
                        
                        // Получить полный собранный текст
                        var fullText = _recognitionManager.GetFullText();
                        
                        if (!string.IsNullOrWhiteSpace(fullText))
                        {
                            
                            Log.Information("Потоковое распознавание завершено. Итоговый текст ({Length} символов): {Preview}...",
                                fullText.Length, 
                                fullText.Length > 100 ? fullText.Substring(0, 100) : fullText);
                            
                            await PublishFinalWithReviewAsync(audioData, fullText);
                        }
                        else
                        {
                            // Назвать причину вместо молчаливого закрытия окна: пользователь иначе
                            // видит только то, что «ничего не произошло», и не может отличить
                            // слишком короткую запись от слишком тихой речи.
                            int received = _recognitionManager.ReceivedSegmentCount;
                            int skippedSilent = _recognitionManager.SkippedSilentCount;

                            string reason;
                            if (received == 0)
                            {
                                reason = "Запись оказалась слишком короткой — говорите чуть дольше перед остановкой.";
                            }
                            else if (skippedSilent >= received)
                            {
                                // Совет должен быть выполнимым: контрола для порога тишины в окне
                                // настроек нет, он живёт только в settings.json.
                                reason = "Речь была слишком тихой — говорите ближе к микрофону или громче.";
                            }
                            else
                            {
                                reason = "Распознавание не дало текста — подробности в журнале.";
                            }

                            Log.Warning("Потоковое распознавание не дало результата " +
                                "(сегментов получено={Received}, отброшено как тишина={Skipped}): {Reason}",
                                received, skippedSilent, reason);

                            _trayManager?.ShowNoSpeechNotification(reason);

                            // Закрыть окно если распознавание не удалось
                            if (_previewWindow != null && _previewWindow.IsVisible)
                            {
                                _previewWindow.Close();
                            }
                        }
                    }
                }
                else
                {
                    // ОБЫЧНЫЙ РЕЖИМ
                    // Показать окно СРАЗУ с текстом "Распознавание..."
                    if (_publication?.CanPresent == true)
                        ShowPreviewWindow("Распознавание...", startTimer: false);
                    
                    var audioData = await _audioRecorder!.StopRecordingAsync();
                    Log.Debug("Запись остановлена, длительность: {Duration}", audioData.Duration);

                    var result = await _speechRecognizer!.RecognizeAsync(audioData);
                    if (AudioDumpSink.Enabled)
                    {
                        AudioDumpSink.DumpSegment(audioData, new SegmentDumpMeta
                        {
                            SegmentId = 1, Kind = "traditional", DurationMs = audioData.Duration.TotalMilliseconds,
                            RawText = result.Text ?? string.Empty, Error = result.ErrorMessage
                        });
                    }
                    Log.Information("Распознавание завершено: {Success}, Текст: {Text}", result.Success, result.Text);

                    if (result.Success && !string.IsNullOrEmpty(result.Text))
                    {
                        await PublishFinalWithReviewAsync(audioData, result.Text);
                    }
                    else
                    {
                        Log.Warning("Распознавание не дало результата");
                        
                        // Закрыть окно если распознавание не удалось
                        if (_previewWindow != null && _previewWindow.IsVisible)
                        {
                            _previewWindow.Close();
                        }
                    }
                }
                
                // Сбросить состояние в Idle ПОСЛЕ завершения всего распознавания
                _widget?.SetState(WidgetState.Idle);
                _trayManager?.SetIcon(TrayIconState.Idle);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Ошибка при распознавании");
                _widget?.SetState(WidgetState.Idle);
                _trayManager?.SetIcon(TrayIconState.Idle);
                
                // Закрыть окно предпросмотра при ошибке
                if (_previewWindow != null && _previewWindow.IsVisible)
                {
                    _previewWindow.Close();
                }
                
                Application.Current.Dispatcher.Invoke(() =>
                {
                    MessageBox.Show($"Ошибка распознавания: {ex.Message}", "LWhisper", MessageBoxButton.OK, MessageBoxImage.Error);
                });
            }
            finally
            {
                // Только здесь: любая ветка выхода — успех, пустой результат, исключение — обязана
                // снять запрет, иначе запись перестанет запускаться до перезапуска приложения.
                _publication = null;
                _isFinalizingRecording = false;
            }
        }

        private void ShowPreviewWindow(string text, bool startTimer = true)
        {
            try
            {
                // Если окно уже открыто, просто обновить текст
                if (_previewWindow != null && _previewWindow.IsVisible)
                {
                    _previewWindow.UpdateText(text);
                    return;
                }

                _previewWindow = new PreviewWindow();
                _previewWindow.InsertRequested += async (textToInsert) =>
                {
                    try
                    {
                        Log.Debug("Начало вставки текста");
                        
                        // Увеличить задержку перед вставкой для гарантированного возврата фокуса
                        await Task.Delay(200);
                        await _textInjector!.InjectTextAsync(textToInsert);
                        Log.Debug("Текст вставлен успешно");
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "Ошибка вставки текста");
                        Application.Current.Dispatcher.Invoke(() =>
                        {
                            MessageBox.Show($"Ошибка вставки: {ex.Message}", "LWhisper", MessageBoxButton.OK, MessageBoxImage.Error);
                        });
                    }
                };

                _previewWindow.SettingsRequested += OpenSettingsNonModal;

                // Подписка на изменение настройки автовставки из PreviewWindow
                _previewWindow.AutoInsertSettingChanged += (enabled) =>
                {
                    _settings.AutoInsertEnabled = enabled;
                    _settingsManager?.Save(_settings);
                    Log.Debug("Настройка автовставки изменена на: {Enabled}", enabled);
                };

                _previewWindow.Closed += (s, e) =>
                {
                    Log.Debug("PreviewWindow закрыто");
                    _publication?.DismissPreview();
                    _previewWindow = null;
                };

                // Умное позиционирование окна предпросмотра
                if (_widget != null)
                {
                    PositionPreviewWindow();
                }

                Log.Debug("Показ PreviewWindow (startTimer={StartTimer})", startTimer);
                // Параметр autoInsertEnabled всегда из настроек, startTimer управляет только запуском таймера
                _previewWindow.ShowWithText(text, _settings.AutoInsertDelaySeconds, _settings.AutoInsertEnabled, startTimer);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Ошибка показа окна предпросмотра");
                _widget?.SetState(WidgetState.Idle);
                _trayManager?.SetIcon(TrayIconState.Idle);
            }
        }

        /// <summary>
        /// Умное позиционирование окна предпросмотра относительно виджета
        /// </summary>
        private void PositionPreviewWindow()
        {
            if (_widget == null || _previewWindow == null) return;

            var screenWidth = SystemParameters.PrimaryScreenWidth;
            var screenHeight = SystemParameters.PrimaryScreenHeight;
            var widgetCenterX = _widget.Left + _widget.Width / 2;
            var widgetCenterY = _widget.Top + _widget.Height / 2;

            // Определить, в какой четверти экрана находится виджет
            bool isRight = widgetCenterX > screenWidth / 2;
            bool isBottom = widgetCenterY > screenHeight / 2;

            double previewX, previewY;
            const double margin = 10;

            if (isRight && isBottom)
            {
                // Виджет справа снизу -> окно слева сверху от виджета
                previewX = _widget.Left - _previewWindow.Width - margin;
                previewY = _widget.Top - _previewWindow.ActualHeight - margin;
            }
            else if (isRight && !isBottom)
            {
                // Виджет справа сверху -> окно слева снизу от виджета
                previewX = _widget.Left - _previewWindow.Width - margin;
                previewY = _widget.Top + _widget.Height + margin;
            }
            else if (!isRight && isBottom)
            {
                // Виджет слева снизу -> окно справа сверху от виджета
                previewX = _widget.Left + _widget.Width + margin;
                previewY = _widget.Top - _previewWindow.ActualHeight - margin;
            }
            else
            {
                // Виджет слева сверху -> окно справа снизу от виджета
                previewX = _widget.Left + _widget.Width + margin;
                previewY = _widget.Top + _widget.Height + margin;
            }

            // Убедиться, что окно не выходит за границы экрана
            previewX = Math.Max(0, Math.Min(previewX, screenWidth - _previewWindow.Width));
            previewY = Math.Max(0, Math.Min(previewY, screenHeight - _previewWindow.ActualHeight));

            _previewWindow.Left = previewX;
            _previewWindow.Top = previewY;
        }

        /// <summary>
        /// Обработчик кнопки показа/скрытия текста на виджете
        /// </summary>
        private void OnShowTextRequested()
        {
            // Если окно уже показано, скрыть его
            if (_previewWindow != null && _previewWindow.IsVisible)
            {
                _previewWindow.Close();
                Log.Debug("PreviewWindow скрыто по запросу");
                return;
            }
            
            // Если нет распознанного текста, показать окно с информационным сообщением
            if (string.IsNullOrEmpty(_lastRecognizedText))
            {
                Log.Debug("Нет распознанного текста для показа, показываем информационное сообщение");
                ShowPreviewWindow("Текста еще нет.\n\nЗапишите голосовое сообщение, нажав на микрофон.", startTimer: false);
                return;
            }

            // Показать окно с последним текстом БЕЗ автовставки
            ShowPreviewWindow(_lastRecognizedText, startTimer: false);
            Log.Debug("PreviewWindow показано по запросу (без автовставки)");
        }

        protected override void OnExit(ExitEventArgs e)
        {
            _reviewLifetime.Cancel();
            SaveWidgetPosition();
            _hotkeyManager?.UnregisterHotkey();
            _trayManager?.Dispose();

            // Очистить ресурсы потокового режима
            CleanupAudioRecorder();

            if (_settingsWindow != null && _settingsWindow.IsVisible)
            {
                _settingsWindow.Close();
            }

            _singleInstanceMutex?.Dispose();

            Log.CloseAndFlush();
            base.OnExit(e);
        }
    }
}
