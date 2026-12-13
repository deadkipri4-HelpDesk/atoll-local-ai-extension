using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DynamicIsland.Services;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DynamicIsland;

public partial class MainWindow
{
    private Grid? _localAiPanel;
    private Border? _localAiConfigPanel;
    private Button? _localAiConfigToggleButton;
    private StackPanel? _localAiMessagesPanel;
    private ScrollViewer? _localAiScroll;
    private TextBox? _localAiInput;
    private TextBox? _localAiEndpointBox;
    private TextBox? _localAiModelBox;
    private Button? _localAiModelPickerButton;
    private Button? _localAiWhisperModelButton;
    private TextBox? _localAiSttEndpointBox;
    private TextBox? _localAiTranscriptionModelBox;
    private CheckBox? _localAiSpeakCheck;
    private CheckBox? _localAiWakeWordCheck;
    private TextBox? _localAiWakePhrasesBox;
    private Button? _localAiVoiceHotkeyButton;
    private Button? _localAiTtsVoiceButton;
    private Views.Scrubber? _localAiVolumeSlider;
    private TextBlock? _localAiStatus;
    private Border? _localAiAttachmentBar;
    private Image? _localAiAttachmentThumb;
    private TextBlock? _localAiAttachmentLabel;
    private Button? _localAiSendButton;
    private Button? _localAiCancelButton;
    private Button? _localAiMuteSpeechButton;
    private Button? _localAiScreenButton;
    private Button? _localAiRegionButton;
    private Button? _localAiCallButton;
    private Button? _localAiFileButton;
    private Button? _localAiSummaryButton;
    private Button? _localAiTranscriptNoteButton;
    private Button? _localAiShowTranscriptButton;
    private Button? _localAiSaveNoteButton;
    private Button? _localAiClearButton;
    private Button? _localAiRefreshButton;

    // Call recording (dual-track: system WASAPI loopback downsampled on the fly to 16 kHz mono + microphone 16 kHz mono)
    private readonly object _localAiAudioLock = new();
    private WasapiRecorder? _localAiCapture;
    private StreamingMono16kWavWriter? _localAiWriter;
    private TaskCompletionSource? _localAiRecordingStopped;
    private string? _localAiRecordingPath;
    private WaveIn? _localAiMicCapture;
    private WaveFileWriter? _localAiMicWriter;
    private TaskCompletionSource? _localAiMicStopped;
    private string? _localAiMicPath;
    private bool _localAiRecording;
    private DateTime _localAiCallStartedAt;
    private DispatcherTimer? _localAiCallTimer;

    // Voice assistant (built-in Whisper.net CPU 0 VRAM or optional external Whisper server + Windows TTS)
    private readonly object _localAiVoiceLock = new();
    private WaveIn? _localAiVoiceMic;
    private WaveFileWriter? _localAiVoiceWriter;
    private TaskCompletionSource? _localAiVoiceStopped;
    private string? _localAiVoicePath;
    private CancellationTokenSource? _localAiVoiceCts;
    private bool _localAiVoiceListening;
    private bool _localAiVoiceUsesBuiltInWhisper;
    private readonly LocalSpeechSpeaker _localAiSpeaker = new();
    private readonly LocalWhisperEngine _localWhisper = new();
    private LocalWhisperWakeWordListener? _localAiWakeWord;
    private bool _localAiWakeWordHooked;
    private string _localAiWakeWordError = "";
    private bool _localWhisperDownloading;

    // State
    private CancellationTokenSource? _localAiRequestCts;
    private LocalAiScreenContext? _localAiPendingScreen;
    private BitmapSource? _localAiPendingPreview;
    private IReadOnlyList<string> _localAiLoadedModels = [];
    private bool _localAiConnectionChecked;
    private bool _localAiConnectionOk;
    private string? _localAiLastTranscript;
    private string? _localAiLastAnswer;
    private bool _localAiBusy;

    private bool HasExternalSttServer => !string.IsNullOrWhiteSpace(_settings.LocalAiSttEndpoint);

    private string EffectiveLocalAiSttEndpoint =>
        HasExternalSttServer
            ? _settings.LocalAiSttEndpoint
            : _settings.LocalAiEndpoint;

    private void ShowLocalAiChat()
    {
        if (_localAiPanel == null) BuildLocalAiChat();
        ApplyChatSize();
        EnsureChatHostClip();
        if (_chat != null) ReleaseChatView();
        if (_localAiPanel!.Parent == null) ChatHost.Children.Add(_localAiPanel);
        _localAiPanel.Visibility = Visibility.Visible;
        ChatPlaceholder.Visibility = Visibility.Collapsed;
        _localAiSpeaker.SetVolume(_settings.LocalAiVoiceVolume);
        _localAiSpeaker.SetVoice(_settings.LocalAiTtsVoice);
        _localWhisper.SetModel(_settings.LocalAiWhisperModel);
        UpdateLocalAiChrome(true);
        RenderLocalAiMessages();
        if (!_localAiConnectionChecked)
            _ = RefreshLocalAiModelsAsync(silent: true);
    }

    private void HideLocalAiChat()
    {
        if (_localAiPanel != null)
        {
            ChatHost.Children.Remove(_localAiPanel);
            _localAiPanel.Visibility = Visibility.Collapsed;
        }
        if (_chat == null) ChatPlaceholder.Visibility = Visibility.Visible;
    }

    private void UpdateLocalAiChrome(bool local)
    {
        VoiceNameButton.Visibility = local ? Visibility.Collapsed : Visibility.Visible;
        if (local)
        {
            var hotkeyHint = string.IsNullOrWhiteSpace(_settings.LocalAiVoiceHotkey) ? "" : $" ({_settings.LocalAiVoiceHotkey})";
            var wakePhrase = LocalAiAssistantLogic.ParseWakePhrases(_settings.LocalAiWakePhrases)[0];
            var wakeHint = _settings.LocalAiWakeWordEnabled ? $" или скажите «{wakePhrase}»" : "";
            VoiceAssistantButton.Content = _localAiVoiceListening ? "Стоп" : "Голос";
            VoiceAssistantButton.ToolTip = _localAiVoiceListening
                ? "Остановить запись голоса и отправить в локальную модель"
                : $"Голосовой помощник LM Studio{hotkeyHint}{wakeHint}";
            UpdateLocalAiCallButton();
        }
        else
        {
            VoiceAssistantButton.Content = _voiceAssistant != null ? "Стоп" : "Голос";
            VoiceAssistantButton.ToolTip = "Голосовой диалог Gemini Live";
            if (_localAiVoiceListening) _ = StopLocalAiVoiceAsync();
            _localAiSpeaker.Stop();
        }
    }

    private void UpdateLocalAiCallButton()
    {
        if (_localAiCallButton == null) return;
        if (_localAiRecording)
        {
            var elapsed = DateTime.UtcNow - _localAiCallStartedAt;
            _localAiCallButton.Content = $"● Стоп {elapsed:mm\\:ss}";
            _localAiCallButton.ToolTip = "Остановить запись звонка, расшифровать и сделать саммари локально";
        }
        else
        {
            _localAiCallButton.Content = "Звонок";
            _localAiCallButton.ToolTip = "Записать системный звук и микрофон звонка для локальной расшифровки и саммари";
        }
    }

    private void BuildLocalAiChat()
    {
        _localAiSpeaker.SetVolume(_settings.LocalAiVoiceVolume);
        _localAiSpeaker.SetVoice(_settings.LocalAiTtsVoice);
        _localAiSpeaker.StatusChanged += status => Dispatcher.BeginInvoke(() =>
        {
            if (!string.IsNullOrWhiteSpace(status)) SetLocalAiStatus(status);
        });
        _localAiSpeaker.SpeakingChanged += speaking => Dispatcher.BeginInvoke(() =>
        {
            if (_localAiMuteSpeechButton != null)
                _localAiMuteSpeechButton.Visibility = speaking ? Visibility.Visible : Visibility.Collapsed;
            if (speaking) _ = PauseLocalAiWakeWordAsync();
            else _ = SyncLocalAiWakeWordAsync();
        });

        var root = new Grid { Margin = new Thickness(8) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition());
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // ---------------- HEADER: compact bar + collapsible LM Studio config ----------------
        var header = new StackPanel();
        var topRow = new DockPanel { Margin = new Thickness(2, 0, 2, 4) };
        _localAiConfigToggleButton = new Button
        {
            Style = (Style)FindResource("GhostPill"),
            Content = "Настройки LM Studio ▾",
            Padding = new Thickness(9, 3, 9, 3),
            FontSize = 11.5,
            Margin = new Thickness(6, 0, 0, 0),
        };
        _localAiConfigToggleButton.Click += (_, _) => ToggleLocalAiConfig();
        DockPanel.SetDock(_localAiConfigToggleButton, Dock.Right);
        topRow.Children.Add(_localAiConfigToggleButton);

        _localAiClearButton = new Button
        {
            Style = (Style)FindResource("GhostPill"),
            Content = "Новый чат",
            Padding = new Thickness(9, 3, 9, 3),
            FontSize = 11.5,
            Margin = new Thickness(6, 0, 0, 0),
            ToolTip = "Очистить историю локального чата",
        };
        _localAiClearButton.Click += (_, _) => ClearLocalAiHistory();
        DockPanel.SetDock(_localAiClearButton, Dock.Right);
        topRow.Children.Add(_localAiClearButton);

        var privacy = new TextBlock
        {
            Text = "LM Studio · локально на этом ПК · голос, экран, заметки, звонки",
            Style = (Style)FindResource("Muted"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        topRow.Children.Add(privacy);
        header.Children.Add(topRow);

        // Collapsible connection config
        var configStack = new StackPanel();
        var row1 = new Grid();
        row1.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row1.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star) });
        row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star) });
        row1.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var endpointLabel = new TextBlock { Text = "Адрес LM Studio", Style = (Style)FindResource("Muted"), FontSize = 10.5, Margin = new Thickness(2, 0, 0, 2) };
        var modelLabel = new TextBlock { Text = "Чат-модель (пусто = авто)", Style = (Style)FindResource("Muted"), FontSize = 10.5, Margin = new Thickness(7, 0, 0, 2) };
        Grid.SetColumn(modelLabel, 1);
        row1.Children.Add(endpointLabel);
        row1.Children.Add(modelLabel);

        _localAiEndpointBox = new TextBox
        {
            Style = (Style)FindResource("SoftBox"),
            Height = 30,
            Text = _settings.LocalAiEndpoint,
            ToolTip = "Адрес локального сервера LM Studio, обычно http://127.0.0.1:1234/v1",
            Margin = new Thickness(0, 0, 5, 0),
        };
        var modelInputDock = new DockPanel { Margin = new Thickness(5, 0, 5, 0) };
        _localAiModelPickerButton = new Button
        {
            Style = (Style)FindResource("GhostPill"),
            Content = "▾",
            Width = 28,
            Height = 30,
            Padding = new Thickness(0),
            Margin = new Thickness(4, 0, 0, 0),
            ToolTip = "Выбрать из загруженных в LM Studio моделей",
        };
        _localAiModelPickerButton.Click += (_, _) => OpenLocalAiModelMenu();
        DockPanel.SetDock(_localAiModelPickerButton, Dock.Right);
        modelInputDock.Children.Add(_localAiModelPickerButton);

        _localAiModelBox = new TextBox
        {
            Style = (Style)FindResource("SoftBox"),
            Height = 30,
            Text = _settings.LocalAiModel,
            ToolTip = "ID модели из LM Studio; оставьте пустым для автовыбора",
        };
        modelInputDock.Children.Add(_localAiModelBox);
        _localAiRefreshButton = new Button
        {
            Style = (Style)FindResource("GhostPill"),
            Content = "Проверить",
            Padding = new Thickness(10, 5, 10, 5),
            Height = 30,
            Margin = new Thickness(2, 0, 0, 0),
            ToolTip = "Проверить подключение к LM Studio и обновить список загруженных моделей",
        };
        _localAiRefreshButton.Click += (_, _) => _ = RefreshLocalAiModelsAsync(silent: false);

        Grid.SetRow(_localAiEndpointBox, 1);
        Grid.SetRow(modelInputDock, 1);
        Grid.SetRow(_localAiRefreshButton, 1);
        Grid.SetColumn(modelInputDock, 1);
        Grid.SetColumn(_localAiRefreshButton, 2);
        row1.Children.Add(_localAiEndpointBox);
        row1.Children.Add(modelInputDock);
        row1.Children.Add(_localAiRefreshButton);
        configStack.Children.Add(row1);

        var row2 = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        row2.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row2.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star) });
        row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.95, GridUnitType.Star) });
        row2.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var sttLabel = new TextBlock { Text = "Внешний Whisper URL (пусто = встроенный)", Style = (Style)FindResource("Muted"), FontSize = 10.5, Margin = new Thickness(2, 0, 0, 2) };
        var transcriptionModelLabel = new TextBlock { Text = "Встроенная модель речи (CPU)", Style = (Style)FindResource("Muted"), FontSize = 10.5, Margin = new Thickness(7, 0, 0, 2) };
        Grid.SetColumn(transcriptionModelLabel, 1);
        row2.Children.Add(sttLabel);
        row2.Children.Add(transcriptionModelLabel);

        _localAiSttEndpointBox = new TextBox
        {
            Style = (Style)FindResource("SoftBox"),
            Height = 30,
            Text = _settings.LocalAiSttEndpoint,
            ToolTip = "Оставьте пустым для встроенного офлайн-Whisper (CPU, 0 VRAM). Или укажите свой сервер: http://127.0.0.1:8000/v1 или http://127.0.0.1:8080/inference",
            Margin = new Thickness(0, 0, 5, 0),
        };
        _localAiWhisperModelButton = new Button
        {
            Style = (Style)FindResource("GhostPill"),
            Height = 30,
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(5, 0, 5, 0),
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Content = LocalWhisperEngine.ResolveModel(_settings.LocalAiWhisperModel).Label + "  \u25BE",
            ToolTip = "Выберите точность встроенного Whisper на CPU (Small точнее распознаёт русские слова и термины на звонках)",
        };
        _localAiWhisperModelButton.Click += (_, _) => OpenLocalAiWhisperModelMenu();
        _localAiTranscriptionModelBox = new TextBox
        {
            Text = _settings.LocalAiTranscriptionModel,
            Visibility = Visibility.Collapsed,
        };
        _localAiSpeakCheck = new CheckBox
        {
            Style = (Style)FindResource("Switch"),
            Content = "Озвучивать",
            IsChecked = _settings.LocalAiSpeakReplies,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0),
            ToolTip = "Озвучивать ответы голосового помощника локальным нейроголосом (0 VRAM)",
        };
        _localAiSpeakCheck.Click += (_, _) =>
        {
            _settings.LocalAiSpeakReplies = _localAiSpeakCheck.IsChecked == true;
            if (!_settings.LocalAiSpeakReplies) _localAiSpeaker.Stop();
            _settings.Save();
        };

        Grid.SetRow(_localAiSttEndpointBox, 1);
        Grid.SetRow(_localAiWhisperModelButton, 1);
        Grid.SetRow(_localAiSpeakCheck, 1);
        Grid.SetColumn(_localAiWhisperModelButton, 1);
        Grid.SetColumn(_localAiSpeakCheck, 2);
        row2.Children.Add(_localAiSttEndpointBox);
        row2.Children.Add(_localAiWhisperModelButton);
        row2.Children.Add(_localAiSpeakCheck);
        configStack.Children.Add(row2);

        var row3 = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        row3.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row3.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row3.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row3.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });
        row3.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.85, GridUnitType.Star) });

        var wakePhrasesLabel = new TextBlock { Text = "Фразы активации (через запятую)", Style = (Style)FindResource("Muted"), FontSize = 10.5, Margin = new Thickness(7, 0, 0, 2) };
        var voiceHotkeyLabel = new TextBlock { Text = "Горячая клавиша голоса", Style = (Style)FindResource("Muted"), FontSize = 10.5, Margin = new Thickness(7, 0, 0, 2) };
        Grid.SetColumn(wakePhrasesLabel, 1);
        Grid.SetColumn(voiceHotkeyLabel, 2);
        row3.Children.Add(wakePhrasesLabel);
        row3.Children.Add(voiceHotkeyLabel);

        _localAiWakeWordCheck = new CheckBox
        {
            Style = (Style)FindResource("Switch"),
            Content = "Фраза",
            IsChecked = _settings.LocalAiWakeWordEnabled,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
            ToolTip = "Слушать ключевую фразу в фоне (встроенный офлайн-Whisper на CPU, 0 VRAM)",
        };
        _localAiWakeWordCheck.Click += (_, _) =>
        {
            _settings.LocalAiWakeWordEnabled = _localAiWakeWordCheck.IsChecked == true;
            if (!Settings.ReadOnly) _settings.Save();
            UpdateLocalAiChrome(SelectedProvider == "local");
            RenderLocalAiMessages();
            _ = SyncLocalAiWakeWordAsync(forceRestart: true);
        };

        _localAiWakePhrasesBox = new TextBox
        {
            Style = (Style)FindResource("SoftBox"),
            Height = 30,
            Text = _settings.LocalAiWakePhrases,
            ToolTip = "Ключевые фразы через запятую, например: Привет Атолл, Атолл, Эй Атолл",
            Margin = new Thickness(5, 0, 5, 0),
        };
        _localAiWakePhrasesBox.LostFocus += (_, _) =>
        {
            var next = _localAiWakePhrasesBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(next)) next = LocalAiAssistantLogic.DefaultWakePhrases;
            _localAiWakePhrasesBox.Text = next;
            if (next != _settings.LocalAiWakePhrases)
            {
                _settings.LocalAiWakePhrases = next;
                if (!Settings.ReadOnly) _settings.Save();
                UpdateLocalAiChrome(SelectedProvider == "local");
                RenderLocalAiMessages();
                _ = SyncLocalAiWakeWordAsync(forceRestart: true);
            }
        };

        _localAiVoiceHotkeyButton = new Button
        {
            Style = (Style)FindResource("GhostPill"),
            Height = 30,
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(5, 0, 0, 0),
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Content = FormatHotkeyLabel(_settings.LocalAiVoiceHotkey),
            ToolTip = "Глобальное сочетание клавиш для запуска голосового помощника из любого окна",
        };
        _localAiVoiceHotkeyButton.Click += (_, _) => OpenLocalAiVoiceHotkeyMenu();

        Grid.SetRow(_localAiWakeWordCheck, 1);
        Grid.SetRow(_localAiWakePhrasesBox, 1);
        Grid.SetRow(_localAiVoiceHotkeyButton, 1);
        Grid.SetColumn(_localAiWakePhrasesBox, 1);
        Grid.SetColumn(_localAiVoiceHotkeyButton, 2);
        row3.Children.Add(_localAiWakeWordCheck);
        row3.Children.Add(_localAiWakePhrasesBox);
        row3.Children.Add(_localAiVoiceHotkeyButton);
        configStack.Children.Add(row3);

        var row4 = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        row4.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row4.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row4.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star) });
        row4.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
        row4.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var ttsVoiceLabel = new TextBlock { Text = "Голос озвучки (нейросеть CPU)", Style = (Style)FindResource("Muted"), FontSize = 10.5, Margin = new Thickness(2, 0, 0, 2) };
        var volumeLabel = new TextBlock { Text = "Громкость ответа", Style = (Style)FindResource("Muted"), FontSize = 10.5, Margin = new Thickness(7, 0, 0, 2) };
        Grid.SetColumn(volumeLabel, 1);
        row4.Children.Add(ttsVoiceLabel);
        row4.Children.Add(volumeLabel);

        _localAiTtsVoiceButton = new Button
        {
            Style = (Style)FindResource("GhostPill"),
            Height = 30,
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(0, 0, 5, 0),
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Content = LocalPiperTtsEngine.ResolveVoice(_settings.LocalAiTtsVoice).Label + "  \u25BE",
            ToolTip = "Нажмите, чтобы выбрать локальный нейроголос Piper (живая интонация, 0 VRAM) или системный голос Windows",
        };
        _localAiTtsVoiceButton.Click += (_, _) => OpenLocalAiTtsVoiceMenu();

        _localAiVolumeSlider = new Views.Scrubber
        {
            Minimum = 0,
            Maximum = 100,
            Step = 1,
            Label = "Громкость",
            Format = v => $"{v:0}%",
            Value = Math.Clamp(_settings.LocalAiVoiceVolume, 0, 100),
            Margin = new Thickness(5, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Громкость озвучки локального помощника (работает в реальном времени)",
        };
        _localAiVolumeSlider.ValueChanged += (_, _) =>
        {
            int vol = (int)Math.Round(_localAiVolumeSlider.Value);
            _settings.LocalAiVoiceVolume = vol;
            _localAiSpeaker.SetVolume(vol);
            _settings.SaveSoon();
        };

        var testVoiceButton = new Button
        {
            Style = (Style)FindResource("GhostPill"),
            Content = "Тест",
            Padding = new Thickness(10, 5, 10, 5),
            Height = 30,
            Margin = new Thickness(2, 0, 0, 0),
            ToolTip = "Прослушать выбранный голос и громкость",
        };
        testVoiceButton.Click += (_, _) =>
        {
            _localAiSpeaker.SetVolume(_settings.LocalAiVoiceVolume);
            _localAiSpeaker.SetVoice(_settings.LocalAiTtsVoice);
            _ = _localAiSpeaker.SpeakAsync("Привет! Я локальный голосовой помощник Атолл. Готов помочь с экраном, заметками и звонками.");
        };

        Grid.SetRow(_localAiTtsVoiceButton, 1);
        Grid.SetRow(_localAiVolumeSlider, 1);
        Grid.SetRow(testVoiceButton, 1);
        Grid.SetColumn(_localAiVolumeSlider, 1);
        Grid.SetColumn(testVoiceButton, 2);
        row4.Children.Add(_localAiTtsVoiceButton);
        row4.Children.Add(_localAiVolumeSlider);
        row4.Children.Add(testVoiceButton);
        configStack.Children.Add(row4);

        var configScroll = new ScrollViewer
        {
            Content = configStack,
            MaxHeight = 205,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };

        _localAiConfigPanel = new Border
        {
            Style = (Style)FindResource("Tile"),
            Padding = new Thickness(8),
            Margin = new Thickness(0, 2, 0, 4),
            Child = configScroll,
            Visibility = Visibility.Collapsed,
        };
        header.Children.Add(_localAiConfigPanel);

        // Status row + cancel / mute buttons
        var statusRow = new DockPanel { Margin = new Thickness(2, 2, 2, 4) };
        _localAiCancelButton = new Button
        {
            Style = (Style)FindResource("GhostPill"),
            Content = "Отмена",
            Padding = new Thickness(8, 2, 8, 2),
            FontSize = 11,
            Margin = new Thickness(6, 0, 0, 0),
            Visibility = Visibility.Collapsed,
        };
        _localAiCancelButton.Click += (_, _) => CancelLocalAiRequest();
        DockPanel.SetDock(_localAiCancelButton, Dock.Right);
        statusRow.Children.Add(_localAiCancelButton);

        _localAiMuteSpeechButton = new Button
        {
            Style = (Style)FindResource("GhostPill"),
            Content = "Тихо",
            Padding = new Thickness(8, 2, 8, 2),
            FontSize = 11,
            Margin = new Thickness(6, 0, 0, 0),
            Visibility = Visibility.Collapsed,
            ToolTip = "Остановить озвучку ответа",
        };
        _localAiMuteSpeechButton.Click += (_, _) => _localAiSpeaker.Stop();
        DockPanel.SetDock(_localAiMuteSpeechButton, Dock.Right);
        statusRow.Children.Add(_localAiMuteSpeechButton);

        _localAiStatus = new TextBlock
        {
            Style = (Style)FindResource("Muted"),
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };
        statusRow.Children.Add(_localAiStatus);
        header.Children.Add(statusRow);

        Grid.SetRow(header, 0);
        root.Children.Add(header);

        // ---------------- MESSAGES ----------------
        _localAiMessagesPanel = new StackPanel();
        _localAiScroll = new ScrollViewer
        {
            Content = _localAiMessagesPanel,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Margin = new Thickness(0, 2, 0, 6),
        };
        Grid.SetRow(_localAiScroll, 1);
        root.Children.Add(_localAiScroll);

        // ---------------- COMPOSER + ATTACHMENT + ACTIONS ----------------
        var composer = new StackPanel();

        var attachDock = new DockPanel();
        var clearAttach = new Button
        {
            Style = (Style)FindResource("IconButton"),
            Content = "\uE711",
            Width = 24,
            Height = 24,
            FontSize = 10,
            ToolTip = "Убрать прикреплённый экран",
        };
        clearAttach.Click += (_, _) => ClearLocalAiScreenAttachment();
        DockPanel.SetDock(clearAttach, Dock.Right);
        attachDock.Children.Add(clearAttach);

        _localAiAttachmentThumb = new Image
        {
            Width = 44,
            Height = 28,
            Stretch = Stretch.UniformToFill,
            Margin = new Thickness(0, 0, 8, 0),
        };
        DockPanel.SetDock(_localAiAttachmentThumb, Dock.Left);
        attachDock.Children.Add(_localAiAttachmentThumb);

        var attachTextPanel = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        _localAiAttachmentLabel = new TextBlock
        {
            FontSize = 11.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var quickScreenChips = new WrapPanel { Margin = new Thickness(0, 3, 0, 0) };
        quickScreenChips.Children.Add(MakeQuickPromptChip("Объясни экран", "Объясни, что сейчас на экране, и чем ты можешь помочь."));
        quickScreenChips.Children.Add(MakeQuickPromptChip("Помоги с ошибкой", "Найди проблему или ошибку на экране и подскажи, как её исправить."));
        quickScreenChips.Children.Add(MakeQuickPromptChip("В заметку", "Выпиши ключевую информацию с экрана и сохрани её в заметку."));
        attachTextPanel.Children.Add(_localAiAttachmentLabel);
        attachTextPanel.Children.Add(quickScreenChips);
        attachDock.Children.Add(attachTextPanel);

        _localAiAttachmentBar = new Border
        {
            Style = (Style)FindResource("Tile"),
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 0, 0, 6),
            Child = attachDock,
            Visibility = Visibility.Collapsed,
        };
        composer.Children.Add(_localAiAttachmentBar);

        _localAiInput = new TextBox
        {
            Style = (Style)FindResource("SoftBox"),
            MinHeight = 38,
            MaxHeight = 92,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Text = _settings.LocalAiDraft,
            ToolTip = "Спросите модель, попросите «сделай заметку…» или «что на экране?» · Enter — отправить, Shift+Enter — новая строка",
        };
        _localAiInput.TextChanged += (_, _) =>
        {
            _settings.LocalAiDraft = _localAiInput.Text;
            _settings.SaveSoon();
        };
        _localAiInput.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) return;
            e.Handled = true;
            _ = SendLocalAiInputAsync();
        };
        composer.Children.Add(_localAiInput);

        var actions = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        _localAiSendButton = new Button
        {
            Style = (Style)FindResource("AccentPill"),
            Content = "Отправить",
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(0, 0, 5, 4),
        };
        _localAiSendButton.Click += (_, _) => _ = SendLocalAiInputAsync();

        _localAiScreenButton = new Button
        {
            Style = (Style)FindResource("GhostPill"),
            Content = "Экран",
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(0, 0, 5, 4),
            ToolTip = "Захватить текущий экран (скриншот + локальный OCR) и помочь с тем, что открыто",
        };
        _localAiScreenButton.Click += (_, _) => _ = CaptureScreenForLocalAiAsync(pickRegion: false, autoSendPrompt: null);

        _localAiRegionButton = new Button
        {
            Style = (Style)FindResource("GhostPill"),
            Content = "Область",
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(0, 0, 5, 4),
            ToolTip = "Выбрать область экрана для вопроса локальной модели",
        };
        _localAiRegionButton.Click += (_, _) => _ = CaptureScreenForLocalAiAsync(pickRegion: true, autoSendPrompt: null);

        _localAiCallButton = new Button
        {
            Style = (Style)FindResource("GhostPill"),
            Content = "Звонок",
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(0, 0, 5, 4),
            ToolTip = "Записать системный звук и микрофон звонка для локальной расшифровки и саммари",
        };
        _localAiCallButton.Click += (_, _) => ToggleLocalAiRecording();

        _localAiFileButton = new Button
        {
            Style = (Style)FindResource("GhostPill"),
            Content = "Файл…",
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(0, 0, 5, 4),
            ToolTip = "Расшифровать и разобрать готовую запись звонка (.wav, .mp3, .m4a, .ogg)",
        };
        _localAiFileButton.Click += (_, _) => _ = TranscribeLocalAiFileAsync();

        _localAiSaveNoteButton = new Button
        {
            Style = (Style)FindResource("GhostPill"),
            Content = "Ответ → заметка",
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(0, 0, 5, 4),
            IsEnabled = false,
            ToolTip = "Сохранить последний ответ ассистента во вкладку «Заметки»",
        };
        _localAiSaveNoteButton.Click += (_, _) => SaveLocalAiAnswerAsNote();

        _localAiSummaryButton = new Button
        {
            Style = (Style)FindResource("GhostPill"),
            Content = "Саммари",
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(0, 0, 5, 4),
            Visibility = Visibility.Collapsed,
            ToolTip = "Повторно сделать саммари последней расшифровки звонка",
        };
        _localAiSummaryButton.Click += (_, _) => _ = SummarizeLocalAiCallAsync();

        _localAiShowTranscriptButton = new Button
        {
            Style = (Style)FindResource("GhostPill"),
            Content = "Расшифровка",
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(0, 0, 5, 4),
            Visibility = Visibility.Collapsed,
            ToolTip = "Показать полную расшифровку последнего звонка в чате",
        };
        _localAiShowTranscriptButton.Click += (_, _) => ShowLastTranscriptInChat();

        _localAiTranscriptNoteButton = new Button
        {
            Style = (Style)FindResource("GhostPill"),
            Content = "Звонок → заметка",
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(0, 0, 5, 4),
            Visibility = Visibility.Collapsed,
            ToolTip = "Сохранить полную расшифровку звонка в заметки",
        };
        _localAiTranscriptNoteButton.Click += (_, _) => SaveLastTranscriptAsNote();

        actions.Children.Add(_localAiSendButton);
        actions.Children.Add(_localAiScreenButton);
        actions.Children.Add(_localAiRegionButton);
        actions.Children.Add(_localAiCallButton);
        actions.Children.Add(_localAiFileButton);
        actions.Children.Add(_localAiSaveNoteButton);
        actions.Children.Add(_localAiSummaryButton);
        actions.Children.Add(_localAiShowTranscriptButton);
        actions.Children.Add(_localAiTranscriptNoteButton);
        composer.Children.Add(actions);

        Grid.SetRow(composer, 2);
        root.Children.Add(composer);

        _localAiEndpointBox.LostFocus += (_, _) => SaveLocalAiConnection();
        _localAiModelBox.LostFocus += (_, _) => SaveLocalAiConnection();
        _localAiSttEndpointBox.LostFocus += (_, _) => SaveLocalAiConnection();
        _localAiTranscriptionModelBox.LostFocus += (_, _) => SaveLocalAiConnection();

        _localAiLastAnswer = _settings.LocalAiHistory.LastOrDefault(message => message.Role == "assistant")?.Content;
        _localAiSaveNoteButton.IsEnabled = !string.IsNullOrWhiteSpace(_localAiLastAnswer);
        _localAiPanel = root;
    }

    private Button MakeQuickPromptChip(string label, string prompt)
    {
        var chip = new Button
        {
            Style = (Style)FindResource("GhostPill"),
            Content = label,
            FontSize = 11,
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(0, 0, 4, 2),
        };
        chip.Click += (_, _) => _ = SendLocalAiPromptAsync(prompt);
        return chip;
    }

    private static string FormatHotkeyLabel(string? hotkey) =>
        (string.IsNullOrWhiteSpace(hotkey) ? L.T("Выключено") : hotkey) + "  \u25BE";

    private void OpenLocalAiModelMenu()
    {
        if (_localAiModelPickerButton == null) return;
        var menu = new ContextMenu
        {
            PlacementTarget = _localAiModelPickerButton,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };
        var autoItem = new MenuItem
        {
            Header = "Автовыбор (первая чат-модель)",
            IsCheckable = true,
            IsChecked = string.IsNullOrWhiteSpace(_settings.LocalAiModel),
        };
        autoItem.Click += (_, _) =>
        {
            if (_localAiModelBox != null) _localAiModelBox.Text = "";
            SaveLocalAiConnection();
        };
        menu.Items.Add(autoItem);

        if (_localAiLoadedModels.Count > 0)
        {
            menu.Items.Add(new Separator());
            foreach (var modelId in _localAiLoadedModels)
            {
                var id = modelId;
                var item = new MenuItem
                {
                    Header = id,
                    IsCheckable = true,
                    IsChecked = string.Equals(_settings.LocalAiModel, id, StringComparison.OrdinalIgnoreCase),
                };
                item.Click += (_, _) =>
                {
                    if (_localAiModelBox != null) _localAiModelBox.Text = id;
                    SaveLocalAiConnection();
                    SetLocalAiStatus("Выбрана модель: " + id);
                };
                menu.Items.Add(item);
            }
        }
        else
        {
            var refreshItem = new MenuItem { Header = "Загрузить список моделей из LM Studio…" };
            refreshItem.Click += (_, _) => _ = RefreshLocalAiModelsAsync(silent: false);
            menu.Items.Add(refreshItem);
        }
        menu.IsOpen = true;
    }

    private void OpenLocalAiWhisperModelMenu()
    {
        if (_localAiWhisperModelButton == null) return;
        var menu = new ContextMenu
        {
            PlacementTarget = _localAiWhisperModelButton,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };
        var current = LocalWhisperEngine.ResolveModel(_settings.LocalAiWhisperModel);
        foreach (var opt in LocalWhisperEngine.Models)
        {
            var m = opt;
            var downloaded = LocalWhisperEngine.IsModelDownloadedFor(m.Id) ? " ✓" : "";
            var item = new MenuItem
            {
                Header = m.Label + downloaded,
                IsCheckable = true,
                IsChecked = m.Id == current.Id,
            };
            item.Click += (_, _) =>
            {
                _settings.LocalAiWhisperModel = m.Id;
                _localWhisper.SetModel(m.Id);
                if (!Settings.ReadOnly) _settings.Save();
                _localAiWhisperModelButton.Content = m.Label + "  \u25BE";
                SetLocalAiStatus("Выбрана модель речи: " + m.Label);
                _ = Task.Run(async () =>
                {
                    await EnsureBuiltInWhisperReadyAsync(showStatus: true);
                    await Dispatcher.InvokeAsync(() => _ = SyncLocalAiWakeWordAsync(forceRestart: true));
                });
            };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private void OpenLocalAiVoiceHotkeyMenu()
    {
        if (_localAiVoiceHotkeyButton == null) return;
        var menu = new ContextMenu
        {
            PlacementTarget = _localAiVoiceHotkeyButton,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };
        foreach (var h in VoiceHotkeys.Select(x => x.Name).Append(""))
        {
            var chosen = h;
            var item = new MenuItem
            {
                Header = string.IsNullOrEmpty(chosen) ? L.T("Выключено") : chosen,
                IsCheckable = true,
                IsChecked = chosen == _settings.LocalAiVoiceHotkey,
            };
            item.Click += (_, _) =>
            {
                _settings.LocalAiVoiceHotkey = chosen;
                if (!Settings.ReadOnly) _settings.Save();
                bool ok = RegisterVoiceHotkey();
                _localAiVoiceHotkeyButton.Content = FormatHotkeyLabel(chosen);
                UpdateLocalAiChrome(SelectedProvider == "local");
                RenderLocalAiMessages();
                SetLocalAiStatus(string.IsNullOrEmpty(chosen)
                    ? "Горячая клавиша голосового помощника выключена."
                    : ok
                        ? $"Горячая клавиша голоса: {chosen}"
                        : $"Сочетание {chosen} занято другой программой — выберите другое.");
            };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private void OpenLocalAiTtsVoiceMenu()
    {
        if (_localAiTtsVoiceButton == null) return;
        var menu = new ContextMenu
        {
            PlacementTarget = _localAiTtsVoiceButton,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };
        var current = LocalPiperTtsEngine.ResolveVoice(_settings.LocalAiTtsVoice);
        foreach (var voice in LocalPiperTtsEngine.Voices)
        {
            var v = voice;
            var item = new MenuItem
            {
                Header = v.Label,
                IsCheckable = true,
                IsChecked = v.Id == current.Id,
            };
            item.Click += (_, _) =>
            {
                _settings.LocalAiTtsVoice = v.Id;
                _localAiSpeaker.SetVoice(v.Id);
                if (!Settings.ReadOnly) _settings.Save();
                _localAiTtsVoiceButton.Content = v.Label + "  \u25BE";
                SetLocalAiStatus("Выбран голос: " + v.Label);
                if (v.Id != LocalPiperTtsEngine.WindowsVoiceId && !LocalPiperTtsEngine.IsVoiceInstalled(v.Id))
                    _ = _localAiSpeaker.EnsureVoiceReadyAsync(v.Id);
            };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private void ToggleLocalAiConfig(bool? forceOpen = null)
    {
        if (_localAiConfigPanel == null || _localAiConfigToggleButton == null) return;
        bool open = forceOpen ?? (_localAiConfigPanel.Visibility != Visibility.Visible);
        _localAiConfigPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        _localAiConfigToggleButton.Content = open ? "Настройки LM Studio ▴" : "Настройки LM Studio ▾";
    }

    private void SaveLocalAiConnection()
    {
        if (_localAiEndpointBox != null) _settings.LocalAiEndpoint = _localAiEndpointBox.Text.Trim();
        if (_localAiModelBox != null) _settings.LocalAiModel = _localAiModelBox.Text.Trim();
        if (_localAiSttEndpointBox != null) _settings.LocalAiSttEndpoint = _localAiSttEndpointBox.Text.Trim();
        if (_localAiTranscriptionModelBox != null) _settings.LocalAiTranscriptionModel = _localAiTranscriptionModelBox.Text.Trim();
        if (!Settings.ReadOnly) _settings.Save();
    }

    private async Task RefreshLocalAiModelsAsync(bool silent)
    {
        SaveLocalAiConnection();
        _localAiConnectionChecked = true;
        if (!silent) SetLocalAiStatus("Подключаюсь к LM Studio…");
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var models = await LocalAiClient.ListModelsAsync(_settings.LocalAiEndpoint, cts.Token);
            _localAiLoadedModels = models;
            _localAiConnectionOk = models.Count > 0;

            if (string.IsNullOrWhiteSpace(_settings.LocalAiTranscriptionModel) || _settings.LocalAiTranscriptionModel == "whisper-1")
            {
                var whisper = LocalAiClient.PickDefaultWhisperModel(models);
                if (!string.IsNullOrWhiteSpace(whisper) && _localAiTranscriptionModelBox != null)
                {
                    _localAiTranscriptionModelBox.Text = whisper;
                    _settings.LocalAiTranscriptionModel = whisper;
                    if (!Settings.ReadOnly) _settings.Save();
                }
            }

            if (models.Count == 0)
            {
                SetLocalAiStatus("LM Studio отвечает, но ни одна модель не загружена. Загрузите модель в LM Studio.");
                ToggleLocalAiConfig(true);
            }
            else
            {
                var active = string.IsNullOrWhiteSpace(_settings.LocalAiModel)
                    ? LocalAiClient.PickDefaultChatModel(models)
                    : _settings.LocalAiModel;
                SetLocalAiStatus($"LM Studio подключена · модель: {active} (всего {models.Count})");
            }
        }
        catch (Exception ex)
        {
            _localAiConnectionOk = false;
            Log.Write("local AI models: " + ex.GetType().Name + ": " + ex.Message);
            SetLocalAiStatus(ex.Message);
            ToggleLocalAiConfig(true);
        }
    }

    private void ClearLocalAiHistory()
    {
        if (_localAiBusy) CancelLocalAiRequest();
        _localAiSpeaker.Stop();
        _settings.LocalAiHistory.Clear();
        _localAiLastAnswer = null;
        ClearLocalAiScreenAttachment();
        SaveLocalAiHistory();
        RenderLocalAiMessages();
        SetLocalAiBusy(false);
        SetLocalAiStatus("История чата очищена.");
    }

    private void CancelLocalAiRequest()
    {
        try { _localAiRequestCts?.Cancel(); } catch { }
        SetLocalAiStatus("Запрос отменён.");
    }

    // =========================================================================
    //  CHAT, INTENTS, NOTES & SCREEN ASSISTANCE
    // =========================================================================

    private async Task SendLocalAiInputAsync()
    {
        if (_localAiInput == null) return;
        var prompt = _localAiInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(prompt))
        {
            if (_localAiPendingScreen != null)
                prompt = "Посмотри на экран и помоги разобраться: что здесь открыто и на что обратить внимание?";
            else
                return;
        }
        _localAiInput.Clear();
        _settings.LocalAiDraft = "";
        await HandleLocalAiUserTurnAsync(prompt, fromVoice: false);
    }

    private async Task HandleLocalAiUserTurnAsync(string prompt, bool fromVoice)
    {
        if (_localAiBusy || string.IsNullOrWhiteSpace(prompt)) return;

        if (fromVoice && TryHandleVoiceLaunchCommand(prompt))
        {
            AddLocalAiTranscriptPair(prompt, "Открываю по вашей команде.");
            if (_settings.LocalAiSpeakReplies) _ = _localAiSpeaker.SpeakAsync("Открываю.");
            return;
        }

        var intent = LocalAiAssistantLogic.DetectLocalIntent(prompt);
        switch (intent.Kind)
        {
            case LocalAiIntentKind.StartCallRecording:
                if (!_localAiRecording) ToggleLocalAiRecording();
                if (fromVoice && _settings.LocalAiSpeakReplies) _ = _localAiSpeaker.SpeakAsync("Начинаю запись звонка.");
                return;

            case LocalAiIntentKind.StopCallRecording:
                if (_localAiRecording) await StopLocalAiRecordingAsync();
                else SetLocalAiStatus("Запись звонка сейчас не идёт.");
                return;

            case LocalAiIntentKind.SaveDirectNote:
                SaveTextAsAtollNote(intent.Payload);
                AddLocalAiTranscriptPair(prompt, $"Заметка сохранена: «{intent.Payload}»");
                SetLocalAiStatus("Заметка добавлена во вкладку «Заметки».");
                if (fromVoice && _settings.LocalAiSpeakReplies) _ = _localAiSpeaker.SpeakAsync("Заметка сохранена.");
                return;

            case LocalAiIntentKind.SaveLastAnswerAsNote:
                if (!string.IsNullOrWhiteSpace(_localAiLastAnswer))
                {
                    SaveLocalAiAnswerAsNote();
                    AddLocalAiTranscriptPair(prompt, "Последний ответ сохранён в заметки.");
                    if (fromVoice && _settings.LocalAiSpeakReplies) _ = _localAiSpeaker.SpeakAsync("Сохранила ответ в заметки.");
                }
                else
                {
                    SetLocalAiStatus("Пока нет ответа, который можно сохранить в заметки.");
                }
                return;

            case LocalAiIntentKind.AskAboutScreen when _localAiPendingScreen == null:
                await CaptureScreenForLocalAiAsync(pickRegion: false, autoSendPrompt: prompt, fromVoice: fromVoice);
                return;

            case LocalAiIntentKind.AddReminder:
                if (TryCreateReminderFromVoiceOrText(intent.Payload, out var confirmMsg))
                {
                    AddLocalAiTranscriptPair(prompt, confirmMsg);
                    SetLocalAiStatus(confirmMsg);
                    if (fromVoice && _settings.LocalAiSpeakReplies) _ = _localAiSpeaker.SpeakAsync(confirmMsg);
                    return;
                }
                break;
        }

        await SendLocalAiPromptAsync(prompt, fromVoice: fromVoice);
    }

    private bool TryCreateReminderFromVoiceOrText(string phrase, out string confirmation)
    {
        confirmation = "";
        var (when, title) = LocalAiAssistantLogic.TryParseReminderPhrase(phrase, DateTime.Now);
        if (when == null || string.IsNullOrWhiteSpace(title)) return false;
        if (!Settings.ReadOnly)
        {
            _settings.Reminders.Add(new Reminder { Title = title, When = when.Value });
            _settings.Save();
        }
        RenderCalendar();
        var whenStr = when.Value.Date == DateTime.Today
            ? $"сегодня в {when.Value:HH:mm}"
            : when.Value.Date == DateTime.Today.AddDays(1)
                ? $"завтра в {when.Value:HH:mm}"
                : when.Value.ToString("d MMMM в HH:mm", Loc.Culture);
        ShowToast("\uE787", "Напоминание добавлено", $"{whenStr} — {title}");
        confirmation = $"Напоминание добавлено на {whenStr}: «{title}».";
        return true;
    }

    private void AddLocalAiTranscriptPair(string userText, string assistantText)
    {
        _settings.LocalAiHistory.Add(new LocalAiMessage("user", userText));
        _settings.LocalAiHistory.Add(new LocalAiMessage("assistant", assistantText));
        _settings.LocalAiHistory = _settings.LocalAiHistory.TakeLast(40).ToList();
        _localAiLastAnswer = assistantText;
        SaveLocalAiHistory();
        RenderLocalAiMessages();
    }

    private async Task SendLocalAiPromptAsync(
        string prompt,
        bool fromVoice = false,
        LocalAiScreenContext? explicitScreen = null,
        string? displayUserText = null)
    {
        if (_localAiBusy || string.IsNullOrWhiteSpace(prompt)) return;
        SaveLocalAiConnection();
        _localAiSpeaker.Stop();

        var screen = explicitScreen ?? _localAiPendingScreen;
        ClearLocalAiScreenAttachment();

        var historyUserText = displayUserText ?? (screen != null ? $"[Экран: {screen.Label}] {prompt}" : prompt);
        _localAiBusy = true;
        _settings.LocalAiHistory.Add(new LocalAiMessage("user", historyUserText));
        _settings.LocalAiHistory = _settings.LocalAiHistory.TakeLast(40).ToList();
        SaveLocalAiHistory();
        RenderLocalAiMessages();
        SetLocalAiStatus(screen != null ? "Анализирую экран на локальной модели…" : "Думаю на локальной модели…", shortVoiceBadge: "Думаю…");
        SetLocalAiBusy(true);

        var cts = new CancellationTokenSource();
        _localAiRequestCts = cts;

        // Live streaming bubble so the user sees tokens immediately as LM Studio generates them
        TextBlock? streamBlock = null;
        Border? streamBubble = null;
        if (_localAiMessagesPanel != null)
        {
            streamBlock = new TextBlock
            {
                Text = "…",
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12.5,
            };
            streamBubble = new Border
            {
                Style = (Style)FindResource("Tile"),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 0, 36, 7),
                HorizontalAlignment = HorizontalAlignment.Left,
                Child = streamBlock,
            };
            _localAiMessagesPanel.Children.Add(streamBubble);
            _localAiScroll?.ScrollToEnd();
        }

        var streamAcc = new StringBuilder();
        long lastUiPush = 0;

        try
        {
            var messages = new List<LocalAiMessage>
            {
                new("system", LocalAiAssistantLogic.BuildSystemPrompt(fromVoice, NotesStore.Notes)),
            };
            // Send history with the actual full prompt on the last user message
            for (int i = 0; i < _settings.LocalAiHistory.Count; i++)
            {
                var item = _settings.LocalAiHistory[i];
                if (i == _settings.LocalAiHistory.Count - 1)
                    messages.Add(new LocalAiMessage("user", prompt));
                else
                    messages.Add(item);
            }

            var result = await LocalAiClient.ChatWithScreenStreamAsync(
                _settings.LocalAiEndpoint,
                _settings.LocalAiModel,
                messages,
                screen,
                delta =>
                {
                    streamAcc.Append(delta);
                    var now = Environment.TickCount64;
                    if (now - lastUiPush < 60) return;
                    lastUiPush = now;
                    var snapshot = LocalAiAssistantLogic.StripReasoningTags(streamAcc.ToString());
                    if (string.IsNullOrWhiteSpace(snapshot)) snapshot = "Думаю…";
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (streamBlock != null) streamBlock.Text = snapshot;
                        _localAiScroll?.ScrollToEnd();
                    });
                },
                cts.Token);

            var withoutThink = LocalAiAssistantLogic.StripReasoningTags(result.Content);
            var rawAnswer = string.IsNullOrWhiteSpace(withoutThink) ? result.Content : withoutThink;
            var (cleanAnswer, extractedNotes) = LocalAiAssistantLogic.ExtractNotesFromReply(rawAnswer);

            foreach (var noteText in extractedNotes)
                SaveTextAsAtollNote(noteText);

            var displayAnswer = extractedNotes.Count > 0
                ? cleanAnswer + "\n\n✓ Сохранено в заметки"
                : cleanAnswer;

            _settings.LocalAiHistory.Add(new LocalAiMessage("assistant", displayAnswer));
            _settings.LocalAiHistory = _settings.LocalAiHistory.TakeLast(40).ToList();
            _localAiLastAnswer = cleanAnswer;
            _localAiConnectionOk = true;
            SaveLocalAiHistory();
            RenderLocalAiMessages();

            var status = result.UsedOcrFallback && screen != null
                ? $"Готово ({result.Model}) · модель без зрения, использован текст с экрана (OCR)"
                : $"Готово ({result.Model}) · обработано локально";
            if (extractedNotes.Count > 0) status += $" · заметок: +{extractedNotes.Count}";
            SetLocalAiStatus(status, shortVoiceBadge: "");

            if (fromVoice && _settings.LocalAiSpeakReplies)
                _ = _localAiSpeaker.SpeakAsync(cleanAnswer);
        }
        catch (OperationCanceledException)
        {
            if (_settings.LocalAiHistory.Count > 0 && _settings.LocalAiHistory[^1].Role == "user")
                _settings.LocalAiHistory.RemoveAt(_settings.LocalAiHistory.Count - 1);
            SaveLocalAiHistory();
            RenderLocalAiMessages();
            SetLocalAiStatus("Запрос отменён.", shortVoiceBadge: "");
        }
        catch (Exception ex)
        {
            Log.Write("local AI chat: " + ex.GetType().Name + ": " + ex.Message);
            if (_settings.LocalAiHistory.Count > 0 && _settings.LocalAiHistory[^1].Role == "user")
                _settings.LocalAiHistory.RemoveAt(_settings.LocalAiHistory.Count - 1);
            if (displayUserText == null)
            {
                _settings.LocalAiDraft = prompt;
                if (_localAiInput != null) _localAiInput.Text = prompt;
            }
            SaveLocalAiHistory();
            RenderLocalAiMessages();
            SetLocalAiStatus(ex.Message, shortVoiceBadge: "");
            ToggleLocalAiConfig(true);
        }
        finally
        {
            _localAiRequestCts = null;
            cts.Dispose();
            _localAiBusy = false;
            SetLocalAiBusy(false);
        }
    }

    private string ReadLastExternalWindowTitle()
    {
        var target = _lastExternalWindow;
        if (target == IntPtr.Zero) return "";
        try
        {
            var sb = new StringBuilder(256);
            Native.GetWindowText(target, sb, sb.Capacity);
            return sb.ToString().Trim();
        }
        catch
        {
            return "";
        }
    }

    private async Task CaptureScreenForLocalAiAsync(bool pickRegion, string? autoSendPrompt, bool fromVoice = false)
    {
        if (_localAiBusy) return;
        var windowTitle = ReadLastExternalWindowTitle();
        SetLocalAiStatus(pickRegion ? "Выберите область на экране…" : "Снимаю экран…", shortVoiceBadge: "Экран…");

        BitmapSource? captured;
        try
        {
            if (pickRegion)
            {
                captured = await PickRegionAsync();
            }
            else
            {
                await HideForShot();
                try { captured = CaptureService.CaptureMonitorUnderCursor(); }
                finally { if (!_fullscreenHidden) Root.Opacity = 1; }
            }
        }
        catch (Exception ex)
        {
            Log.Write("local AI screen capture: " + ex.GetType().Name + ": " + ex.Message);
            SetLocalAiStatus("Не удалось сделать снимок экрана: " + ex.Message, shortVoiceBadge: "");
            return;
        }

        // Re-open the island on the Chat tab
        _settings.ChatProvider = "local";
        TabChat.IsChecked = true;
        if (_mode != Mode.Expanded) Expand();
        ShowLocalAiChat();

        if (captured == null)
        {
            SetLocalAiStatus("Снимок экрана отменён.", shortVoiceBadge: "");
            return;
        }

        SetLocalAiStatus("Распознаю текст с экрана (Windows OCR)…", shortVoiceBadge: "OCR…");
        string ocrText = "";
        try { ocrText = await CaptureService.RecognizeTextAsync(captured); }
        catch (Exception ex) { Log.Write("local AI screen OCR: " + ex.GetType().Name + ": " + ex.Message); }

        string? base64 = null;
        try { base64 = await Task.Run(() => LocalAiAssistantLogic.EncodeBitmapForVision(captured)); }
        catch (Exception ex) { Log.Write("local AI screen encode: " + ex.GetType().Name + ": " + ex.Message); }

        var label = pickRegion ? "выбранная область" : "весь экран";
        var context = new LocalAiScreenContext(base64, "image/jpeg", ocrText, windowTitle, label);

        var typedPrompt = autoSendPrompt ?? _localAiInput?.Text.Trim();
        if (!string.IsNullOrWhiteSpace(typedPrompt))
        {
            if (autoSendPrompt == null && _localAiInput != null)
            {
                _localAiInput.Clear();
                _settings.LocalAiDraft = "";
            }
            await SendLocalAiPromptAsync(typedPrompt, fromVoice: fromVoice, explicitScreen: context);
            return;
        }

        _localAiPendingScreen = context;
        _localAiPendingPreview = captured;
        if (_localAiAttachmentThumb != null) _localAiAttachmentThumb.Source = captured;
        if (_localAiAttachmentLabel != null)
        {
            var titleNote = string.IsNullOrWhiteSpace(windowTitle) ? "" : $" · {windowTitle}";
            var ocrNote = string.IsNullOrWhiteSpace(ocrText) ? "" : $" · OCR {ocrText.Length} симв.";
            _localAiAttachmentLabel.Text = $"Прикреплён {label}{titleNote}{ocrNote}";
        }
        if (_localAiAttachmentBar != null) _localAiAttachmentBar.Visibility = Visibility.Visible;
        SetLocalAiStatus("Экран прикреплён — введите вопрос, нажмите быструю кнопку или «Голос».", shortVoiceBadge: "");
        _localAiInput?.Focus();
    }

    private void ClearLocalAiScreenAttachment()
    {
        _localAiPendingScreen = null;
        _localAiPendingPreview = null;
        if (_localAiAttachmentThumb != null) _localAiAttachmentThumb.Source = null;
        if (_localAiAttachmentBar != null) _localAiAttachmentBar.Visibility = Visibility.Collapsed;
    }

    private void SaveLocalAiAnswerAsNote()
    {
        if (string.IsNullOrWhiteSpace(_localAiLastAnswer)) return;
        SaveTextAsAtollNote(_localAiLastAnswer);
        if (_localAiSaveNoteButton != null) _localAiSaveNoteButton.IsEnabled = false;
    }

    private void SaveTextAsAtollNote(string text)
    {
        if (Settings.ReadOnly || string.IsNullOrWhiteSpace(text)) return;
        var note = LocalAiAssistantLogic.CleanForNote(text);
        if (string.IsNullOrWhiteSpace(note)) return;
        var saved = new Note { Text = note, Created = DateTime.Now, Color = _newNoteColor };
        NotesStore.Notes.Insert(0, saved);
        _settings.StickyNote = saved.Created;
        NotesStore.Save();
        _settings.Save();
        RenderNotes();
        ShowToast("\uE70B", "Заметка сохранена", note.Length > 60 ? note[..60] + "…" : note);
    }

    private void SaveLocalAiHistory()
    {
        if (!Settings.ReadOnly) _settings.Save();
    }

    private void RenderLocalAiMessages()
    {
        if (_localAiMessagesPanel == null) return;
        _localAiMessagesPanel.Children.Clear();

        if (_settings.LocalAiHistory.Count == 0)
        {
            var welcome = new StackPanel { Margin = new Thickness(4, 14, 4, 8) };
            welcome.Children.Add(new TextBlock
            {
                Text = "Локальный помощник готов к работе",
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 4),
            });
            var wakePhrase = LocalAiAssistantLogic.ParseWakePhrases(_settings.LocalAiWakePhrases)[0];
            var activationHints = new List<string>();
            if (_settings.LocalAiWakeWordEnabled) activationHints.Add($"скажите «{wakePhrase}»");
            if (!string.IsNullOrWhiteSpace(_settings.LocalAiVoiceHotkey)) activationHints.Add($"нажмите {_settings.LocalAiVoiceHotkey}");
            var activationLine = activationHints.Count > 0
                ? $"Голосовой запуск: {string.Join(" или ", activationHints)}."
                : "Для голосового вопроса нажмите «Голос» сверху.";
            welcome.Children.Add(new TextBlock
            {
                Text = $"Общайтесь текстом или голосом, прикрепляйте экран, создавайте заметки («сделай заметку…») и расшифровывайте звонки — всё локально через LM Studio.\n{activationLine}",
                Style = (Style)FindResource("Muted"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 10),
            });
            var starters = new WrapPanel();
            var screenStarter = new Button
            {
                Style = (Style)FindResource("GhostPill"),
                Content = "Что сейчас на экране?",
                Padding = new Thickness(10, 5, 10, 5),
                Margin = new Thickness(0, 0, 6, 6),
            };
            screenStarter.Click += (_, _) => _ = CaptureScreenForLocalAiAsync(
                pickRegion: false,
                autoSendPrompt: "Посмотри на экран и кратко объясни, что здесь происходит и чем можно помочь.");
            var noteStarter = new Button
            {
                Style = (Style)FindResource("GhostPill"),
                Content = "Сделай заметку…",
                Padding = new Thickness(10, 5, 10, 5),
                Margin = new Thickness(0, 0, 6, 6),
            };
            noteStarter.Click += (_, _) =>
            {
                if (_localAiInput == null) return;
                _localAiInput.Text = "Сделай заметку: ";
                _localAiInput.CaretIndex = _localAiInput.Text.Length;
                _localAiInput.Focus();
            };
            var callStarter = new Button
            {
                Style = (Style)FindResource("GhostPill"),
                Content = "Записать звонок",
                Padding = new Thickness(10, 5, 10, 5),
                Margin = new Thickness(0, 0, 6, 6),
            };
            callStarter.Click += (_, _) => ToggleLocalAiRecording();

            starters.Children.Add(screenStarter);
            starters.Children.Add(noteStarter);
            starters.Children.Add(callStarter);
            welcome.Children.Add(starters);
            _localAiMessagesPanel.Children.Add(welcome);
            return;
        }

        foreach (var message in _settings.LocalAiHistory)
        {
            bool isUser = message.Role == "user";
            var contentStack = new StackPanel();
            var text = new TextBlock
            {
                Text = message.Content,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12.5,
            };
            contentStack.Children.Add(text);

            if (!isUser)
            {
                var capturedText = message.Content;
                var msgActions = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Margin = new Thickness(0, 5, 0, 0),
                };
                var copyBtn = new Button
                {
                    Style = (Style)FindResource("GhostPill"),
                    Content = "Копировать",
                    FontSize = 10.5,
                    Padding = new Thickness(7, 2, 7, 2),
                    Margin = new Thickness(0, 0, 4, 0),
                };
                copyBtn.Click += (_, _) =>
                {
                    try { Clipboard.SetText(capturedText); SetLocalAiStatus("Ответ скопирован."); }
                    catch { }
                };
                var speakBtn = new Button
                {
                    Style = (Style)FindResource("GhostPill"),
                    Content = "Озвучить",
                    FontSize = 10.5,
                    Padding = new Thickness(7, 2, 7, 2),
                    Margin = new Thickness(0, 0, 4, 0),
                };
                speakBtn.Click += (_, _) => _ = _localAiSpeaker.SpeakAsync(capturedText);
                var noteBtn = new Button
                {
                    Style = (Style)FindResource("GhostPill"),
                    Content = "В заметку",
                    FontSize = 10.5,
                    Padding = new Thickness(7, 2, 7, 2),
                };
                noteBtn.Click += (_, _) => SaveTextAsAtollNote(capturedText);
                msgActions.Children.Add(copyBtn);
                msgActions.Children.Add(speakBtn);
                msgActions.Children.Add(noteBtn);
                contentStack.Children.Add(msgActions);
            }

            var bubble = new Border
            {
                Style = (Style)FindResource("Tile"),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(isUser ? 52 : 0, 0, isUser ? 0 : 36, 7),
                HorizontalAlignment = isUser ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                Child = contentStack,
            };
            _localAiMessagesPanel.Children.Add(bubble);
        }
        _localAiScroll?.ScrollToEnd();
    }

    private void SetLocalAiStatus(string text, string? shortVoiceBadge = null)
    {
        if (_localAiStatus != null) _localAiStatus.Text = text;
        if (shortVoiceBadge != null) SetVoiceStatus(shortVoiceBadge);
        else if (SelectedProvider == "local") SetVoiceStatus("");
    }

    private void SetLocalAiBusy(bool busy)
    {
        if (_localAiInput != null) _localAiInput.IsEnabled = !busy;
        if (_localAiSendButton != null) _localAiSendButton.IsEnabled = !busy;
        if (_localAiScreenButton != null) _localAiScreenButton.IsEnabled = !busy;
        if (_localAiRegionButton != null) _localAiRegionButton.IsEnabled = !busy;
        if (_localAiFileButton != null) _localAiFileButton.IsEnabled = !busy;
        if (_localAiRefreshButton != null) _localAiRefreshButton.IsEnabled = !busy;
        if (_localAiCancelButton != null) _localAiCancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;

        bool hasTranscript = !string.IsNullOrWhiteSpace(_localAiLastTranscript);
        if (_localAiSummaryButton != null)
        {
            _localAiSummaryButton.Visibility = hasTranscript ? Visibility.Visible : Visibility.Collapsed;
            _localAiSummaryButton.IsEnabled = !busy && hasTranscript;
        }
        if (_localAiShowTranscriptButton != null)
        {
            _localAiShowTranscriptButton.Visibility = hasTranscript ? Visibility.Visible : Visibility.Collapsed;
            _localAiShowTranscriptButton.IsEnabled = !busy && hasTranscript;
        }
        if (_localAiTranscriptNoteButton != null)
        {
            _localAiTranscriptNoteButton.Visibility = hasTranscript ? Visibility.Visible : Visibility.Collapsed;
            _localAiTranscriptNoteButton.IsEnabled = !busy && hasTranscript;
        }
        if (_localAiSaveNoteButton != null)
            _localAiSaveNoteButton.IsEnabled = !busy && !string.IsNullOrWhiteSpace(_localAiLastAnswer);
    }

    // =========================================================================
    //  LOCAL VOICE ASSISTANT (Built-in Whisper.net CPU or External STT + TTS)
    // =========================================================================

    private async Task<bool> EnsureBuiltInWhisperReadyAsync(bool showStatus, CancellationToken ct = default)
    {
        _localWhisper.SetModel(_settings.LocalAiWhisperModel);
        if (_localWhisper.IsSelectedModelDownloaded) return true;
        if (_localWhisperDownloading)
        {
            if (showStatus) SetLocalAiStatus("Встроенный Whisper ещё скачивается, подождите несколько секунд…", shortVoiceBadge: "Загрузка…");
            return false;
        }

        var opt = LocalWhisperEngine.ResolveModel(_settings.LocalAiWhisperModel);
        _localWhisperDownloading = true;
        try
        {
            if (showStatus)
            {
                SetLocalAiStatus($"Скачиваю {opt.Label} (CPU, 0 VRAM)…", shortVoiceBadge: "Загрузка…");
                ShowToast("\uE720", "Локальная речь (Whisper)", $"Скачиваю {opt.Label} один раз…");
            }
            var progress = new Progress<double>(p =>
            {
                int pct = (int)Math.Round(p * 100);
                if (showStatus)
                    Dispatcher.BeginInvoke(() => SetLocalAiStatus($"Скачиваю {opt.Label}… {pct}%", shortVoiceBadge: $"{pct}%"));
            });
            await _localWhisper.EnsureModelDownloadedAsync(progress, ct);
            if (showStatus)
                SetLocalAiStatus($"{opt.Label} готова (CPU, 0 VRAM).", shortVoiceBadge: "");
            return true;
        }
        catch (OperationCanceledException)
        {
            if (showStatus) SetLocalAiStatus("Загрузка Whisper отменена.", shortVoiceBadge: "");
            return false;
        }
        catch (Exception ex)
        {
            Log.Write("local whisper download: " + ex.GetType().Name + ": " + ex.Message);
            if (showStatus)
                SetLocalAiStatus("Не удалось скачать встроенный Whisper: " + ex.Message, shortVoiceBadge: "");
            return false;
        }
        finally
        {
            _localWhisperDownloading = false;
        }
    }

    private void ToggleLocalAiVoice()
    {
        if (_localAiVoiceListening)
        {
            _ = StopLocalAiVoiceAsync();
            return;
        }
        if (_localAiBusy) return;
        if (_localAiRecording)
        {
            SetLocalAiStatus("Сначала остановите запись звонка.");
            return;
        }

        _localAiSpeaker.Stop();
        SaveLocalAiConnection();
        _ = StartLocalAiVoiceAfterPauseAsync();
    }

    private async Task StartLocalAiVoiceAfterPauseAsync()
    {
        await PauseLocalAiWakeWordAsync();
        if (_localAiVoiceListening || _localAiBusy || _localAiRecording) return;
        if (HasExternalSttServer)
            StartLocalAiExternalWhisperRecording();
        else
            await StartLocalAiBuiltInWhisperVoiceAsync();
    }

    private void StartLocalAiExternalWhisperRecording()
    {
        try
        {
            var path = Path.Combine(Path.GetTempPath(), $"Atoll-voice-{Guid.NewGuid():N}.wav");
            var mic = new WaveIn
            {
                WaveFormat = new WaveFormat(LocalAiAudio.WhisperSampleRate, 16, 1),
                BufferMilliseconds = 80,
                NumberOfBuffers = 3,
            };
            var writer = new WaveFileWriter(path, mic.WaveFormat);
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            lock (_localAiVoiceLock)
            {
                _localAiVoicePath = path;
                _localAiVoiceMic = mic;
                _localAiVoiceWriter = writer;
                _localAiVoiceStopped = stopped;
            }

            mic.DataAvailable += OnLocalAiVoiceMicData;
            mic.RecordingStopped += (_, e) =>
            {
                if (e.Exception != null) Log.Write("local AI voice mic: " + e.Exception.GetType().Name + ": " + e.Exception.Message);
                stopped.TrySetResult();
            };

            mic.StartRecording();
            _localAiVoiceListening = true;
            _localAiVoiceUsesBuiltInWhisper = false;
            UpdateLocalAiChrome(true);
            SetLocalAiStatus("Слушаю микрофон (внешний Whisper)… нажмите «Стоп», когда закончите говорить.", shortVoiceBadge: "Слушаю…");
        }
        catch (Exception ex)
        {
            CleanupLocalAiVoiceCapture();
            Log.Write("local AI voice start: " + ex.GetType().Name + ": " + ex.Message);
            SetLocalAiStatus("Не удалось включить микрофон: " + ex.Message, shortVoiceBadge: "");
        }
    }

    private void OnLocalAiVoiceMicData(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded == 0) return;
        lock (_localAiVoiceLock)
        {
            var writer = _localAiVoiceWriter;
            if (writer == null) return;
            try
            {
                writer.Write(e.Buffer, 0, e.BytesRecorded);
                if (writer.Position > 16L * 1024 * 1024)
                    Dispatcher.BeginInvoke(() => _ = StopLocalAiVoiceAsync());
            }
            catch (Exception ex) { Log.Write("local AI voice write: " + ex.GetType().Name); }
        }
    }

    private async Task StartLocalAiBuiltInWhisperVoiceAsync()
    {
        var ready = await EnsureBuiltInWhisperReadyAsync(showStatus: true);
        if (!ready || _localAiBusy || _localAiRecording)
        {
            _ = SyncLocalAiWakeWordAsync();
            return;
        }

        var cts = new CancellationTokenSource();
        _localAiVoiceCts = cts;
        _localAiVoiceListening = true;
        _localAiVoiceUsesBuiltInWhisper = true;
        UpdateLocalAiChrome(true);
        SetLocalAiStatus("Слушаю микрофон… говорите (автостоп после паузы или нажмите «Стоп»).", shortVoiceBadge: "Слушаю…");

        try
        {
            var samples = await LocalVadVoiceRecorder.CaptureUtteranceAsync(cts.Token);
            _localAiVoiceListening = false;
            _localAiVoiceUsesBuiltInWhisper = false;
            _localAiVoiceCts = null;
            cts.Dispose();
            UpdateLocalAiChrome(SelectedProvider == "local");

            if (samples.Length < 1600)
            {
                SetLocalAiStatus("Речь не обнаружена. Проверьте микрофон и попробуйте снова.", shortVoiceBadge: "");
                return;
            }

            SetLocalAiStatus("Распознаю речь локально (Whisper CPU)…", shortVoiceBadge: "STT…");
            var heard = await _localWhisper.TranscribeSamplesAsync(samples);
            if (string.IsNullOrWhiteSpace(heard))
            {
                SetLocalAiStatus("Речь не распознана. Попробуйте сказать чуть громче.", shortVoiceBadge: "");
                return;
            }

            SetLocalAiStatus("Распознано: «" + heard + "»", shortVoiceBadge: "");
            await HandleLocalAiUserTurnAsync(heard, fromVoice: true);
        }
        catch (Exception ex)
        {
            _localAiVoiceListening = false;
            _localAiVoiceUsesBuiltInWhisper = false;
            _localAiVoiceCts = null;
            cts.Dispose();
            UpdateLocalAiChrome(SelectedProvider == "local");
            Log.Write("local AI built-in STT: " + ex.GetType().Name + ": " + ex.Message);
            SetLocalAiStatus("Ошибка распознавания речи: " + ex.Message, shortVoiceBadge: "");
        }
        finally
        {
            if (!_localAiSpeaker.IsSpeaking)
                _ = SyncLocalAiWakeWordAsync();
        }
    }

    private async Task StopLocalAiVoiceAsync()
    {
        if (!_localAiVoiceListening) return;

        if (_localAiVoiceUsesBuiltInWhisper)
        {
            try { _localAiVoiceCts?.Cancel(); } catch { }
            return;
        }

        _localAiVoiceListening = false;
        UpdateLocalAiChrome(SelectedProvider == "local");
        SetLocalAiStatus("Распознаю вашу речь локально…", shortVoiceBadge: "STT…");

        WaveIn? mic;
        TaskCompletionSource? stopped;
        string? path;
        lock (_localAiVoiceLock)
        {
            mic = _localAiVoiceMic;
            stopped = _localAiVoiceStopped;
            path = _localAiVoicePath;
        }

        try
        {
            mic?.StopRecording();
            if (stopped != null) await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex) { Log.Write("local AI voice stop: " + ex.GetType().Name + ": " + ex.Message); }
        finally
        {
            CleanupLocalAiVoiceCapture(deleteFile: false);
        }

        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) || new FileInfo(path).Length <= 44)
        {
            if (path != null) try { File.Delete(path); } catch { }
            SetLocalAiStatus("Запись голоса пуста.", shortVoiceBadge: "");
            return;
        }

        try
        {
            using var chunks = await Task.Run(() => LocalAiAudio.PrepareWhisperChunks(path));
            if (!chunks.HasSpeech || chunks.ChunkPaths.Count == 0)
            {
                SetLocalAiStatus("Речь на микрофоне не обнаружена.", shortVoiceBadge: "");
                return;
            }

            var sttEndpoint = EffectiveLocalAiSttEndpoint;
            var parts = new List<string>();
            foreach (var chunk in chunks.ChunkPaths)
                parts.Add(await LocalAiClient.TranscribeAsync(sttEndpoint, _settings.LocalAiTranscriptionModel, chunk));

            var heard = string.Join(" ", parts).Trim();
            if (string.IsNullOrWhiteSpace(heard))
            {
                SetLocalAiStatus("Whisper вернул пустой текст.", shortVoiceBadge: "");
                return;
            }

            SetLocalAiStatus("Распознано: «" + heard + "»", shortVoiceBadge: "");
            await HandleLocalAiUserTurnAsync(heard, fromVoice: true);
        }
        catch (Exception ex)
        {
            Log.Write("local AI voice transcribe: " + ex.GetType().Name + ": " + ex.Message);
            SetLocalAiStatus("Не удалось распознать голос: " + ex.Message, shortVoiceBadge: "");
            ToggleLocalAiConfig(true);
        }
        finally
        {
            try { File.Delete(path); } catch { }
            if (!_localAiSpeaker.IsSpeaking)
                _ = SyncLocalAiWakeWordAsync();
        }
    }

    private void CleanupLocalAiVoiceCapture(bool deleteFile = true)
    {
        WaveIn? mic;
        WaveFileWriter? writer;
        string? path;
        lock (_localAiVoiceLock)
        {
            mic = _localAiVoiceMic;
            writer = _localAiVoiceWriter;
            path = _localAiVoicePath;
            _localAiVoiceMic = null;
            _localAiVoiceWriter = null;
            _localAiVoiceStopped = null;
            _localAiVoicePath = null;
        }
        try { mic?.Dispose(); } catch { }
        try { writer?.Dispose(); } catch { }
        if (deleteFile && path != null)
            try { File.Delete(path); } catch { }
    }

    // =========================================================================
    //  CALL RECORDING, TRANSCRIPTION & SUMMARIZATION
    // =========================================================================

    private void ToggleLocalAiRecording()
    {
        if (_localAiRecording)
        {
            _ = StopLocalAiRecordingAsync();
            return;
        }
        if (_localAiBusy) return;
        if (_localAiVoiceListening) _ = StopLocalAiVoiceAsync();

        try
        {
            _ = PauseLocalAiWakeWordAsync();
            SaveLocalAiConnection();
            var path = Path.Combine(Path.GetTempPath(), $"Atoll-call-system-{Guid.NewGuid():N}.wav");
            var capture = new WasapiRecorderBuilder().WithLoopbackCapture().Build();
            var writer = new StreamingMono16kWavWriter(path, capture.WaveFormat);
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            lock (_localAiAudioLock)
            {
                _localAiRecordingPath = path;
                _localAiCapture = capture;
                _localAiWriter = writer;
                _localAiRecordingStopped = stopped;
            }

            capture.DataAvailable += OnLocalAiAudioData;
            capture.RecordingStopped += (_, e) =>
            {
                if (e.Exception != null) Log.Write("local AI system audio: " + e.Exception.GetType().Name + ": " + e.Exception.Message);
                stopped.TrySetResult();
            };
            capture.StartRecording();
            _localAiRecording = true;
            _localAiCallStartedAt = DateTime.UtcNow;

            _localAiCallTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _localAiCallTimer.Tick -= OnLocalAiCallTimerTick;
            _localAiCallTimer.Tick += OnLocalAiCallTimerTick;
            _localAiCallTimer.Start();

            string? microphoneWarning = null;
            try
            {
                var micPath = Path.Combine(Path.GetTempPath(), $"Atoll-call-mic-{Guid.NewGuid():N}.wav");
                var micCapture = new WaveIn
                {
                    WaveFormat = new WaveFormat(LocalAiAudio.WhisperSampleRate, 16, 1),
                    BufferMilliseconds = 100,
                    NumberOfBuffers = 3,
                };
                var micWriter = new WaveFileWriter(micPath, micCapture.WaveFormat);
                var micStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                lock (_localAiAudioLock)
                {
                    _localAiMicPath = micPath;
                    _localAiMicCapture = micCapture;
                    _localAiMicWriter = micWriter;
                    _localAiMicStopped = micStopped;
                }

                micCapture.DataAvailable += OnLocalAiMicDataAvailable;
                micCapture.RecordingStopped += (_, e) =>
                {
                    if (e.Exception != null) Log.Write("local AI microphone: " + e.Exception.GetType().Name + ": " + e.Exception.Message);
                    micStopped.TrySetResult();
                };
                micCapture.StartRecording();
            }
            catch (Exception ex)
            {
                CleanupLocalAiMicOnly();
                microphoneWarning = " Микрофон не включился: " + ex.Message;
            }

            UpdateLocalAiChrome(SelectedProvider == "local");
            SetLocalAiStatus("● Запись звонка (системный звук + микрофон)… нажмите «Стоп», чтобы расшифровать и сделать саммари." + microphoneWarning, shortVoiceBadge: "● Звонок");
        }
        catch (Exception ex)
        {
            CleanupLocalAiCallCaptures(deleteFiles: true);
            Log.Write("local AI recording start: " + ex.GetType().Name + ": " + ex.Message);
            SetLocalAiStatus("Не удалось начать запись системного звука: " + ex.Message, shortVoiceBadge: "");
        }
    }

    private void OnLocalAiCallTimerTick(object? sender, EventArgs e)
    {
        if (!_localAiRecording)
        {
            _localAiCallTimer?.Stop();
            return;
        }
        UpdateLocalAiCallButton();
        var elapsed = DateTime.UtcNow - _localAiCallStartedAt;
        if (SelectedProvider == "local")
            SetVoiceStatus($"● {elapsed:mm\\:ss}");
    }

    private void OnLocalAiAudioData(ReadOnlySpan<byte> buffer, AudioClientBufferFlags flags, long devicePosition, long qpcPosition)
    {
        if (buffer.IsEmpty) return;
        lock (_localAiAudioLock)
        {
            var writer = _localAiWriter;
            if (writer == null) return;
            try
            {
                writer.Write(buffer);
                if (writer.Position > 1024L * 1024 * 1024)
                    Dispatcher.BeginInvoke(() => _ = StopLocalAiRecordingAsync());
            }
            catch (Exception ex) { Log.Write("local AI recording write: " + ex.GetType().Name); }
        }
    }

    private void OnLocalAiMicDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded == 0) return;
        lock (_localAiAudioLock)
        {
            var writer = _localAiMicWriter;
            if (writer == null) return;
            try
            {
                writer.Write(e.Buffer, 0, e.BytesRecorded);
                if (writer.Position > 1024L * 1024 * 1024)
                    Dispatcher.BeginInvoke(() => _ = StopLocalAiRecordingAsync());
            }
            catch (Exception ex) { Log.Write("local AI microphone write: " + ex.GetType().Name); }
        }
    }

    private async Task StopLocalAiRecordingAsync()
    {
        if (!_localAiRecording) return;
        _localAiRecording = false;
        _localAiCallTimer?.Stop();
        UpdateLocalAiChrome(SelectedProvider == "local");
        SetLocalAiStatus("Завершаю запись звонка и готовлю дорожки (16 кГц моно)…", shortVoiceBadge: "Обработка…");

        WasapiRecorder? capture;
        WaveIn? micCapture;
        TaskCompletionSource? stopped;
        TaskCompletionSource? micStopped;
        string? path;
        string? micPath;
        lock (_localAiAudioLock)
        {
            capture = _localAiCapture;
            micCapture = _localAiMicCapture;
            stopped = _localAiRecordingStopped;
            micStopped = _localAiMicStopped;
            path = _localAiRecordingPath;
            micPath = _localAiMicPath;
        }

        try
        {
            capture?.StopRecording();
            micCapture?.StopRecording();
            var pending = new[] { stopped?.Task, micStopped?.Task }.Where(task => task != null).Cast<Task>().ToArray();
            if (pending.Length > 0)
                await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(8));
        }
        catch (Exception ex)
        {
            Log.Write("local AI recording stop: " + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            CleanupLocalAiCallCaptures(deleteFiles: false);
        }

        _localAiBusy = true;
        SetLocalAiBusy(true);
        var cts = new CancellationTokenSource();
        _localAiRequestCts = cts;

        try
        {
            var transcripts = new List<string>();
            var warnings = new List<string>();
            var sttEndpoint = EffectiveLocalAiSttEndpoint;

            if (path != null && File.Exists(path) && new FileInfo(path).Length > 44)
            {
                var (text, warn) = await TranscribeWavTrackAsync("Собеседники (системный звук)", path, sttEndpoint, cts.Token);
                if (!string.IsNullOrWhiteSpace(text)) transcripts.Add("Собеседники (системный звук):\n" + text);
                if (!string.IsNullOrWhiteSpace(warn)) warnings.Add(warn);
            }
            if (micPath != null && File.Exists(micPath) && new FileInfo(micPath).Length > 44)
            {
                var (text, warn) = await TranscribeWavTrackAsync("Вы (микрофон)", micPath, sttEndpoint, cts.Token);
                if (!string.IsNullOrWhiteSpace(text)) transcripts.Add("Вы (микрофон):\n" + text);
                if (!string.IsNullOrWhiteSpace(warn)) warnings.Add(warn);
            }

            if (transcripts.Count == 0)
            {
                var detail = warnings.Count > 0 ? string.Join(" ", warnings) : "В записи не обнаружена речь.";
                SetLocalAiStatus(detail + " Укажите локальный Whisper-сервер в «Настройки LM Studio» (например faster-whisper или whisper.cpp).", shortVoiceBadge: "");
                ToggleLocalAiConfig(true);
                return;
            }

            var rawTranscript = string.Join("\n\n", transcripts);
            // Release heavy Whisper model weights immediately after call transcription to free RAM
            if (!HasExternalSttServer) _ = _localWhisper.UnloadModelAsync();
            _localAiLastTranscript = await ProofreadCallTranscriptAsync(rawTranscript, cts.Token);
            _localAiRequestCts = null;
            cts.Dispose();
            _localAiBusy = false;
            SetLocalAiBusy(false);

            await SummarizeLocalAiCallAsync();
            if (warnings.Count > 0)
                SetLocalAiStatus("Саммари готово частично: " + string.Join(" ", warnings), shortVoiceBadge: "");
        }
        catch (OperationCanceledException)
        {
            SetLocalAiStatus("Расшифровка звонка отменена.", shortVoiceBadge: "");
        }
        catch (Exception ex)
        {
            Log.Write("local AI transcription: " + ex.GetType().Name + ": " + ex.Message);
            SetLocalAiStatus("Не удалось расшифровать звонок: " + ex.Message, shortVoiceBadge: "");
            ToggleLocalAiConfig(true);
        }
        finally
        {
            if (_localAiRequestCts == cts)
            {
                _localAiRequestCts = null;
                cts.Dispose();
            }
            _localAiBusy = false;
            SetLocalAiBusy(false);
            if (path != null) try { File.Delete(path); } catch { }
            if (micPath != null) try { File.Delete(micPath); } catch { }
            _ = SyncLocalAiWakeWordAsync();
        }
    }

    private async Task<(string? Transcript, string? Warning)> TranscribeWavTrackAsync(
        string trackLabel,
        string wavPath,
        string sttEndpoint,
        CancellationToken cancellationToken)
    {
        try
        {
            SetLocalAiStatus($"Готовлю дорожку «{trackLabel}»…", shortVoiceBadge: "STT…");
            using var batch = await Task.Run(() => LocalAiAudio.PrepareWhisperChunks(wavPath), cancellationToken);
            if (!batch.HasSpeech || batch.ChunkPaths.Count == 0)
                return (null, null);

            var parts = new List<string>();
            if (!HasExternalSttServer)
            {
                var ready = await EnsureBuiltInWhisperReadyAsync(showStatus: true, cancellationToken);
                if (!ready) return (null, "Встроенный Whisper не загружен.");
            }
            for (int i = 0; i < batch.ChunkPaths.Count; i++)
            {
                var progress = batch.ChunkPaths.Count > 1 ? $" (фрагмент {i + 1}/{batch.ChunkPaths.Count})" : "";
                SetLocalAiStatus($"Расшифровываю «{trackLabel}»{progress}…", shortVoiceBadge: "STT…");
                var piece = HasExternalSttServer
                    ? await LocalAiClient.TranscribeAsync(
                        sttEndpoint,
                        _settings.LocalAiTranscriptionModel,
                        batch.ChunkPaths[i],
                        cancellationToken)
                    : await _localWhisper.TranscribeWav16kMonoAsync(
                        batch.ChunkPaths[i],
                        cancellationToken: cancellationToken);
                if (!string.IsNullOrWhiteSpace(piece)) parts.Add(piece);
            }
            return (string.Join("\n", parts).Trim(), null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log.Write($"local AI track ({trackLabel}): " + ex.GetType().Name + ": " + ex.Message);
            return (null, $"{trackLabel}: {ex.Message}");
        }
    }

    private async Task TranscribeLocalAiFileAsync()
    {
        if (_localAiBusy) return;
        var dialog = new OpenFileDialog
        {
            Title = "Выберите аудиофайл звонка для локальной расшифровки",
            Filter = "Аудиофайлы|*.wav;*.mp3;*.m4a;*.ogg;*.flac;*.webm|Все файлы|*.*",
        };
        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.FileName)) return;

        SaveLocalAiConnection();
        _localAiBusy = true;
        SetLocalAiBusy(true);
        var cts = new CancellationTokenSource();
        _localAiRequestCts = cts;

        try
        {
            var filePath = dialog.FileName;
            var fileName = Path.GetFileName(filePath);
            var sttEndpoint = EffectiveLocalAiSttEndpoint;
            string transcript;

            if (Path.GetExtension(filePath).Equals(".wav", StringComparison.OrdinalIgnoreCase))
            {
                var (text, warn) = await TranscribeWavTrackAsync(fileName, filePath, sttEndpoint, cts.Token);
                if (string.IsNullOrWhiteSpace(text))
                    throw new InvalidOperationException(warn ?? "В выбранном WAV-файле не обнаружена речь.");
                transcript = text;
            }
            else
            {
                if (!HasExternalSttServer)
                    throw new InvalidOperationException("Встроенный Whisper работает с WAV-файлами (кнопка «Звонок» пишет в WAV автоматически). Для .mp3/.m4a/.ogg укажите внешний Whisper URL в настройках.");
                SetLocalAiStatus($"Расшифровываю файл «{fileName}» локально…", shortVoiceBadge: "STT…");
                transcript = await LocalAiClient.TranscribeAsync(sttEndpoint, _settings.LocalAiTranscriptionModel, filePath, cts.Token);
            }

            var rawTranscript = $"Файл «{fileName}»:\n{transcript}";
            if (!HasExternalSttServer) _ = _localWhisper.UnloadModelAsync();
            _localAiLastTranscript = await ProofreadCallTranscriptAsync(rawTranscript, cts.Token);
            _localAiRequestCts = null;
            cts.Dispose();
            _localAiBusy = false;
            SetLocalAiBusy(false);

            await SummarizeLocalAiCallAsync();
        }
        catch (OperationCanceledException)
        {
            SetLocalAiStatus("Расшифровка файла отменена.", shortVoiceBadge: "");
        }
        catch (Exception ex)
        {
            Log.Write("local AI file transcribe: " + ex.GetType().Name + ": " + ex.Message);
            SetLocalAiStatus("Не удалось расшифровать файл: " + ex.Message, shortVoiceBadge: "");
            ToggleLocalAiConfig(true);
        }
        finally
        {
            if (_localAiRequestCts == cts)
            {
                _localAiRequestCts = null;
                cts.Dispose();
            }
            _localAiBusy = false;
            SetLocalAiBusy(false);
        }
    }

    private async Task<string> ProofreadCallTranscriptAsync(string rawTranscript, CancellationToken ct)
    {
        var chunks = LocalAiAssistantLogic.SplitTextForProofreading(rawTranscript, maxChunkLength: 4200);
        if (chunks.Count == 0) return rawTranscript;

        var corrected = new List<string>(chunks.Count);
        for (int i = 0; i < chunks.Count; i++)
        {
            var step = chunks.Count > 1 ? $" ({i + 1}/{chunks.Count})" : "";
            SetLocalAiStatus($"Исправляю ошибки и опечатки в расшифровке{step}…", shortVoiceBadge: "Правка…");
            try
            {
                var messages = new List<LocalAiMessage>
                {
                    new("system",
                        "Ты аккуратный корректор русских и двуязычных расшифровок звонков после Whisper. " +
                        "Исправь ошибки распознавания речи (искажённые слова, неправильные окончания, опечатки, названия программ и терминов, пунктуацию и разбиение на абзацы) строго по контексту разговора. " +
                        "Сохраняй подписи дорожек («Собеседники (системный звук):», «Вы (микрофон):»). " +
                        "НЕ сокращай текст, НЕ пересказывай, НЕ добавляй комментарии от себя и НЕ придумывай новые факты. Верни только исправленный текст расшифровки."),
                    new("user", chunks[i]),
                };
                var edited = await LocalAiClient.ChatAsync(_settings.LocalAiEndpoint, _settings.LocalAiModel, messages, ct);
                var cleaned = LocalAiAssistantLogic.StripReasoningTags(edited);
                corrected.Add(string.IsNullOrWhiteSpace(cleaned) ? chunks[i] : cleaned);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Log.Write("local AI proofread fallback: " + ex.GetType().Name + ": " + ex.Message);
                corrected.Add(chunks[i]);
            }
        }
        return string.Join("\n\n", corrected);
    }

    private async Task SummarizeLocalAiCallAsync()
    {
        if (string.IsNullOrWhiteSpace(_localAiLastTranscript)) return;
        var transcript = _localAiLastTranscript;
        var fullPrompt =
            "Сделай структурированное саммари этого звонка на русском языке:\n" +
            "1. Главная тема и ключевые тезисы.\n" +
            "2. Принятые решения.\n" +
            "3. Поручения / задачи (с ответственными и сроками, если они прозвучали).\n" +
            "Учитывай, что это расшифровка живой речи (исправляй возможные мелкие оговорки по смыслу), но не придумывай детали, которых не было в разговоре.\n\nРасшифровка:\n" + transcript;
        await SendLocalAiPromptAsync(
            fullPrompt,
            fromVoice: false,
            explicitScreen: null,
            displayUserText: $"[Расшифровка звонка · {transcript.Length} симв.] Сделать саммари звонка");
    }

    private void ShowLastTranscriptInChat()
    {
        if (string.IsNullOrWhiteSpace(_localAiLastTranscript)) return;
        _settings.LocalAiHistory.Add(new LocalAiMessage("assistant", "Полная расшифровка звонка:\n\n" + _localAiLastTranscript));
        _settings.LocalAiHistory = _settings.LocalAiHistory.TakeLast(40).ToList();
        SaveLocalAiHistory();
        RenderLocalAiMessages();
    }

    private void SaveLastTranscriptAsNote()
    {
        if (string.IsNullOrWhiteSpace(_localAiLastTranscript)) return;
        SaveTextAsAtollNote("Расшифровка звонка:\n\n" + _localAiLastTranscript);
    }

    // =========================================================================
    //  WAKE-PHRASE LISTENER & GLOBAL VOICE HOTKEY
    // =========================================================================

    private const int LocalAiVoiceHotkeyId = 90;

    public static readonly (string Name, uint Mods, uint Vk)[] VoiceHotkeys =
    [
        ("Ctrl+Alt+V", Native.MOD_CONTROL | Native.MOD_ALT, 0x56),
        ("Ctrl+Alt+H", Native.MOD_CONTROL | Native.MOD_ALT, 0x48),
        ("Alt+V", Native.MOD_ALT, 0x56),
        ("F9", 0u, 0x78),
    ];

    private bool RegisterVoiceHotkey()
    {
        if (_hwnd == IntPtr.Zero) return true;
        Native.UnregisterHotKey(_hwnd, LocalAiVoiceHotkeyId);
        var hk = VoiceHotkeys.FirstOrDefault(h => h.Name == _settings.LocalAiVoiceHotkey);
        if (hk.Name == null) return true;
        bool ok = Native.RegisterHotKey(_hwnd, LocalAiVoiceHotkeyId, hk.Mods | Native.MOD_NOREPEAT, hk.Vk);
        if (!ok) Log.Write($"{hk.Name} is taken by another program");
        return ok;
    }

    private void InitLocalAiWakeWord()
    {
        if (IsToolRun || Settings.Safe) return;
        _localAiWakeWord ??= new LocalWhisperWakeWordListener(_localWhisper);
        if (!_localAiWakeWordHooked)
        {
            _localAiWakeWordHooked = true;
            _localAiWakeWord.WakeWordDetected += (phrase, inlineCmd) =>
                Dispatcher.BeginInvoke(() => _ = OnLocalAiWakeWordDetectedAsync(phrase, inlineCmd));
            _localAiWakeWord.StatusChanged += status => Dispatcher.BeginInvoke(() =>
            {
                _localAiWakeWordError = status;
                if (!string.IsNullOrWhiteSpace(status) && SelectedProvider == "local" && _localAiStatus != null && string.IsNullOrWhiteSpace(_localAiStatus.Text))
                    SetLocalAiStatus(status);
            });
        }
        _ = BootstrapWakeWordAsync();
    }

    private async Task BootstrapWakeWordAsync()
    {
        _localAiSpeaker.SetVolume(_settings.LocalAiVoiceVolume);
        _localAiSpeaker.SetVoice(_settings.LocalAiTtsVoice);
        _localWhisper.SetModel(_settings.LocalAiWhisperModel);
        if (_settings.LocalAiSpeakReplies && _settings.LocalAiTtsVoice != LocalPiperTtsEngine.WindowsVoiceId)
            _ = Task.Run(async () =>
            {
                try { await _localAiSpeaker.EnsureVoiceReadyAsync(_settings.LocalAiTtsVoice); }
                catch (Exception ex) { Log.Write("local piper prefetch: " + ex.GetType().Name + ": " + ex.Message); }
            });

        if (!ShouldRunLocalAiWakeWord) return;
        if (!_localWhisper.IsSelectedModelDownloaded)
            await EnsureBuiltInWhisperReadyAsync(showStatus: false);
        await SyncLocalAiWakeWordAsync(forceRestart: true);
    }

    private bool ShouldRunLocalAiWakeWord =>
        !IsToolRun &&
        !Settings.Safe &&
        !_shutDown &&
        _settings.LocalAiWakeWordEnabled &&
        !_localAiVoiceListening &&
        !_localAiRecording &&
        !_localAiSpeaker.IsSpeaking &&
        _voiceAssistant == null;

    private async Task PauseLocalAiWakeWordAsync()
    {
        if (_localAiWakeWord is { IsRunning: true })
            await _localAiWakeWord.StopAsync();
    }

    private async Task SyncLocalAiWakeWordAsync(bool forceRestart = false)
    {
        _localAiWakeWord ??= new LocalWhisperWakeWordListener(_localWhisper);
        if (!ShouldRunLocalAiWakeWord)
        {
            if (_localAiWakeWord.IsRunning)
                await _localAiWakeWord.StopAsync();
            return;
        }
        if (_localAiWakeWord.IsRunning && !forceRestart) return;
        await _localAiWakeWord.StartAsync(_settings.LocalAiWakePhrases);
    }

    private async Task OnLocalAiWakeWordDetectedAsync(string phrase, string inlineCommand)
    {
        if (_localAiVoiceListening || _localAiRecording || _localAiBusy || _voiceAssistant != null) return;
        await PauseLocalAiWakeWordAsync();
        ShowKeyPill("\uE720", L.T("Атолл слушает…"), string.IsNullOrWhiteSpace(inlineCommand) ? phrase : inlineCommand, Color.FromRgb(0x3A, 0x9B, 0xFF));
        ActivateLocalAiVoiceOverlay();
        if (!string.IsNullOrWhiteSpace(inlineCommand))
        {
            SetLocalAiStatus("Распознано: «" + inlineCommand + "»", shortVoiceBadge: "");
            await HandleLocalAiUserTurnAsync(inlineCommand, fromVoice: true);
            if (!_localAiSpeaker.IsSpeaking)
                _ = SyncLocalAiWakeWordAsync();
            return;
        }
        await StartLocalAiVoiceAfterPauseAsync();
    }

    private void TriggerLocalAiVoiceFromHotkey()
    {
        Log.Write("local AI voice hotkey triggered");
        if (_localAiVoiceListening)
        {
            _ = StopLocalAiVoiceAsync();
            return;
        }
        if (_localAiRecording)
        {
            SetLocalAiStatus("Сначала остановите запись звонка.");
            return;
        }
        ShowKeyPill("\uE720", L.T("Атолл слушает…"), _settings.LocalAiVoiceHotkey, Color.FromRgb(0x3A, 0x9B, 0xFF));
        ActivateLocalAiVoiceOverlay();
        ToggleLocalAiVoice();
    }

    private void ActivateLocalAiVoiceOverlay()
    {
        if (_hidden) ShowIsland();
        _settings.ChatProvider = "local";
        TabChat.IsChecked = true;
        _pinnedOpen = true;
        GrowWindow();
        if (_mode != Mode.Expanded) Expand();
        FillChatProviders();
        _chatProvidersLoading = true;
        ChatProviderBox.SelectedItem = ProviderOf("local");
        _chatProvidersLoading = false;
        ShowLocalAiChat();
        Activate();
        if (_hwnd != IntPtr.Zero) Native.SetForegroundWindow(_hwnd);
    }

    // =========================================================================
    //  COMMAND BAR HELPERS & SHUTDOWN
    // =========================================================================

    private void OpenLocalAiForScreenHelp()
    {
        _settings.ChatProvider = "local";
        _ = CaptureScreenForLocalAiAsync(pickRegion: false, autoSendPrompt: null);
    }

    private void OpenLocalAiVoiceFromCommand()
    {
        _settings.ChatProvider = "local";
        OpenTab(TabChat);
        ShowLocalAiChat();
        ToggleLocalAiVoice();
    }

    private void ToggleLocalAiCallFromCommand()
    {
        _settings.ChatProvider = "local";
        OpenTab(TabChat);
        ShowLocalAiChat();
        ToggleLocalAiRecording();
    }

    private void CleanupLocalAiMicOnly()
    {
        WaveIn? mic;
        WaveFileWriter? writer;
        string? path;
        lock (_localAiAudioLock)
        {
            mic = _localAiMicCapture;
            writer = _localAiMicWriter;
            path = _localAiMicPath;
            _localAiMicCapture = null;
            _localAiMicWriter = null;
            _localAiMicStopped = null;
            _localAiMicPath = null;
        }
        try { mic?.Dispose(); } catch { }
        try { writer?.Dispose(); } catch { }
        if (path != null) try { File.Delete(path); } catch { }
    }

    private void CleanupLocalAiCallCaptures(bool deleteFiles)
    {
        WasapiRecorder? cap;
        WaveIn? mic;
        StreamingMono16kWavWriter? writer;
        WaveFileWriter? micWriter;
        string? path;
        string? micPath;
        lock (_localAiAudioLock)
        {
            cap = _localAiCapture;
            mic = _localAiMicCapture;
            writer = _localAiWriter;
            micWriter = _localAiMicWriter;
            path = _localAiRecordingPath;
            micPath = _localAiMicPath;
            _localAiCapture = null;
            _localAiMicCapture = null;
            _localAiWriter = null;
            _localAiMicWriter = null;
            _localAiRecordingStopped = null;
            _localAiMicStopped = null;
            _localAiRecordingPath = null;
            _localAiMicPath = null;
        }
        try { cap?.Dispose(); } catch { }
        try { mic?.Dispose(); } catch { }
        try { writer?.Dispose(); } catch { }
        try { micWriter?.Dispose(); } catch { }
        if (deleteFiles)
        {
            if (path != null) try { File.Delete(path); } catch { }
            if (micPath != null) try { File.Delete(micPath); } catch { }
            _ = SyncLocalAiWakeWordAsync();
        }
    }

    private void ShutdownLocalAiAssistant()
    {
        _localAiCallTimer?.Stop();
        try { _localAiRequestCts?.Cancel(); } catch { }
        try { _localAiVoiceCts?.Cancel(); } catch { }
        _localAiWakeWord?.Dispose();
        _localWhisper.Dispose();
        _localAiSpeaker.Dispose();

        if (_localAiVoiceListening)
        {
            try { _localAiVoiceMic?.StopRecording(); } catch { }
            _localAiVoiceListening = false;
        }
        CleanupLocalAiVoiceCapture(deleteFile: true);

        if (_localAiRecording)
        {
            try { _localAiCapture?.StopRecording(); } catch { }
            try { _localAiMicCapture?.StopRecording(); } catch { }
            _localAiRecording = false;
        }
        CleanupLocalAiCallCaptures(deleteFiles: true);
    }
}
