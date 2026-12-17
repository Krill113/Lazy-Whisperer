using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using System.Windows.Media.Animation;

namespace LWhisper.UI.WPF.Views
{
    /// <summary>
    /// Окно предпросмотра распознанного текста
    /// </summary>
    public partial class PreviewWindow : Window
    {
        private DispatcherTimer? _autoInsertTimer;
        private double _secondsRemaining;
        private bool _userEdited;
        private bool _isFinal;
        private bool _programmaticText;
        private bool _autoInsertEnabled = true;

        public event Action<string>? InsertRequested;
        public event Action<bool>? AutoInsertSettingChanged;
        public event Action? SettingsRequested;

        public PreviewWindow()
        {
            InitializeComponent();
            Opacity = 0; // Начальная прозрачность для анимации
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            // Запустить анимацию появления
            var storyboard = (Storyboard)FindResource("FadeInAnimation");
            storyboard.Begin(this);
        }

        /// <summary>
        /// Показать текст с авто-вставкой через заданное время
        /// </summary>
        /// <param name="text">Текст для отображения</param>
        /// <param name="autoInsertDelaySeconds">Задержка перед автовставкой</param>
        /// <param name="autoInsertEnabled">Состояние чекбокса автовставки</param>
        /// <param name="startTimer">Запустить ли таймер сразу</param>
        public void ShowWithText(string text, double autoInsertDelaySeconds, bool autoInsertEnabled = true, bool startTimer = true)
        {
            SetDisplayedText(text);
            _userEdited = false;
            _isFinal = startTimer;
            _secondsRemaining = autoInsertDelaySeconds;
            _autoInsertEnabled = autoInsertEnabled;
            
            // Установить состояние чекбокса согласно настройкам
            AutoInsertCheckBox.IsChecked = autoInsertEnabled;

            // Запустить таймер только если требуется И автовставка включена
            if (startTimer && autoInsertEnabled && autoInsertDelaySeconds > 0)
            {
                StartAutoInsertTimer();
            }

            Show();
            Activate();
        }

        /// <summary>
        /// Обновить текст в уже открытом окне
        /// </summary>
        /// <param name="text">Новый текст</param>
        /// <param name="startTimer">Запустить ли таймер после обновления</param>
        public void UpdateText(string text, bool startTimer = false)
        {
            StopAutoInsertTimer();
            SetDisplayedText(text);
            _userEdited = false;
            _isFinal = startTimer;
            
            // Запустить таймер только если требуется И автовставка включена
            if (startTimer && _autoInsertEnabled && _secondsRemaining > 0)
            {
                // Перезапустить таймер при необходимости
                StopAutoInsertTimer();
                StartAutoInsertTimer();
            }
        }

        internal void PublishRecognizedText(string text, bool isFinal, bool startTimer)
        {
            _isFinal = isFinal;
            if (_userEdited) return;
            SetDisplayedText(text);
            if (startTimer && _autoInsertEnabled && _secondsRemaining > 0 && _autoInsertTimer == null)
                StartAutoInsertTimer();
        }

        private void SetDisplayedText(string text)
        {
            if (TextBox.Text == text) return;
            _programmaticText = true;
            try { TextBox.Text = text; }
            finally { _programmaticText = false; }
        }

        private void StartAutoInsertTimer()
        {
            _autoInsertTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(Math.Min(1, _secondsRemaining))
            };
            _autoInsertTimer.Tick += AutoInsertTimer_Tick;
            _autoInsertTimer.Start();
            UpdateTimerText();
        }

        private void StopAutoInsertTimer()
        {
            _autoInsertTimer?.Stop();
            _autoInsertTimer = null;
            
            // Проверка на null для безопасности при инициализации
            if (TimerText != null)
            {
                TimerText.Text = string.Empty;
            }
        }

        private void AutoInsertTimer_Tick(object? sender, EventArgs e)
        {
            if (_userEdited)
            {
                StopAutoInsertTimer();
                return;
            }

            if (_secondsRemaining <= 1)
            {
                StopAutoInsertTimer();
                PerformInsert();
            }
            else if (_autoInsertTimer != null)
            {
                _secondsRemaining -= 1;
                _autoInsertTimer.Interval = TimeSpan.FromSeconds(Math.Min(1, _secondsRemaining));
                UpdateTimerText();
            }
        }

        private void UpdateTimerText()
        {
            TimerText.Text = $"Автовставка через {_secondsRemaining} сек";
        }

        private void TextBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            if (IsLoaded && !_programmaticText)
            {
                _userEdited = true;
                StopAutoInsertTimer();
            }
        }

        private void TextBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
            {
                PerformInsert();
                e.Handled = true;
            }
        }

        private void CopyButton_Click(object sender, RoutedEventArgs e)
        {
            // Сырой WinAPI вместо WPF Clipboard.SetText — OLE-путь блокируется VDI-агентами буфера
            // (CLIPBRD_E_CANT_OPEN), а необработанное исключение здесь роняло бы всё приложение
            if (!Services.WindowsTextInjector.TrySetClipboardTextRaw(TextBox.Text))
            {
                MessageBox.Show("Не удалось скопировать: буфер обмена занят другим процессом.",
                    "LWhisper", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void InsertButton_Click(object sender, RoutedEventArgs e)
        {
            PerformInsert();
        }

        private void SettingsButton_Click(object sender, RoutedEventArgs e)
        {
            SettingsRequested?.Invoke();
        }

        private void AutoInsertCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            // Игнорировать события до полной загрузки окна
            if (!IsLoaded) return;
            
            _autoInsertEnabled = AutoInsertCheckBox.IsChecked == true;
            
            if (_isFinal && !_userEdited && _autoInsertEnabled && !string.IsNullOrEmpty(TextBox?.Text) && _secondsRemaining > 0)
            {
                // Включена - запустить таймер
                if (_autoInsertTimer == null)
                {
                    StartAutoInsertTimer();
                }
            }
            else
            {
                // Выключена - остановить таймер
                StopAutoInsertTimer();
            }
            
            // Уведомить об изменении настройки
            AutoInsertSettingChanged?.Invoke(_autoInsertEnabled);
        }

        private void PerformInsert()
        {
            StopAutoInsertTimer();
            InsertRequested?.Invoke(TextBox.Text);
            Close();
        }

        protected override void OnClosed(EventArgs e)
        {
            StopAutoInsertTimer();
            base.OnClosed(e);
        }
    }
}

