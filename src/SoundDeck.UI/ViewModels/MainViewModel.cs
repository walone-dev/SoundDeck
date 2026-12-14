using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using SoundDeck.Audio.Apo;
using SoundDeck.Core.Interfaces;
using SoundDeck.Core.Models;
using SoundDeck.Hotkeys;
using SoundDeck.UI.Localization;
using SoundDeck.UI.Views;

namespace SoundDeck.UI.ViewModels
{
    public enum MainNavigationTab
    {
        SoundPad = 0,
        AudioSettings = 1,
        Hotkeys = 2
    }

    public class MainViewModel : ViewModelBase, IDisposable
    {
        private readonly ISettingsManager _settingsManager;
        private readonly ISoundLibraryService _libraryService;
        private readonly IAudioDeviceService _deviceService;
        private readonly IAudioEngine _audioEngine;
        private readonly IHotkeyManager _hotkeyManager;
        private readonly DispatcherTimer _meterTimer;
        private readonly DispatcherTimer _saveDebounceTimer;
        private readonly DispatcherTimer _latencyDebounceTimer;
        private readonly HashSet<SoundEntry> _pendingSoundSaves = new HashSet<SoundEntry>();
        private AppSettings _settings;
        private bool _pendingSettingsSave;
        private bool _hadActiveVoicesLastTick;
        private long _lastAppliedEngineStatusSeq;
        private double _primarySoundDuration;

        private MainNavigationTab _activeTab;
        private string _searchQuery;
        private string _newCategoryName;
        private SoundCategory _selectedCategory;
        private string _statusMessage;
        private bool _isPaused;
        private int _activeVoicesCount;
        private double _monitorPeak;
        private double _virtualPeak;
        private double _microphonePeak;
        private bool _isVirtualBusActive;
        private bool _isMonitorBusActive;
        private bool _isMicrophoneActive;
        private string _playbackTimeText;
        private double _playbackProgressRatio;
        private bool _isVirtualCableInstalled;
        private AudioDeviceInfo _selectedVirtualDevice;
        private AudioDeviceInfo _selectedMonitorDevice;
        private AudioDeviceInfo _selectedMicrophoneDevice;
        private bool _isUpdatingDevices;
        private bool _isUpdatingCategories;
        private string _stopAllHotkeyError;
        private string _muteMicHotkeyError;
        private string _toggleMicOutputHotkeyError;
        private bool _hasHotkeyConflicts;
        private string _hotkeyConflictSummary;

        // APO state (Soundpad-style direct microphone injection)
        private ApoMicrophoneStatus _apoStatus;
        private bool _isApoBusy;
        private bool _isApoLiveConnected;
        private int _apoSampleRate;
        private int _apoChannels;
        private int _apoActiveInstances;
        private int _apoChildStatus;
        private int _apoChildLastHr;
        private bool _isImporting;
        private readonly DispatcherTimer _searchDebounceTimer;
        private readonly DispatcherTimer _undoTimer;
        private SoundEntry _lastDeletedSound;
        private SoundCardViewModel _selectedSoundCard;
        private string _primarySoundTitle = string.Empty;
        private bool _isDragOverFiles;
        private bool _hasMissingFiles;
        private volatile bool _disposed;

        public ObservableCollection<SoundCategory> Categories { get; private set; }
        public ObservableCollection<SoundCategory> EditableCategories { get; private set; }
        public ObservableCollection<SoundCardViewModel> FilteredSounds { get; private set; }
        public ObservableCollection<SoundCardViewModel> AllHotkeySounds { get; private set; }
        public ObservableCollection<AudioDeviceInfo> RenderDevices { get; private set; }
        public ObservableCollection<AudioDeviceInfo> VirtualOutputChoices { get; private set; }
        public ObservableCollection<AudioDeviceInfo> MonitorOutputChoices { get; private set; }
        public ObservableCollection<AudioDeviceInfo> MicrophoneChoices { get; private set; }

        public ICommand SelectTabCommand { get; private set; }
        public ICommand AddCategoryCommand { get; private set; }
        public ICommand RenameCategoryCommand { get; private set; }
        public ICommand DeleteCategoryCommand { get; private set; }
        public ICommand AddSoundsDialogCommand { get; private set; }
        public ICommand PauseOrResumeCommand { get; private set; }
        public ICommand StopAllCommand { get; private set; }
        public ICommand PlayTestMonitorCommand { get; private set; }
        public ICommand PlayTestVirtualCommand { get; private set; }
        public ICommand RefreshDevicesCommand { get; private set; }
        public ICommand OpenVbCablePageCommand { get; private set; }
        public ICommand InstallApoCommand { get; private set; }
        public ICommand UninstallApoCommand { get; private set; }
        public ICommand AssignStopAllHotkeyCommand { get; private set; }
        public ICommand ClearStopAllHotkeyCommand { get; private set; }
        public ICommand AssignMuteMicHotkeyCommand { get; private set; }
        public ICommand ClearMuteMicHotkeyCommand { get; private set; }
        public ICommand AssignToggleMicOutputHotkeyCommand { get; private set; }
        public ICommand ClearToggleMicOutputHotkeyCommand { get; private set; }
        public ICommand ClearSearchCommand { get; private set; }
        public ICommand ToggleViewModeCommand { get; private set; }
        public ICommand UndoDeleteCommand { get; private set; }
        public ICommand RemoveMissingFilesCommand { get; private set; }
        public ICommand RenameSelectedSoundCommand { get; private set; }
        public ICommand RemoveSelectedSoundCommand { get; private set; }

        public MainViewModel(
            ISettingsManager settingsManager,
            ISoundLibraryService libraryService,
            IAudioDeviceService deviceService,
            IAudioEngine audioEngine,
            IHotkeyManager hotkeyManager)
        {
            _settingsManager = settingsManager;
            _libraryService = libraryService;
            _deviceService = deviceService;
            _audioEngine = audioEngine;
            _hotkeyManager = hotkeyManager;

            Categories = new ObservableCollection<SoundCategory>();
            EditableCategories = new ObservableCollection<SoundCategory>();
            FilteredSounds = new ObservableCollection<SoundCardViewModel>();
            AllHotkeySounds = new ObservableCollection<SoundCardViewModel>();
            RenderDevices = new ObservableCollection<AudioDeviceInfo>();
            VirtualOutputChoices = new ObservableCollection<AudioDeviceInfo>();
            MonitorOutputChoices = new ObservableCollection<AudioDeviceInfo>();
            MicrophoneChoices = new ObservableCollection<AudioDeviceInfo>();

            SelectTabCommand = new RelayCommand(p => { if (p is MainNavigationTab) ActiveTab = (MainNavigationTab)p; });
            AddCategoryCommand = new RelayCommand(_ => CreateCategoryFromInput(), _ => !string.IsNullOrWhiteSpace(NewCategoryName));
            RenameCategoryCommand = new RelayCommand(
                p => RenameCategory(p as SoundCategory),
                p => { var c = p as SoundCategory; return c != null && c.Id != SoundCategory.AllCategoryId && c.Id != SoundCategory.FavoritesCategoryId; });
            DeleteCategoryCommand = new RelayCommand(
                p => DeleteCategory(p as SoundCategory),
                p => { var c = p as SoundCategory; return c != null && c.Id != SoundCategory.AllCategoryId && c.Id != SoundCategory.FavoritesCategoryId && c.Id != SoundCategory.DefaultCategoryId; });
            AddSoundsDialogCommand = new RelayCommand(_ => OpenAddSoundsDialog());
            PauseOrResumeCommand = new RelayCommand(_ => _audioEngine.PauseOrResumeAll(), _ => ActiveVoicesCount > 0);
            StopAllCommand = new RelayCommand(_ => _audioEngine.StopAll());
            PlayTestMonitorCommand = new RelayCommand(_ => _audioEngine.PlayTestTone(false, true));
            PlayTestVirtualCommand = new RelayCommand(_ => _audioEngine.PlayTestTone(true, false));
            RefreshDevicesCommand = new RelayCommand(_ => RefreshDevicesAndReapply());
            OpenVbCablePageCommand = new RelayCommand(_ => OpenVbCableWebsite());
            InstallApoCommand = new RelayCommand(_ => InstallApoOnSelectedMicrophone(), _ => !IsApoBusy);
            UninstallApoCommand = new RelayCommand(_ => UninstallApoFromSelectedMicrophone(), _ => !IsApoBusy && IsApoInstalledOnSelectedMic);
            AssignStopAllHotkeyCommand = new RelayCommand(_ => AssignStopAllHotkey());
            ClearStopAllHotkeyCommand = new RelayCommand(_ => ClearStopAllHotkey(), _ => HasStopAllHotkey);
            AssignMuteMicHotkeyCommand = new RelayCommand(_ => AssignMuteMicHotkey());
            ClearMuteMicHotkeyCommand = new RelayCommand(_ => ClearMuteMicHotkey(), _ => HasMuteMicHotkey);
            AssignToggleMicOutputHotkeyCommand = new RelayCommand(_ => AssignToggleMicOutputHotkey());
            ClearToggleMicOutputHotkeyCommand = new RelayCommand(_ => ClearToggleMicOutputHotkey(), _ => HasToggleMicOutputHotkey);
            ClearSearchCommand = new RelayCommand(_ => SearchQuery = string.Empty);
            ToggleViewModeCommand = new RelayCommand(_ => UseCompactListView = !UseCompactListView);
            UndoDeleteCommand = new RelayCommand(_ => UndoLastDelete(), _ => CanUndoDelete);
            RemoveMissingFilesCommand = new RelayCommand(_ => RemoveAllMissingFiles(), _ => HasMissingFiles);
            RenameSelectedSoundCommand = new RelayCommand(_ => { if (SelectedSoundCard != null) OnRenameCard(SelectedSoundCard); }, _ => SelectedSoundCard != null);
            RemoveSelectedSoundCommand = new RelayCommand(_ => { if (SelectedSoundCard != null) OnRemoveCard(SelectedSoundCard); }, _ => SelectedSoundCard != null);
            CycleLanguageCommand = new RelayCommand(_ => CycleUiLanguage());

            _saveDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _saveDebounceTimer.Tick += OnSaveDebounceTick;

            _latencyDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
            _latencyDebounceTimer.Tick += OnLatencyDebounceTick;

            _searchDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            _searchDebounceTimer.Tick += OnSearchDebounceTick;

            _undoTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
            _undoTimer.Tick += OnUndoTimerTick;

            _settings = _settingsManager.Load();
            _settings.Routing.MasterVolume = 1.0f; // Keep 1:1 dB calibration since Master slider was replaced by Headphones
            Loc.ApplyLanguage(_settings.UiLanguage);
            _libraryService.Load();

            _audioEngine.StateChanged += OnAudioStateChanged;
            _audioEngine.EngineError += OnAudioEngineError;
            _deviceService.DevicesChanged += OnDevicesChanged;
            _hotkeyManager.HotkeyTriggered += OnGlobalHotkeyTriggered;
            _hotkeyManager.HotkeyReleased += OnGlobalHotkeyReleased;
            _hotkeyManager.StopAllTriggered += OnGlobalStopAllTriggered;
            _hotkeyManager.MuteMicTriggered += OnGlobalMuteMicTriggered;
            _hotkeyManager.ToggleMicOutputTriggered += OnGlobalToggleMicOutputTriggered;

            RefreshAudioDevices();
            RefreshApoStatus();
            _audioEngine.ApplyRoutingSettings(_settings.Routing);

            RefreshCategories();
            RefreshSounds();
            PlaybackTimeText = "00:00 / 00:00";

            if (IsDirectApoMode)
            {
                StatusMessage = IsApoInstalledOnSelectedMic
                    ? "Режим прямого вывода в микрофон (APO) готов."
                    : "Выберите микрофон во вкладке «Аудио и Микрофон» и нажмите «Установить на микрофон».";
            }
            else
            {
                StatusMessage = _isVirtualCableInstalled
                    ? "VB-CABLE обнаружен. Маршрутизация Discord готова."
                    : "Локальное воспроизведение готово. Для передачи в Discord установите APO или VB-CABLE.";
            }

            _meterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            _meterTimer.Tick += OnMeterTick;
            _meterTimer.Start();
        }

        // --- Navigation ---
        public MainNavigationTab ActiveTab
        {
            get { return _activeTab; }
            set
            {
                if (SetProperty(ref _activeTab, value, "ActiveTab"))
                {
                    OnPropertyChanged("IsSoundPadTab");
                    OnPropertyChanged("IsAudioSettingsTab");
                    OnPropertyChanged("IsHotkeysTab");
                    if (value == MainNavigationTab.AudioSettings)
                    {
                        RefreshApoStatus();
                    }
                }
            }
        }

        public bool IsSoundPadTab
        {
            get { return _activeTab == MainNavigationTab.SoundPad; }
            set { if (value) ActiveTab = MainNavigationTab.SoundPad; }
        }

        public bool IsAudioSettingsTab
        {
            get { return _activeTab == MainNavigationTab.AudioSettings; }
            set { if (value) ActiveTab = MainNavigationTab.AudioSettings; }
        }

        public bool IsHotkeysTab
        {
            get { return _activeTab == MainNavigationTab.Hotkeys; }
            set { if (value) ActiveTab = MainNavigationTab.Hotkeys; }
        }

        // --- Output Mode (Direct APO vs VB-CABLE) ---
        public bool IsDirectApoMode
        {
            get { return _settings.Routing.OutputMode == AudioOutputMode.DirectMicrophoneApo; }
            set
            {
                if (value && _settings.Routing.OutputMode != AudioOutputMode.DirectMicrophoneApo)
                {
                    _settings.Routing.OutputMode = AudioOutputMode.DirectMicrophoneApo;
                    NotifyOutputModeChanged();
                }
            }
        }

        public bool IsVirtualCableMode
        {
            get { return _settings.Routing.OutputMode == AudioOutputMode.VirtualCable; }
            set
            {
                if (value && _settings.Routing.OutputMode != AudioOutputMode.VirtualCable)
                {
                    _settings.Routing.OutputMode = AudioOutputMode.VirtualCable;
                    NotifyOutputModeChanged();
                }
            }
        }

        private void NotifyOutputModeChanged()
        {
            OnPropertyChanged("IsDirectApoMode");
            OnPropertyChanged("IsVirtualCableMode");
            OnPropertyChanged("MicOutputToggleLabel");
            OnPropertyChanged("ApoStatusPillText");
            RefreshApoStatus();
            _audioEngine.ApplyRoutingSettings(_settings.Routing);
            ScheduleSettingsSave();
        }

        public string MicOutputToggleLabel
        {
            get { return IsDirectApoMode ? "В микрофон (APO)" : "В Discord (VB-CABLE)"; }
        }

        public int ApoHookModeIndex
        {
            get { return (int)_settings.Routing.ApoHookMode; }
            set
            {
                var mode = (ApoHookMode)Math.Max(0, Math.Min(3, value));
                if (_settings.Routing.ApoHookMode != mode)
                {
                    _settings.Routing.ApoHookMode = mode;
                    OnPropertyChanged("ApoHookModeIndex");
                    OnPropertyChanged("ApoHookModeChangeHintVisible");
                    ScheduleSettingsSave();
                }
            }
        }

        public bool ApoHookModeChangeHintVisible
        {
            get
            {
                if (!IsApoInstalledOnSelectedMic || _apoStatus == null || string.IsNullOrEmpty(_apoStatus.InstalledMode))
                {
                    return false;
                }
                string inst = _apoStatus.InstalledMode;
                // When SoundDeck auto-selected LFX Child Wrapper to stack after Equalizer APO / UniteFx, don't nag user to reinstall
                if (inst.IndexOf("встроенная цепочка", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return false;
                }
                switch (_settings.Routing.ApoHookMode)
                {
                    case ApoHookMode.EndpointEfx: return !inst.StartsWith("EFX", StringComparison.OrdinalIgnoreCase) && !inst.StartsWith("Composite EFX", StringComparison.OrdinalIgnoreCase);
                    case ApoHookMode.CompositeEndpointEfx: return !inst.StartsWith("Composite EFX", StringComparison.OrdinalIgnoreCase);
                    case ApoHookMode.StreamSfx: return inst.IndexOf("SFX", StringComparison.OrdinalIgnoreCase) < 0;
                    case ApoHookMode.LegacyLfx: return inst.IndexOf("LFX", StringComparison.OrdinalIgnoreCase) < 0;
                    default: return false;
                }
            }
        }

        public bool IsApoBusy
        {
            get { return _isApoBusy; }
            private set
            {
                if (SetProperty(ref _isApoBusy, value, "IsApoBusy"))
                {
                    CommandManager.InvalidateRequerySuggested();
                }
            }
        }

        public bool IsApoInstalledOnSelectedMic
        {
            get { return _apoStatus != null && _apoStatus.IsInstalledOnMicrophone && _apoStatus.IsComRegistered; }
        }

        public bool IsApoMissingOnSelectedMic
        {
            get { return !IsApoInstalledOnSelectedMic; }
        }

        public bool IsApoLiveConnected
        {
            get { return _isApoLiveConnected; }
            private set
            {
                if (SetProperty(ref _isApoLiveConnected, value, "IsApoLiveConnected"))
                {
                    OnPropertyChanged("ApoLiveStatusText");
                }
            }
        }

        public string ApoStatusBannerTitle
        {
            get
            {
                if (IsApoInstalledOnSelectedMic)
                {
                    return _isApoLiveConnected
                        ? string.Format("APO активен в микрофоне ({0} Гц, {1} кан.)", _apoSampleRate, _apoChannels)
                        : "SoundDeck APO установлен на микрофон (ожидает Discord / игру)";
                }
                return "SoundDeck APO не установлен на выбранный микрофон";
            }
        }

        public string ApoStatusDetails
        {
            get { return _apoStatus != null ? _apoStatus.SummaryText : string.Empty; }
        }

        public string ApoLiveStatusText
        {
            get
            {
                if (!IsApoInstalledOnSelectedMic) return "Не установлен";
                if (_isApoLiveConnected)
                {
                    string childInfo = string.Empty;
                    if (_apoChildStatus == 9) childInfo = ", Child APO: активен";
                    else if (_apoChildStatus == 7) childInfo = ", Child APO: готов";
                    else if (_apoChildStatus >= 4 && _apoChildStatus <= 8) childInfo = string.Format(", Child APO ошибка #{0} (0x{1:X8})", _apoChildStatus, _apoChildLastHr);
                    return string.Format("Активен ({0} Гц, {1} кан., клиентов: {2}{3})", _apoSampleRate, _apoChannels, _apoActiveInstances, childInfo);
                }
                return "Готов (включится автоматически, как только Discord/игра откроет микрофон)";
            }
        }

        // --- Playback Mode & Tray ---
        public int PlaybackModeIndex
        {
            get { return (int)_settings.Routing.PlaybackMode; }
            set
            {
                var mode = (SoundPlaybackMode)Math.Max(0, Math.Min(2, value));
                if (_settings.Routing.PlaybackMode != mode)
                {
                    _settings.Routing.PlaybackMode = mode;
                    OnPropertyChanged("PlaybackModeIndex");
                    _audioEngine.ApplyRoutingSettings(_settings.Routing);
                    ScheduleSettingsSave();
                }
            }
        }

        public bool SingleSoundOnly
        {
            get { return _settings.Routing.SingleSoundOnly; }
            set
            {
                if (_settings.Routing.SingleSoundOnly != value)
                {
                    _settings.Routing.SingleSoundOnly = value;
                    // Overlap (polyphony) is contradictory with SingleSoundOnly — switch cleanly to Restart
                    if (value && _settings.Routing.PlaybackMode == SoundPlaybackMode.Overlap)
                    {
                        _settings.Routing.PlaybackMode = SoundPlaybackMode.Restart;
                        OnPropertyChanged("PlaybackModeIndex");
                    }
                    OnPropertyChanged("SingleSoundOnly");
                    _audioEngine.ApplyRoutingSettings(_settings.Routing);
                    ScheduleSettingsSave();
                }
            }
        }

        public bool MinimizeToTrayOnClose
        {
            get { return _settings.MinimizeToTrayOnClose; }
            set
            {
                if (_settings.MinimizeToTrayOnClose != value)
                {
                    _settings.MinimizeToTrayOnClose = value;
                    OnPropertyChanged("MinimizeToTrayOnClose");
                    ScheduleSettingsSave();
                }
            }
        }

        public bool StartWithWindows
        {
            get { return _settings.StartWithWindows; }
            set
            {
                if (_settings.StartWithWindows != value)
                {
                    _settings.StartWithWindows = value;
                    ApplyWindowsAutostartRegistry();
                    OnPropertyChanged("StartWithWindows");
                    ScheduleSettingsSave();
                }
            }
        }

        public bool StartMinimizedToTray
        {
            get { return _settings.StartMinimizedToTray; }
            set
            {
                if (_settings.StartMinimizedToTray != value)
                {
                    _settings.StartMinimizedToTray = value;
                    if (_settings.StartWithWindows)
                    {
                        ApplyWindowsAutostartRegistry();
                    }
                    OnPropertyChanged("StartMinimizedToTray");
                    ScheduleSettingsSave();
                }
            }
        }

        public bool HasShownTrayMinimizeBalloon
        {
            get { return _settings.HasShownTrayMinimizeBalloon; }
            set
            {
                if (_settings.HasShownTrayMinimizeBalloon != value)
                {
                    _settings.HasShownTrayMinimizeBalloon = value;
                    ScheduleSettingsSave();
                }
            }
        }

        public bool AutoNormalizeOnImport
        {
            get { return _settings.AutoNormalizeOnImport; }
            set
            {
                if (_settings.AutoNormalizeOnImport != value)
                {
                    _settings.AutoNormalizeOnImport = value;
                    OnPropertyChanged("AutoNormalizeOnImport");
                    ScheduleSettingsSave();
                }
            }
        }

        public bool UseCompactListView
        {
            get { return _settings.UseCompactListView; }
            set
            {
                if (_settings.UseCompactListView != value)
                {
                    _settings.UseCompactListView = value;
                    OnPropertyChanged("UseCompactListView");
                    OnPropertyChanged("IsTileView");
                    OnPropertyChanged("ViewModeToggleLabel");
                    ScheduleSettingsSave();
                }
            }
        }

        public bool IsTileView
        {
            get { return !_settings.UseCompactListView; }
        }

        public string ViewModeToggleLabel
        {
            get { return _settings.UseCompactListView ? Loc.Get("Str_View_Tiles") : Loc.Get("Str_View_List"); }
        }

        public ICommand CycleLanguageCommand { get; private set; }

        public int UiLanguageIndex
        {
            get
            {
                string c = AppSettings.NormalizeLanguageCode(_settings.UiLanguage);
                if (c == "en") return 1;
                if (c == "uk") return 2;
                return 0;
            }
            set
            {
                string next = value == 1 ? "en" : (value == 2 ? "uk" : "ru");
                if (!string.Equals(_settings.UiLanguage, next, StringComparison.OrdinalIgnoreCase))
                {
                    _settings.UiLanguage = next;
                    Loc.ApplyLanguage(next);
                    OnPropertyChanged("UiLanguageIndex");
                    OnPropertyChanged("UiLanguageShortLabel");
                    RefreshLocalizedProperties();
                    ScheduleSettingsSave();
                }
            }
        }

        public string UiLanguageShortLabel
        {
            get
            {
                string c = AppSettings.NormalizeLanguageCode(_settings.UiLanguage);
                if (c == "en") return "EN";
                if (c == "uk") return "UA";
                return "RU";
            }
        }

        private void CycleUiLanguage()
        {
            UiLanguageIndex = (UiLanguageIndex + 1) % 3;
        }

        private void RefreshLocalizedProperties()
        {
            RefreshCategories();
            OnPropertyChanged("ViewModeToggleLabel");
            OnPropertyChanged("PauseButtonText");
            OnPropertyChanged("ActiveVoicesLabel");
            OnPropertyChanged("DropOverlayText");
            OnPropertyChanged("ApoStatusPillText");
            OnPropertyChanged("TargetLoudnessShortText");
            OnPropertyChanged("TargetLoudnessDbText");
            OnPropertyChanged("BufferLatencyText");
            OnPropertyChanged("MicrophoneNoiseGateText");
            OnPropertyChanged("UndoDeleteLabel");
            for (int i = 0; i < FilteredSounds.Count; i++)
            {
                FilteredSounds[i].RefreshLocalizedText();
            }
            for (int i = 0; i < AllHotkeySounds.Count; i++)
            {
                AllHotkeySounds[i].RefreshLocalizedText();
            }
        }

        public bool IsDragOverFiles
        {
            get { return _isDragOverFiles; }
            set { SetProperty(ref _isDragOverFiles, value, "IsDragOverFiles"); }
        }

        public string DropOverlayText
        {
            get
            {
                string catName = (_selectedCategory != null && !string.IsNullOrWhiteSpace(_selectedCategory.Name))
                    ? _selectedCategory.Name : Loc.Get("Str_Cat_Default");
                return Loc.Format("Str_Drop_SubtitleFmt", catName);
            }
        }

        public SoundCardViewModel SelectedSoundCard
        {
            get { return _selectedSoundCard; }
            set
            {
                SoundCardViewModel prev = _selectedSoundCard;
                if (SetProperty(ref _selectedSoundCard, value, "SelectedSoundCard"))
                {
                    if (prev != null) prev.IsSelected = false;
                    if (value != null) value.IsSelected = true;
                    CommandManager.InvalidateRequerySuggested();
                }
            }
        }

        public bool HasMissingFiles
        {
            get { return _hasMissingFiles; }
            private set
            {
                if (SetProperty(ref _hasMissingFiles, value, "HasMissingFiles"))
                {
                    CommandManager.InvalidateRequerySuggested();
                }
            }
        }

        public bool CanUndoDelete
        {
            get { return _lastDeletedSound != null; }
        }

        public string UndoDeleteLabel
        {
            get
            {
                return _lastDeletedSound != null
                    ? Loc.Format("Str_Deck_UndoFmt", _lastDeletedSound.Title)
                    : string.Empty;
            }
        }

        public string PrimarySoundTitle
        {
            get { return _primarySoundTitle ?? string.Empty; }
            private set
            {
                if (SetProperty(ref _primarySoundTitle, value, "PrimarySoundTitle"))
                {
                    OnPropertyChanged("HasPrimarySoundTitle");
                }
            }
        }

        public bool HasPrimarySoundTitle
        {
            get { return !string.IsNullOrEmpty(_primarySoundTitle); }
        }

        public string ApoStatusPillText
        {
            get
            {
                if (!IsDirectApoMode) return Loc.Get("Str_ApoPill_VbCable");
                if (!IsApoInstalledOnSelectedMic) return Loc.Get("Str_ApoPill_NotInstalled");
                return _isApoLiveConnected ? Loc.Get("Str_ApoPill_Active") : Loc.Get("Str_ApoPill_Waiting");
            }
        }

        // --- Library / Search ---
        public string SearchQuery
        {
            get { return _searchQuery; }
            set
            {
                if (SetProperty(ref _searchQuery, value, "SearchQuery"))
                {
                    OnPropertyChanged("HasSearchQuery");
                    _searchDebounceTimer.Stop();
                    _searchDebounceTimer.Start();
                }
            }
        }

        public bool HasSearchQuery
        {
            get { return !string.IsNullOrEmpty(_searchQuery); }
        }

        private void OnSearchDebounceTick(object sender, EventArgs e)
        {
            _searchDebounceTimer.Stop();
            RefreshFilteredSoundsOnly();
        }

        public string NewCategoryName
        {
            get { return _newCategoryName; }
            set
            {
                if (SetProperty(ref _newCategoryName, value, "NewCategoryName"))
                {
                    CommandManager.InvalidateRequerySuggested();
                }
            }
        }

        public SoundCategory SelectedCategory
        {
            get { return _selectedCategory; }
            set
            {
                if (_isUpdatingCategories)
                {
                    return;
                }
                if (SetProperty(ref _selectedCategory, value, "SelectedCategory"))
                {
                    if (value != null)
                    {
                        _settings.SelectedCategoryId = value.Id;
                        ScheduleSettingsSave();
                    }
                    OnPropertyChanged("DropOverlayText");
                    RefreshFilteredSoundsOnly();
                }
            }
        }

        // --- Volume & Routing ---
        public float MasterVolume
        {
            get { return _settings.Routing.MasterVolume; }
            set
            {
                float clamped = Math.Max(0f, Math.Min(2.0f, value));
                if (Math.Abs(_settings.Routing.MasterVolume - clamped) > 0.001f)
                {
                    _settings.Routing.MasterVolume = clamped;
                    OnPropertyChanged("MasterVolume");
                    OnPropertyChanged("MasterVolumeText");
                    _audioEngine.ApplyRoutingSettings(_settings.Routing);
                    ScheduleSettingsSave();
                }
            }
        }

        public string MasterVolumeText
        {
            get { return string.Format("{0}%", (int)Math.Round(_settings.Routing.MasterVolume * 100)); }
        }

        public bool EnableVirtualOutput
        {
            get { return _settings.Routing.EnableVirtualOutput; }
            set
            {
                if (_settings.Routing.EnableVirtualOutput != value)
                {
                    _settings.Routing.EnableVirtualOutput = value;
                    OnPropertyChanged("EnableVirtualOutput");
                    _audioEngine.ApplyRoutingSettings(_settings.Routing);
                    ScheduleSettingsSave();
                }
            }
        }

        public float VirtualOutputVolume
        {
            get { return _settings.Routing.VirtualOutputVolume; }
            set
            {
                float clamped = Math.Max(0f, Math.Min(2.0f, value));
                if (Math.Abs(_settings.Routing.VirtualOutputVolume - clamped) > 0.001f)
                {
                    _settings.Routing.VirtualOutputVolume = clamped;
                    OnPropertyChanged("VirtualOutputVolume");
                    OnPropertyChanged("VirtualOutputVolumeText");
                    _audioEngine.ApplyRoutingSettings(_settings.Routing);
                    ScheduleSettingsSave();
                }
            }
        }

        public string VirtualOutputVolumeText
        {
            get { return string.Format("{0}%", (int)Math.Round(_settings.Routing.VirtualOutputVolume * 100)); }
        }

        public AudioDeviceInfo SelectedVirtualDevice
        {
            get { return _selectedVirtualDevice; }
            set
            {
                if (SetProperty(ref _selectedVirtualDevice, value, "SelectedVirtualDevice") && !_isUpdatingDevices)
                {
                    _settings.Routing.VirtualOutputDeviceId = value != null ? value.Id : string.Empty;
                    _audioEngine.ApplyRoutingSettings(_settings.Routing);
                    ScheduleSettingsSave();
                }
            }
        }

        public bool IsVirtualCableInstalled
        {
            get { return _isVirtualCableInstalled; }
            private set
            {
                if (SetProperty(ref _isVirtualCableInstalled, value, "IsVirtualCableInstalled"))
                {
                    OnPropertyChanged("IsVirtualCableMissing");
                    OnPropertyChanged("VirtualCableBannerTitle");
                }
            }
        }

        public bool IsVirtualCableMissing
        {
            get { return !_isVirtualCableInstalled; }
        }

        public string VirtualCableBannerTitle
        {
            get
            {
                return _isVirtualCableInstalled
                    ? "VB-CABLE / виртуальное устройство обнаружено"
                    : "Виртуальный драйвер VB-CABLE не обнаружен на этом ПК";
            }
        }

        public double VirtualPeak
        {
            get { return _virtualPeak; }
            set { SetProperty(ref _virtualPeak, value, "VirtualPeak"); }
        }

        public bool IsVirtualBusActive
        {
            get { return _isVirtualBusActive; }
            set { SetProperty(ref _isVirtualBusActive, value, "IsVirtualBusActive"); }
        }

        public bool IsMonitorBusActive
        {
            get { return _isMonitorBusActive; }
            set { SetProperty(ref _isMonitorBusActive, value, "IsMonitorBusActive"); }
        }

        public bool EnableLocalMonitor
        {
            get { return _settings.Routing.EnableLocalMonitor; }
            set
            {
                if (_settings.Routing.EnableLocalMonitor != value)
                {
                    _settings.Routing.EnableLocalMonitor = value;
                    OnPropertyChanged("EnableLocalMonitor");
                    _audioEngine.ApplyRoutingSettings(_settings.Routing);
                    ScheduleSettingsSave();
                }
            }
        }

        public float LocalMonitorVolume
        {
            get { return _settings.Routing.LocalMonitorVolume; }
            set
            {
                float clamped = Math.Max(0f, Math.Min(2.0f, value));
                if (Math.Abs(_settings.Routing.LocalMonitorVolume - clamped) > 0.001f)
                {
                    _settings.Routing.LocalMonitorVolume = clamped;
                    OnPropertyChanged("LocalMonitorVolume");
                    OnPropertyChanged("LocalMonitorVolumeText");
                    _audioEngine.ApplyRoutingSettings(_settings.Routing);
                    ScheduleSettingsSave();
                }
            }
        }

        public string LocalMonitorVolumeText
        {
            get { return string.Format("{0}%", (int)Math.Round(_settings.Routing.LocalMonitorVolume * 100)); }
        }

        public AudioDeviceInfo SelectedMonitorDevice
        {
            get { return _selectedMonitorDevice; }
            set
            {
                if (SetProperty(ref _selectedMonitorDevice, value, "SelectedMonitorDevice") && !_isUpdatingDevices)
                {
                    _settings.Routing.MonitorOutputDeviceId = value != null ? value.Id : string.Empty;
                    _audioEngine.ApplyRoutingSettings(_settings.Routing);
                    ScheduleSettingsSave();
                }
            }
        }

        public AudioDeviceInfo SelectedMicrophoneDevice
        {
            get { return _selectedMicrophoneDevice; }
            set
            {
                if (SetProperty(ref _selectedMicrophoneDevice, value, "SelectedMicrophoneDevice") && !_isUpdatingDevices)
                {
                    _settings.Routing.MicrophoneDeviceId = value != null ? value.Id : string.Empty;
                    RefreshApoStatus();
                    _audioEngine.ApplyRoutingSettings(_settings.Routing);
                    ScheduleSettingsSave();
                }
            }
        }

        public bool EnableMicrophoneMix
        {
            get { return _settings.Routing.EnableMicrophoneMix; }
            set
            {
                if (_settings.Routing.EnableMicrophoneMix != value)
                {
                    _settings.Routing.EnableMicrophoneMix = value;
                    OnPropertyChanged("EnableMicrophoneMix");
                    _audioEngine.ApplyRoutingSettings(_settings.Routing);
                    ScheduleSettingsSave();
                }
            }
        }

        public bool MonitorOwnMicrophone
        {
            get { return _settings.Routing.MonitorOwnMicrophone; }
            set
            {
                if (_settings.Routing.MonitorOwnMicrophone != value)
                {
                    _settings.Routing.MonitorOwnMicrophone = value;
                    OnPropertyChanged("MonitorOwnMicrophone");
                    _audioEngine.ApplyRoutingSettings(_settings.Routing);
                    ScheduleSettingsSave();
                }
            }
        }

        public bool IsMicrophoneMuted
        {
            get { return _settings.Routing.IsMicrophoneMuted; }
            set
            {
                if (_settings.Routing.IsMicrophoneMuted != value)
                {
                    _settings.Routing.IsMicrophoneMuted = value;
                    OnPropertyChanged("IsMicrophoneMuted");
                    _audioEngine.ApplyRoutingSettings(_settings.Routing);
                    ScheduleSettingsSave();
                }
            }
        }

        public float MicrophoneVolume
        {
            get { return _settings.Routing.MicrophoneVolume; }
            set
            {
                float clamped = Math.Max(0f, Math.Min(2.0f, value));
                if (Math.Abs(_settings.Routing.MicrophoneVolume - clamped) > 0.001f)
                {
                    _settings.Routing.MicrophoneVolume = clamped;
                    OnPropertyChanged("MicrophoneVolume");
                    OnPropertyChanged("MicrophoneVolumeText");
                    _audioEngine.ApplyRoutingSettings(_settings.Routing);
                    ScheduleSettingsSave();
                }
            }
        }

        public string MicrophoneVolumeText
        {
            get { return string.Format("{0}%", (int)Math.Round(_settings.Routing.MicrophoneVolume * 100)); }
        }

        public float MicrophoneMonitorVolume
        {
            get { return _settings.Routing.MicrophoneMonitorVolume; }
            set
            {
                float clamped = Math.Max(0f, Math.Min(2.0f, value));
                if (Math.Abs(_settings.Routing.MicrophoneMonitorVolume - clamped) > 0.001f)
                {
                    _settings.Routing.MicrophoneMonitorVolume = clamped;
                    OnPropertyChanged("MicrophoneMonitorVolume");
                    OnPropertyChanged("MicrophoneMonitorVolumeText");
                    _audioEngine.ApplyRoutingSettings(_settings.Routing);
                    ScheduleSettingsSave();
                }
            }
        }

        public string MicrophoneMonitorVolumeText
        {
            get { return string.Format("{0}%", (int)Math.Round(_settings.Routing.MicrophoneMonitorVolume * 100)); }
        }

        public float MicrophoneNoiseGateDb
        {
            get { return _settings.Routing.MicrophoneNoiseGateDb; }
            set
            {
                float clamped = Math.Max(-60f, Math.Min(-10f, value));
                if (Math.Abs(_settings.Routing.MicrophoneNoiseGateDb - clamped) > 0.1f)
                {
                    _settings.Routing.MicrophoneNoiseGateDb = clamped;
                    OnPropertyChanged("MicrophoneNoiseGateDb");
                    OnPropertyChanged("MicrophoneNoiseGateText");
                    _audioEngine.ApplyRoutingSettings(_settings.Routing);
                    ScheduleSettingsSave();
                }
            }
        }

        public string MicrophoneNoiseGateText
        {
            get
            {
                return _settings.Routing.MicrophoneNoiseGateDb <= -59.5f
                    ? Loc.Get("Str_Unit_Off")
                    : string.Format("{0:0} {1}", _settings.Routing.MicrophoneNoiseGateDb, Loc.Get("Str_Unit_Db"));
            }
        }

        public int BufferLatencyMs
        {
            get { return _settings.Routing.BufferLatencyMs; }
            set
            {
                int clamped = Math.Max(10, Math.Min(60, value));
                if (_settings.Routing.BufferLatencyMs != clamped)
                {
                    _settings.Routing.BufferLatencyMs = clamped;
                    OnPropertyChanged("BufferLatencyMs");
                    OnPropertyChanged("BufferLatencyText");
                    // Debounce WASAPI bus restarts so dragging the slider never freezes the UI
                    if (_latencyDebounceTimer != null)
                    {
                        _latencyDebounceTimer.Stop();
                        _latencyDebounceTimer.Start();
                    }
                    else
                    {
                        _audioEngine.ApplyRoutingSettings(_settings.Routing);
                    }
                    ScheduleSettingsSave();
                }
            }
        }

        private void OnLatencyDebounceTick(object sender, EventArgs e)
        {
            _latencyDebounceTimer.Stop();
            if (!_disposed)
            {
                _audioEngine.ApplyRoutingSettings(_settings.Routing);
            }
        }

        public string BufferLatencyText
        {
            get { return string.Format("{0} {1}", _settings.Routing.BufferLatencyMs, Loc.Get("Str_Unit_Ms")); }
        }

        // --- Studio Mic Channels & Auto-Ducking (Stage C) ---
        public int MicChannelModeIndex
        {
            get { return (int)_settings.Routing.MicChannelMode; }
            set
            {
                var mode = (MicrophoneChannelMode)Math.Max(0, Math.Min(3, value));
                if (_settings.Routing.MicChannelMode != mode)
                {
                    _settings.Routing.MicChannelMode = mode;
                    OnPropertyChanged("MicChannelModeIndex");
                    _audioEngine.ApplyRoutingSettings(_settings.Routing);
                    ScheduleSettingsSave();
                }
            }
        }

        public bool AutoDuckMicWhilePlaying
        {
            get { return _settings.Routing.AutoDuckMicWhilePlaying; }
            set
            {
                if (_settings.Routing.AutoDuckMicWhilePlaying != value)
                {
                    _settings.Routing.AutoDuckMicWhilePlaying = value;
                    OnPropertyChanged("AutoDuckMicWhilePlaying");
                    _audioEngine.ApplyRoutingSettings(_settings.Routing);
                    ScheduleSettingsSave();
                }
            }
        }

        public float AutoDuckMicLevel
        {
            get { return _settings.Routing.AutoDuckMicLevel; }
            set
            {
                float clamped = Math.Max(0.0f, Math.Min(1.0f, value));
                if (Math.Abs(_settings.Routing.AutoDuckMicLevel - clamped) > 0.001f)
                {
                    _settings.Routing.AutoDuckMicLevel = clamped;
                    OnPropertyChanged("AutoDuckMicLevel");
                    OnPropertyChanged("AutoDuckMicLevelText");
                    _audioEngine.ApplyRoutingSettings(_settings.Routing);
                    ScheduleSettingsSave();
                }
            }
        }

        public string AutoDuckMicLevelText
        {
            get { return string.Format("{0}%", (int)Math.Round(_settings.Routing.AutoDuckMicLevel * 100)); }
        }

        public bool AutoDuckSoundsWhenSpeaking
        {
            get { return _settings.Routing.AutoDuckSoundsWhenSpeaking; }
            set
            {
                if (_settings.Routing.AutoDuckSoundsWhenSpeaking != value)
                {
                    _settings.Routing.AutoDuckSoundsWhenSpeaking = value;
                    OnPropertyChanged("AutoDuckSoundsWhenSpeaking");
                    _audioEngine.ApplyRoutingSettings(_settings.Routing);
                    ScheduleSettingsSave();
                }
            }
        }

        // --- Dynamic Target Loudness Matching (Soundpad-style dB target) ---
        public bool EnableAutoLoudnessMatch
        {
            get { return _settings.Routing.EnableAutoLoudnessMatch; }
            set
            {
                if (_settings.Routing.EnableAutoLoudnessMatch != value)
                {
                    _settings.Routing.EnableAutoLoudnessMatch = value;
                    OnPropertyChanged("EnableAutoLoudnessMatch");
                    _audioEngine.ApplyRoutingSettings(_settings.Routing);
                    ScheduleSettingsSave();
                }
            }
        }

        public float TargetLoudnessDb
        {
            get { return _settings.Routing.TargetLoudnessDb; }
            set
            {
                float clamped = (float)Math.Round(Math.Max(40.0f, Math.Min(110.0f, value)));
                if (Math.Abs(_settings.Routing.TargetLoudnessDb - clamped) > 0.05f)
                {
                    _settings.Routing.TargetLoudnessDb = clamped;
                    OnPropertyChanged("TargetLoudnessDb");
                    OnPropertyChanged("TargetLoudnessDbText");
                    OnPropertyChanged("TargetLoudnessShortText");
                    _audioEngine.ApplyRoutingSettings(_settings.Routing);
                    ScheduleSettingsSave();
                }
            }
        }

        public string TargetLoudnessShortText
        {
            get { return string.Format("{0:0} {1}", _settings.Routing.TargetLoudnessDb, Loc.Get("Str_Unit_Db")); }
        }

        public string TargetLoudnessDbText
        {
            get
            {
                int pct = (int)Math.Round(((_settings.Routing.TargetLoudnessDb - 40.0f) / 70.0f) * 100.0f);
                pct = Math.Max(0, Math.Min(100, pct));
                return string.Format("{0:0} {1} ({2}%)", _settings.Routing.TargetLoudnessDb, Loc.Get("Str_Unit_Db"), pct);
            }
        }

        // --- Pro Hotkey Mode & Special Hotkeys (Stage C) ---
        public bool UseLowLevelHooks
        {
            get { return _settings.UseLowLevelHooks; }
            set
            {
                if (_settings.UseLowLevelHooks != value)
                {
                    _settings.UseLowLevelHooks = value;
                    _hotkeyManager.SetUseLowLevelHooks(value);
                    ReRegisterAllHotkeys();
                    OnPropertyChanged("UseLowLevelHooks");
                    ScheduleSettingsSave();
                    StatusMessage = value
                        ? "Включён игровой режим клавиш (Low-Level Hook: без конфликтов, Hold-to-Play, кнопки мыши)."
                        : "Включён стандартный режим клавиш Windows (RegisterHotKey).";
                }
            }
        }

        public bool HasMuteMicHotkey
        {
            get { return _settings.MuteMicHotkey != null && !_settings.MuteMicHotkey.IsEmpty; }
        }

        public bool HasMuteMicHotkeyError
        {
            get { return !string.IsNullOrEmpty(_muteMicHotkeyError); }
        }

        public string MuteMicHotkeyDisplayText
        {
            get
            {
                return (_settings.MuteMicHotkey == null || _settings.MuteMicHotkey.IsEmpty)
                    ? "Не назначена"
                    : _settings.MuteMicHotkey.DisplayText;
            }
        }

        public string MuteMicHotkeyStatus
        {
            get
            {
                if (!string.IsNullOrEmpty(_muteMicHotkeyError)) return _muteMicHotkeyError;
                return HasMuteMicHotkey ? "Активна глобально" : "Не назначена";
            }
        }

        public bool HasToggleMicOutputHotkey
        {
            get { return _settings.ToggleMicOutputHotkey != null && !_settings.ToggleMicOutputHotkey.IsEmpty; }
        }

        public bool HasToggleMicOutputHotkeyError
        {
            get { return !string.IsNullOrEmpty(_toggleMicOutputHotkeyError); }
        }

        public string ToggleMicOutputHotkeyDisplayText
        {
            get
            {
                return (_settings.ToggleMicOutputHotkey == null || _settings.ToggleMicOutputHotkey.IsEmpty)
                    ? "Не назначена"
                    : _settings.ToggleMicOutputHotkey.DisplayText;
            }
        }

        public string ToggleMicOutputHotkeyStatus
        {
            get
            {
                if (!string.IsNullOrEmpty(_toggleMicOutputHotkeyError)) return _toggleMicOutputHotkeyError;
                return HasToggleMicOutputHotkey ? "Активна глобально" : "Не назначена";
            }
        }

        public double MicrophonePeak
        {
            get { return _microphonePeak; }
            set { SetProperty(ref _microphonePeak, value, "MicrophonePeak"); }
        }

        public bool IsMicrophoneActive
        {
            get { return _isMicrophoneActive; }
            set { SetProperty(ref _isMicrophoneActive, value, "IsMicrophoneActive"); }
        }

        public bool IsPaused
        {
            get { return _isPaused; }
            set
            {
                if (SetProperty(ref _isPaused, value, "IsPaused"))
                {
                    OnPropertyChanged("PauseButtonText");
                }
            }
        }

        public string PauseButtonText
        {
            get { return _isPaused ? Loc.Get("Str_Deck_Resume") : Loc.Get("Str_Deck_Pause"); }
        }

        public string ActiveVoicesLabel
        {
            get { return Loc.Format("Str_Deck_StreamsFmt", _activeVoicesCount); }
        }

        public int ActiveVoicesCount
        {
            get { return _activeVoicesCount; }
            set
            {
                bool wasZero = _activeVoicesCount == 0;
                if (SetProperty(ref _activeVoicesCount, value, "ActiveVoicesCount"))
                {
                    OnPropertyChanged("ActiveVoicesLabel");
                    if (wasZero != (value == 0))
                    {
                        CommandManager.InvalidateRequerySuggested();
                    }
                }
            }
        }

        public double MonitorPeak
        {
            get { return _monitorPeak; }
            set { SetProperty(ref _monitorPeak, value, "MonitorPeak"); }
        }

        public string PlaybackTimeText
        {
            get { return _playbackTimeText; }
            set { SetProperty(ref _playbackTimeText, value, "PlaybackTimeText"); }
        }

        public double PlaybackProgressRatio
        {
            get { return _playbackProgressRatio; }
            set { SetProperty(ref _playbackProgressRatio, value, "PlaybackProgressRatio"); }
        }

        public bool HasNoSounds
        {
            get { return FilteredSounds.Count == 0; }
        }

        public bool IsSearchEmptyState
        {
            get { return FilteredSounds.Count == 0 && !string.IsNullOrWhiteSpace(_searchQuery); }
        }

        public bool HasNoSoundsAtAll
        {
            get { return FilteredSounds.Count == 0 && string.IsNullOrWhiteSpace(_searchQuery); }
        }

        public bool HasNoHotkeySounds
        {
            get { return AllHotkeySounds.Count == 0; }
        }

        public string StatusMessage
        {
            get { return _statusMessage; }
            set { SetProperty(ref _statusMessage, value, "StatusMessage"); }
        }

        public double WindowWidth
        {
            get { return _settings.WindowWidth; }
            set { _settings.WindowWidth = value; }
        }

        public double WindowHeight
        {
            get { return _settings.WindowHeight; }
            set { _settings.WindowHeight = value; }
        }

        public double WindowLeft
        {
            get { return _settings.WindowLeft; }
            set { _settings.WindowLeft = value; }
        }

        public double WindowTop
        {
            get { return _settings.WindowTop; }
            set { _settings.WindowTop = value; }
        }

        public bool IsWindowMaximized
        {
            get { return _settings.IsWindowMaximized; }
            set { _settings.IsWindowMaximized = value; }
        }

        public bool HasStopAllHotkey
        {
            get { return _settings.StopAllHotkey != null && !_settings.StopAllHotkey.IsEmpty; }
        }

        public bool HasStopAllHotkeyError
        {
            get { return !string.IsNullOrEmpty(_stopAllHotkeyError); }
        }

        public string StopAllHotkeyDisplayText
        {
            get
            {
                if (_settings.StopAllHotkey == null || _settings.StopAllHotkey.IsEmpty)
                {
                    return "Не назначена";
                }
                return _settings.StopAllHotkey.DisplayText;
            }
        }

        public string StopAllButtonLabel
        {
            get
            {
                if (_settings.StopAllHotkey == null || _settings.StopAllHotkey.IsEmpty)
                {
                    return "Stop All";
                }
                return string.Format("Stop All ({0})", _settings.StopAllHotkey.DisplayText);
            }
        }

        public string StopAllHotkeyStatus
        {
            get
            {
                if (!string.IsNullOrEmpty(_stopAllHotkeyError))
                {
                    return _stopAllHotkeyError;
                }
                return (_settings.StopAllHotkey != null && !_settings.StopAllHotkey.IsEmpty)
                    ? "Активна глобально"
                    : "Не назначена";
            }
        }

        public bool HasHotkeyConflicts
        {
            get { return _hasHotkeyConflicts; }
            private set { SetProperty(ref _hasHotkeyConflicts, value, "HasHotkeyConflicts"); }
        }

        public string HotkeyConflictSummary
        {
            get { return _hotkeyConflictSummary ?? string.Empty; }
            private set { SetProperty(ref _hotkeyConflictSummary, value, "HotkeyConflictSummary"); }
        }

        // --- Public actions ---
        public void InitializeHotkeys(IntPtr windowHandle)
        {
            _hotkeyManager.SetUseLowLevelHooks(_settings.UseLowLevelHooks);
            _hotkeyManager.Initialize(windowHandle);
            ReRegisterAllHotkeys();
        }

        public void SaveSettings()
        {
            FlushPendingSaves();
            _settingsManager.Save(_settings);
        }

        public void SeekPrimaryRatio(double ratio)
        {
            if (_primarySoundDuration <= 0.0)
            {
                return;
            }
            double clamped = Math.Max(0.0, Math.Min(1.0, ratio));
            _audioEngine.SeekPrimary(clamped * _primarySoundDuration);
        }

        public void SetMeteringActive(bool active)
        {
            if (_meterTimer == null) return;
            if (active)
            {
                if (!_meterTimer.IsEnabled)
                {
                    _meterTimer.Start();
                }
            }
            else
            {
                if (_meterTimer.IsEnabled)
                {
                    _meterTimer.Stop();
                }
            }
        }

        public bool IsAnySupportedDropPath(string[] paths)
        {
            if (paths == null || paths.Length == 0)
            {
                return false;
            }
            for (int i = 0; i < paths.Length; i++)
            {
                string p = paths[i];
                if (string.IsNullOrWhiteSpace(p)) continue;
                try
                {
                    if (Directory.Exists(p) || _libraryService.IsSupportedAudioFile(p))
                    {
                        return true;
                    }
                }
                catch { }
            }
            return false;
        }

        public async void ImportFiles(IEnumerable<string> paths)
        {
            if (paths == null || _isImporting || _disposed)
            {
                return;
            }
            _isImporting = true;
            try
            {
                string targetCat = _selectedCategory != null ? _selectedCategory.Id : SoundCategory.DefaultCategoryId;
                List<string> inputPaths = paths.ToList();
                StatusMessage = "Импорт аудиофайлов...";

                var probed = await Task.Run(delegate
                {
                    var expanded = new List<string>();
                    foreach (string p in inputPaths)
                    {
                        if (Directory.Exists(p))
                        {
                            try
                            {
                                expanded.AddRange(Directory.EnumerateFiles(p, "*.*", SearchOption.AllDirectories));
                            }
                            catch { }
                        }
                        else if (File.Exists(p))
                        {
                            expanded.Add(p);
                        }
                    }

                    var validItems = new List<Tuple<string, double>>();
                    int skipped = 0;
                    foreach (string path in expanded)
                    {
                        if (!_libraryService.IsSupportedAudioFile(path))
                        {
                            skipped++;
                            continue;
                        }
                        try
                        {
                            double dur = _audioEngine.ProbeDurationSeconds(path);
                            validItems.Add(Tuple.Create(path, dur));
                        }
                        catch
                        {
                            skipped++;
                        }
                    }
                    return Tuple.Create(validItems, skipped);
                });

                if (_disposed) return;

                IList<SoundEntry> addedList = _libraryService.AddSoundsBatch(probed.Item1, targetCat);
                if (_settings.AutoNormalizeOnImport && !_settings.Routing.EnableAutoLoudnessMatch && addedList.Count > 0)
                {
                    await Task.Run(delegate
                    {
                        foreach (SoundEntry entry in addedList)
                        {
                            entry.NormalizationGain = _audioEngine.ComputeNormalizationGain(entry.FilePath);
                            _libraryService.UpdateSound(entry);
                        }
                    });
                }
                if (_disposed) return;

                int added = addedList.Count;
                int skippedCount = probed.Item2;

                RefreshCategories();
                RefreshSounds();
                if (added > 0)
                {
                    StatusMessage = skippedCount > 0
                        ? string.Format("Добавлено звуков: {0} (пропущено: {1}).", added, skippedCount)
                        : string.Format("Добавлено звуков: {0}.", added);
                }
                else if (skippedCount > 0)
                {
                    StatusMessage = "Поддерживаются аудиофайлы MP3, WAV, OGG, FLAC, M4A, AAC, WMA и OPUS.";
                }
            }
            catch (Exception ex)
            {
                if (!_disposed)
                {
                    StatusMessage = "Ошибка импорта файлов: " + ex.Message;
                }
            }
            finally
            {
                _isImporting = false;
            }
        }

        // --- APO Setup Actions ---
        private string ResolveTargetMicrophoneDeviceId()
        {
            string id = _settings.Routing.MicrophoneDeviceId;
            if (string.IsNullOrWhiteSpace(id))
            {
                id = _deviceService.GetDefaultDeviceId(AudioFlowDirection.Capture);
            }
            return id;
        }

        private void RefreshApoStatus()
        {
            string micId = ResolveTargetMicrophoneDeviceId();
            _apoStatus = ApoInstaller.InspectMicrophone(micId);
            OnPropertyChanged("IsApoInstalledOnSelectedMic");
            OnPropertyChanged("IsApoMissingOnSelectedMic");
            OnPropertyChanged("ApoStatusBannerTitle");
            OnPropertyChanged("ApoStatusDetails");
            OnPropertyChanged("ApoLiveStatusText");
            OnPropertyChanged("ApoStatusPillText");
            OnPropertyChanged("ApoHookModeChangeHintVisible");
            CommandManager.InvalidateRequerySuggested();
        }

        private async void InstallApoOnSelectedMicrophone()
        {
            if (_disposed || IsApoBusy) return;
            bool suspended = false;
            try
            {
                string micId = ResolveTargetMicrophoneDeviceId();
                if (string.IsNullOrWhiteSpace(micId))
                {
                    StatusMessage = "Микрофон не найден. Подключите физический микрофон и обновите список устройств.";
                    return;
                }

                IsApoBusy = true;
                StatusMessage = "Установка SoundDeck APO на микрофон (подтвердите запрос UAC)...";
                ApoHookMode hookMode = _settings.Routing.ApoHookMode;

                // Release Global\SoundDeck_ApoMix_v1 and WASAPI handles before Audiosrv restarts
                _audioEngine.SuspendForApoMaintenance();
                suspended = true;
                ApoOperationResult res = await Task.Run(() => ApoInstaller.RunElevatedInstall(micId, hookMode));

                if (!_disposed)
                {
                    StatusMessage = res.Message;
                }
            }
            catch (Exception ex)
            {
                if (!_disposed)
                {
                    StatusMessage = "Ошибка установки APO: " + ex.Message;
                }
            }
            finally
            {
                if (!_disposed)
                {
                    RefreshAudioDevices();
                    RefreshApoStatus();
                    if (suspended)
                    {
                        _audioEngine.ApplyRoutingSettings(_settings.Routing);
                        _audioEngine.ResumeAfterApoMaintenance();
                    }
                    IsApoBusy = false;
                }
            }
        }

        private async void UninstallApoFromSelectedMicrophone()
        {
            if (_disposed || IsApoBusy) return;
            bool suspended = false;
            try
            {
                string micId = ResolveTargetMicrophoneDeviceId();
                if (string.IsNullOrWhiteSpace(micId))
                {
                    return;
                }

                IsApoBusy = true;
                StatusMessage = "Удаление SoundDeck APO с микрофона (подтвердите запрос UAC)...";

                _audioEngine.SuspendForApoMaintenance();
                suspended = true;
                ApoOperationResult res = await Task.Run(() => ApoInstaller.RunElevatedUninstall(micId));

                if (!_disposed)
                {
                    StatusMessage = res.Message;
                }
            }
            catch (Exception ex)
            {
                if (!_disposed)
                {
                    StatusMessage = "Ошибка удаления APO: " + ex.Message;
                }
            }
            finally
            {
                if (!_disposed)
                {
                    RefreshAudioDevices();
                    RefreshApoStatus();
                    if (suspended)
                    {
                        _audioEngine.ApplyRoutingSettings(_settings.Routing);
                        _audioEngine.ResumeAfterApoMaintenance();
                    }
                    IsApoBusy = false;
                }
            }
        }

        // --- Library & Playback Handlers ---
        private void OpenAddSoundsDialog()
        {
            var dlg = new OpenFileDialog
            {
                Title = "Выберите аудиофайлы",
                Filter = "Аудиофайлы (*.mp3;*.wav;*.ogg;*.flac;*.m4a;*.aac;*.wma;*.opus)|*.mp3;*.wav;*.ogg;*.flac;*.m4a;*.aac;*.wma;*.opus|Все файлы (*.*)|*.*",
                Multiselect = true
            };
            if (dlg.ShowDialog() == true)
            {
                ImportFiles(dlg.FileNames);
            }
        }

        private void OnPlayOrStopCard(SoundCardViewModel card)
        {
            if (card == null)
            {
                return;
            }
            SelectedSoundCard = card;
            if (!File.Exists(card.FilePath))
            {
                card.FileMissing = true;
                StatusMessage = string.Format("Файл не найден: {0}", card.FilePath);
                return;
            }
            card.FileMissing = false;
            _audioEngine.PlaySoundAsync(card.Model);
        }

        private void OnPreviewLocalCard(SoundCardViewModel card)
        {
            if (card == null)
            {
                return;
            }
            SelectedSoundCard = card;
            if (!File.Exists(card.FilePath))
            {
                card.FileMissing = true;
                StatusMessage = string.Format("Файл не найден: {0}", card.FilePath);
                return;
            }
            card.FileMissing = false;
            _audioEngine.PlaySoundLocalPreviewAsync(card.Model);
        }

        private void OnStopCard(SoundCardViewModel card)
        {
            if (card != null)
            {
                _audioEngine.StopSound(card.Id);
            }
        }

        private void OnRemoveCard(SoundCardViewModel card)
        {
            if (card == null)
            {
                return;
            }
            _lastDeletedSound = card.Model.Clone();
            _undoTimer.Stop();
            _undoTimer.Start();
            OnPropertyChanged("CanUndoDelete");
            OnPropertyChanged("UndoDeleteLabel");
            CommandManager.InvalidateRequerySuggested();

            _audioEngine.StopSound(card.Id);
            _hotkeyManager.UnregisterSoundHotkey(card.Id);
            _libraryService.RemoveSound(card.Id);
            RefreshCategories();
            RefreshSounds();
            ReRegisterAllHotkeys();
            StatusMessage = string.Format("Удалён звук: {0} (можно отменить в течение 8 сек).", card.Title);
        }

        private void UndoLastDelete()
        {
            if (_lastDeletedSound == null)
            {
                return;
            }
            SoundEntry restore = _lastDeletedSound;
            _lastDeletedSound = null;
            _undoTimer.Stop();
            OnPropertyChanged("CanUndoDelete");
            OnPropertyChanged("UndoDeleteLabel");
            CommandManager.InvalidateRequerySuggested();

            if (_libraryService.RestoreSound(restore))
            {
                RefreshCategories();
                RefreshSounds();
                ReRegisterAllHotkeys();
                StatusMessage = string.Format("Восстановлен звук: {0}", restore.Title);
            }
        }

        private void OnUndoTimerTick(object sender, EventArgs e)
        {
            _undoTimer.Stop();
            _lastDeletedSound = null;
            OnPropertyChanged("CanUndoDelete");
            OnPropertyChanged("UndoDeleteLabel");
            CommandManager.InvalidateRequerySuggested();
        }

        private void OnCardChanged(SoundCardViewModel card)
        {
            if (card == null)
            {
                return;
            }
            _audioEngine.UpdateSoundVoiceParameters(card.Id, 1.0f, card.IsLoopEnabled);
            ScheduleSoundSave(card.Model);

            // Only refresh category counts if the Favorites count actually changed (never clear Categories while dragging a Slider!)
            SoundCategory favCat = Categories.FirstOrDefault(c => c.Id == SoundCategory.FavoritesCategoryId);
            if (favCat != null)
            {
                int actualFavs = _libraryService.GetSounds(SoundCategory.FavoritesCategoryId, null).Count;
                if (favCat.SoundCount != actualFavs)
                {
                    RefreshCategories();
                }
            }
            if (_selectedCategory != null && _selectedCategory.Id == SoundCategory.FavoritesCategoryId && !card.IsFavorite)
            {
                RefreshFilteredSoundsOnly();
            }
        }

        private async void OnRelinkFileCard(SoundCardViewModel card)
        {
            if (card == null || _disposed)
            {
                return;
            }
            var dlg = new OpenFileDialog
            {
                Title = "Укажите новое расположение файла для «" + card.Title + "»",
                Filter = "Аудиофайлы (*.mp3;*.wav;*.ogg;*.flac;*.m4a;*.aac;*.wma;*.opus)|*.mp3;*.wav;*.ogg;*.flac;*.m4a;*.aac;*.wma;*.opus|Все файлы (*.*)|*.*",
                Multiselect = false
            };
            if (dlg.ShowDialog() == true)
            {
                string oldPath = card.FilePath;
                string newPath = dlg.FileName;
                if (!_libraryService.IsSupportedAudioFile(newPath))
                {
                    StatusMessage = "Выбран неподдерживаемый формат файла (MP3, WAV, OGG, FLAC, M4A, AAC, WMA, OPUS).";
                    return;
                }
                StatusMessage = string.Format("Обновление файла для «{0}»...", card.Title);
                double dur = await Task.Run(() => _audioEngine.ProbeDurationSeconds(newPath));
                if (_disposed) return;

                CoverArtLoader.Invalidate(oldPath);
                CoverArtLoader.Invalidate(newPath);
                if (_libraryService.UpdateFilePath(card.Id, newPath, dur))
                {
                    RefreshSounds();
                    StatusMessage = string.Format("Путь к файлу «{0}» обновлён.", card.Title);
                }
                else
                {
                    StatusMessage = "Не удалось обновить путь к файлу.";
                }
            }
        }

        private void RemoveAllMissingFiles()
        {
            int removed = _libraryService.RemoveMissingFiles();
            if (removed > 0)
            {
                RefreshCategories();
                RefreshSounds();
                ReRegisterAllHotkeys();
                StatusMessage = string.Format("Удалено отсутствующих файлов: {0}.", removed);
            }
        }

        private async void OnNormalizeCard(SoundCardViewModel card)
        {
            if (card == null || _disposed) return;
            if (_settings.Routing.EnableAutoLoudnessMatch)
            {
                StatusMessage = string.Format("Активен автоподгон громкости ({0:0} дБ) — громкость «{1}» уже выравнивается автоматически.",
                    _settings.Routing.TargetLoudnessDb, card.Title);
                return;
            }
            try
            {
                StatusMessage = string.Format("Анализ громкости «{0}»...", card.Title);
                float gain = await Task.Run(() => _audioEngine.ComputeNormalizationGain(card.FilePath));
                if (_disposed) return;
                card.Model.NormalizationGain = gain;
                _libraryService.UpdateSound(card.Model);
                card.RefreshDspDisplay();
                StatusMessage = string.Format("Нормализация «{0}»: {1:0.00}x ({2:+0.0;-0.0} дБ).",
                    card.Title, gain, 20.0 * Math.Log10(gain));
            }
            catch (Exception ex)
            {
                if (!_disposed) StatusMessage = "Ошибка нормализации: " + ex.Message;
            }
        }

        private void OnOpenSoundSettingsCard(SoundCardViewModel card)
        {
            if (card == null) return;
            var dlg = new SoundSettingsDialog(card.Model, () => _audioEngine.ComputeNormalizationGain(card.FilePath), _settings.Routing.EnableAutoLoudnessMatch);
            dlg.Owner = System.Windows.Application.Current != null ? System.Windows.Application.Current.MainWindow : null;
            if (dlg.ShowDialog() == true)
            {
                card.Model.TrimStartSeconds = dlg.TrimStartSeconds;
                card.Model.TrimEndSeconds = dlg.TrimEndSeconds;
                card.Model.FadeInMs = dlg.FadeInMs;
                card.Model.FadeOutMs = dlg.FadeOutMs;
                card.Model.PlaybackRate = dlg.PlaybackRate;
                card.Model.NormalizationGain = dlg.NormalizationGain;
                card.Model.HoldToPlay = dlg.HoldToPlay;
                _libraryService.UpdateSound(card.Model);
                UpdateHoldToPlayTracking();
                card.RefreshDspDisplay();
                StatusMessage = string.Format("Параметры звука для «{0}» сохранены.", card.Title);
            }
        }

        public void MoveSoundByIdToCategory(string soundId, string categoryId)
        {
            if (string.IsNullOrWhiteSpace(soundId) || string.IsNullOrWhiteSpace(categoryId)) return;
            if (categoryId == SoundCategory.FavoritesCategoryId)
            {
                SoundEntry e = _libraryService.GetById(soundId);
                if (e != null && !e.IsFavorite)
                {
                    e.IsFavorite = true;
                    _libraryService.UpdateSound(e);
                    RefreshCategories();
                    RefreshSounds();
                    StatusMessage = string.Format("«{0}» добавлен в ★ Избранное.", e.Title);
                }
                return;
            }
            if (categoryId == SoundCategory.AllCategoryId) return;
            if (_libraryService.MoveSoundToCategory(soundId, categoryId))
            {
                RefreshCategories();
                RefreshSounds();
                SoundCategory cat = Categories.FirstOrDefault(c => c.Id == categoryId);
                StatusMessage = cat != null
                    ? string.Format("Звук перемещён в категорию «{0}».", cat.Name)
                    : "Звук перемещён.";
            }
        }

        public void ReorderSoundCards(string sourceSoundId, string targetSoundId)
        {
            if (_libraryService.ReorderSound(sourceSoundId, targetSoundId))
            {
                RefreshFilteredSoundsOnly();
            }
        }

        private void ApplyWindowsAutostartRegistry()
        {
            try
            {
                const string runKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
                using (Microsoft.Win32.RegistryKey key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(runKeyPath, true))
                {
                    if (key == null) return;
                    if (_settings.StartWithWindows)
                    {
                        string exePath = Process.GetCurrentProcess().MainModule.FileName;
                        string val = _settings.StartMinimizedToTray
                            ? string.Format("\"{0}\" --minimized", exePath)
                            : string.Format("\"{0}\"", exePath);
                        key.SetValue("SoundDeck", val, Microsoft.Win32.RegistryValueKind.String);
                    }
                    else
                    {
                        key.DeleteValue("SoundDeck", false);
                    }
                }
            }
            catch (Exception ex)
            {
                StatusMessage = "Не удалось обновить автозапуск Windows: " + ex.Message;
            }
        }

        private void OnRenameCard(SoundCardViewModel card)
        {
            if (card == null)
            {
                return;
            }
            var dlg = new TextPromptDialog("Переименовать звук", "Новое название для звука:", card.Title);
            dlg.Owner = System.Windows.Application.Current != null ? System.Windows.Application.Current.MainWindow : null;
            if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.ValueText))
            {
                if (_libraryService.RenameSound(card.Id, dlg.ValueText))
                {
                    RefreshSounds();
                    StatusMessage = string.Format("Звук переименован в «{0}».", dlg.ValueText);
                }
            }
        }

        private void OnMoveCardToCategory(SoundCardViewModel card, string categoryId)
        {
            if (card == null || string.IsNullOrWhiteSpace(categoryId))
            {
                return;
            }
            if (_libraryService.MoveSoundToCategory(card.Id, categoryId))
            {
                RefreshCategories();
                RefreshSounds();
                SoundCategory cat = Categories.FirstOrDefault(c => c.Id == categoryId);
                StatusMessage = cat != null
                    ? string.Format("«{0}» перемещён в категорию «{1}».", card.Title, cat.Name)
                    : "Звук перемещён в другую категорию.";
            }
        }

        private void OnOpenCardInExplorer(SoundCardViewModel card)
        {
            if (card == null || string.IsNullOrWhiteSpace(card.FilePath))
            {
                return;
            }
            try
            {
                if (File.Exists(card.FilePath))
                {
                    Process.Start("explorer.exe", string.Format("/select,\"{0}\"", card.FilePath));
                }
                else
                {
                    StatusMessage = "Файл отсутствует на диске: " + card.FilePath;
                }
            }
            catch (Exception ex)
            {
                StatusMessage = "Не удалось открыть Проводник: " + ex.Message;
            }
        }

        // --- Hotkeys (suspend while capturing!) ---
        private void OnAssignSoundHotkey(SoundCardViewModel card)
        {
            if (card == null)
            {
                return;
            }

            bool cleared = false;
            bool changed = false;
            _hotkeyManager.Suspend();
            try
            {
                var dlg = new HotkeyCaptureDialog(
                    "Горячая клавиша для: " + card.Title,
                    card.Model.Hotkey,
                    candidate => DescribeConflict(candidate, card.Id));
                dlg.Owner = System.Windows.Application.Current != null ? System.Windows.Application.Current.MainWindow : null;

                if (dlg.ShowDialog() != true)
                {
                    return;
                }

                changed = true;
                if (dlg.Cleared || dlg.ResultBinding == null || dlg.ResultBinding.IsEmpty)
                {
                    cleared = true;
                    card.Model.Hotkey = new HotkeyBinding();
                }
                else
                {
                    card.Model.Hotkey = dlg.ResultBinding;
                }
                _libraryService.UpdateSound(card.Model);
            }
            finally
            {
                _hotkeyManager.Resume();
            }

            if (!changed)
            {
                return;
            }

            // Re-register and refresh strictly AFTER Resume() so Win32 errors are accurately reflected in UI
            ReRegisterAllHotkeys();
            if (cleared)
            {
                StatusMessage = string.Format("Клавиша для «{0}» удалена.", card.Title);
                return;
            }

            IDictionary<string, string> errs = _hotkeyManager.GetRegistrationErrors();
            string err;
            if (errs.TryGetValue(card.Id, out err))
            {
                StatusMessage = string.Format("Предупреждение для «{0}»: {1}", card.Title, err);
            }
            else
            {
                StatusMessage = string.Format("Назначена клавиша {0} для «{1}».", card.Model.Hotkey.DisplayText, card.Title);
            }
        }

        private void OnClearSoundHotkey(SoundCardViewModel card)
        {
            if (card == null)
            {
                return;
            }
            card.Model.Hotkey = new HotkeyBinding();
            _libraryService.UpdateSound(card.Model);
            ReRegisterAllHotkeys();
            StatusMessage = string.Format("Горячая клавиша для «{0}» удалена.", card.Title);
        }

        private void AssignStopAllHotkey()
        {
            bool changed = false;
            _hotkeyManager.Suspend();
            try
            {
                var dlg = new HotkeyCaptureDialog(
                    "Глобальная клавиша Stop All",
                    _settings.StopAllHotkey,
                    candidate => DescribeConflict(candidate, GlobalHotkeyManager.StopAllOwnerId));
                dlg.Owner = System.Windows.Application.Current != null ? System.Windows.Application.Current.MainWindow : null;

                if (dlg.ShowDialog() != true)
                {
                    return;
                }

                changed = true;
                HotkeyBinding next = (dlg.Cleared || dlg.ResultBinding == null) ? new HotkeyBinding() : dlg.ResultBinding;
                _settings.StopAllHotkey = next;
                _settingsManager.Save(_settings);
            }
            finally
            {
                _hotkeyManager.Resume();
            }

            if (!changed)
            {
                return;
            }

            ReRegisterAllHotkeys();
            StatusMessage = string.IsNullOrEmpty(_stopAllHotkeyError)
                ? (_settings.StopAllHotkey.IsEmpty ? "Клавиша Stop All удалена." : string.Format("Назначена клавиша Stop All: {0}", _settings.StopAllHotkey.DisplayText))
                : _stopAllHotkeyError;
        }

        private void ClearStopAllHotkey()
        {
            _settings.StopAllHotkey = new HotkeyBinding();
            _settingsManager.Save(_settings);
            ReRegisterAllHotkeys();
            StatusMessage = "Горячая клавиша Stop All удалена.";
        }

        private void AssignMuteMicHotkey()
        {
            bool changed = false;
            _hotkeyManager.Suspend();
            try
            {
                var dlg = new HotkeyCaptureDialog(
                    "Глобальная клавиша Mute микрофона",
                    _settings.MuteMicHotkey,
                    candidate => DescribeConflict(candidate, GlobalHotkeyManager.MuteMicOwnerId));
                dlg.Owner = System.Windows.Application.Current != null ? System.Windows.Application.Current.MainWindow : null;

                if (dlg.ShowDialog() != true) return;

                changed = true;
                _settings.MuteMicHotkey = (dlg.Cleared || dlg.ResultBinding == null) ? new HotkeyBinding() : dlg.ResultBinding;
                _settingsManager.Save(_settings);
            }
            finally
            {
                _hotkeyManager.Resume();
            }

            if (!changed) return;
            ReRegisterAllHotkeys();
            StatusMessage = string.IsNullOrEmpty(_muteMicHotkeyError)
                ? (_settings.MuteMicHotkey.IsEmpty ? "Клавиша Mute микрофона удалена." : string.Format("Назначена клавиша Mute микрофона: {0}", _settings.MuteMicHotkey.DisplayText))
                : _muteMicHotkeyError;
        }

        private void ClearMuteMicHotkey()
        {
            _settings.MuteMicHotkey = new HotkeyBinding();
            _settingsManager.Save(_settings);
            ReRegisterAllHotkeys();
            StatusMessage = "Горячая клавиша Mute микрофона удалена.";
        }

        private void AssignToggleMicOutputHotkey()
        {
            bool changed = false;
            _hotkeyManager.Suspend();
            try
            {
                var dlg = new HotkeyCaptureDialog(
                    "Глобальная клавиша: Вкл/Выкл передачу звуков в микрофон",
                    _settings.ToggleMicOutputHotkey,
                    candidate => DescribeConflict(candidate, GlobalHotkeyManager.ToggleMicOutputOwnerId));
                dlg.Owner = System.Windows.Application.Current != null ? System.Windows.Application.Current.MainWindow : null;

                if (dlg.ShowDialog() != true) return;

                changed = true;
                _settings.ToggleMicOutputHotkey = (dlg.Cleared || dlg.ResultBinding == null) ? new HotkeyBinding() : dlg.ResultBinding;
                _settingsManager.Save(_settings);
            }
            finally
            {
                _hotkeyManager.Resume();
            }

            if (!changed) return;
            ReRegisterAllHotkeys();
            StatusMessage = string.IsNullOrEmpty(_toggleMicOutputHotkeyError)
                ? (_settings.ToggleMicOutputHotkey.IsEmpty ? "Клавиша переключения вывода удалена." : string.Format("Назначена клавиша вывода в микрофон: {0}", _settings.ToggleMicOutputHotkey.DisplayText))
                : _toggleMicOutputHotkeyError;
        }

        private void ClearToggleMicOutputHotkey()
        {
            _settings.ToggleMicOutputHotkey = new HotkeyBinding();
            _settingsManager.Save(_settings);
            ReRegisterAllHotkeys();
            StatusMessage = "Горячая клавиша вывода в микрофон удалена.";
        }

        private string DescribeConflict(HotkeyBinding candidate, string excludeOwnerId)
        {
            if (candidate == null || candidate.IsEmpty)
            {
                return null;
            }
            string ownerId = _hotkeyManager.FindConflictOwnerId(candidate, excludeOwnerId);
            if (ownerId == null)
            {
                return null;
            }
            if (ownerId == GlobalHotkeyManager.StopAllOwnerId)
            {
                return "Внимание: эта комбинация уже используется для Stop All!";
            }
            if (ownerId == GlobalHotkeyManager.MuteMicOwnerId)
            {
                return "Внимание: эта комбинация уже используется для Mute микрофона!";
            }
            if (ownerId == GlobalHotkeyManager.ToggleMicOutputOwnerId)
            {
                return "Внимание: эта комбинация уже используется для Вкл/Выкл вывода в микрофон!";
            }
            SoundEntry owner = _libraryService.GetById(ownerId);
            string ownerTitle = owner != null ? owner.Title : "другой звук";
            return string.Format("Конфликт: комбинация уже назначена звуку «{0}».", ownerTitle);
        }

        private void ReRegisterAllHotkeys()
        {
            _hotkeyManager.ClearAll();
            HotkeyRegistrationResult stopRes = _hotkeyManager.RegisterStopAllHotkey(_settings.StopAllHotkey);
            _stopAllHotkeyError = stopRes.Success ? string.Empty : stopRes.ConflictDescription;

            HotkeyRegistrationResult muteRes = _hotkeyManager.RegisterMuteMicHotkey(_settings.MuteMicHotkey);
            _muteMicHotkeyError = muteRes.Success ? string.Empty : muteRes.ConflictDescription;

            HotkeyRegistrationResult toggleRes = _hotkeyManager.RegisterToggleMicOutputHotkey(_settings.ToggleMicOutputHotkey);
            _toggleMicOutputHotkeyError = toggleRes.Success ? string.Empty : toggleRes.ConflictDescription;

            bool hasHoldToPlay = false;
            foreach (SoundEntry entry in _libraryService.GetSounds(SoundCategory.AllCategoryId, null))
            {
                if (entry.HoldToPlay && entry.Hotkey != null && !entry.Hotkey.IsEmpty)
                {
                    hasHoldToPlay = true;
                }
                if (entry.Hotkey != null && !entry.Hotkey.IsEmpty)
                {
                    _hotkeyManager.RegisterSoundHotkey(entry.Id, entry.Hotkey);
                }
            }
            _hotkeyManager.SetHoldToPlayTracking(hasHoldToPlay);
            RefreshSpecialHotkeyProperties();
            RefreshHotkeyStates();
        }

        private void UpdateHoldToPlayTracking()
        {
            bool hasHoldToPlay = false;
            foreach (SoundEntry entry in _libraryService.GetSounds(SoundCategory.AllCategoryId, null))
            {
                if (entry.HoldToPlay && entry.Hotkey != null && !entry.Hotkey.IsEmpty)
                {
                    hasHoldToPlay = true;
                    break;
                }
            }
            _hotkeyManager.SetHoldToPlayTracking(hasHoldToPlay);
        }

        private void RefreshSpecialHotkeyProperties()
        {
            OnPropertyChanged("StopAllHotkeyDisplayText");
            OnPropertyChanged("StopAllButtonLabel");
            OnPropertyChanged("StopAllHotkeyStatus");
            OnPropertyChanged("HasStopAllHotkey");
            OnPropertyChanged("HasStopAllHotkeyError");
            OnPropertyChanged("MuteMicHotkeyDisplayText");
            OnPropertyChanged("MuteMicHotkeyStatus");
            OnPropertyChanged("HasMuteMicHotkey");
            OnPropertyChanged("HasMuteMicHotkeyError");
            OnPropertyChanged("ToggleMicOutputHotkeyDisplayText");
            OnPropertyChanged("ToggleMicOutputHotkeyStatus");
            OnPropertyChanged("HasToggleMicOutputHotkey");
            OnPropertyChanged("HasToggleMicOutputHotkeyError");
            CommandManager.InvalidateRequerySuggested();
        }

        private void RefreshHotkeyStates()
        {
            IDictionary<string, string> errors = _hotkeyManager.GetRegistrationErrors();
            string stopErr;
            _stopAllHotkeyError = errors.TryGetValue(GlobalHotkeyManager.StopAllOwnerId, out stopErr) ? stopErr : string.Empty;
            string muteErr;
            _muteMicHotkeyError = errors.TryGetValue(GlobalHotkeyManager.MuteMicOwnerId, out muteErr) ? muteErr : string.Empty;
            string toggleErr;
            _toggleMicOutputHotkeyError = errors.TryGetValue(GlobalHotkeyManager.ToggleMicOutputOwnerId, out toggleErr) ? toggleErr : string.Empty;
            RefreshSpecialHotkeyProperties();

            for (int i = 0; i < FilteredSounds.Count; i++)
            {
                string err;
                errors.TryGetValue(FilteredSounds[i].Id, out err);
                FilteredSounds[i].RefreshHotkeyDisplay(err);
            }
            for (int i = 0; i < AllHotkeySounds.Count; i++)
            {
                string err;
                errors.TryGetValue(AllHotkeySounds[i].Id, out err);
                AllHotkeySounds[i].RefreshHotkeyDisplay(err);
            }

            HasHotkeyConflicts = errors.Count > 0;
            HotkeyConflictSummary = errors.Count > 0
                ? string.Format("Обнаружено конфликтов или недоступных клавиш: {0}. Измените конфликтующие комбинации.", errors.Count)
                : string.Empty;
        }

        private void OnGlobalHotkeyTriggered(object sender, string soundId)
        {
            SoundEntry entry = _libraryService.GetById(soundId);
            if (entry == null)
            {
                return;
            }
            if (!File.Exists(entry.FilePath))
            {
                for (int i = 0; i < FilteredSounds.Count; i++)
                {
                    if (FilteredSounds[i].Id == soundId) FilteredSounds[i].FileMissing = true;
                }
                StatusMessage = string.Format("Файл звука «{0}» не найден на диске.", entry.Title);
                return;
            }
            _audioEngine.PlaySoundAsync(entry);
        }

        private void OnGlobalHotkeyReleased(object sender, string soundId)
        {
            SoundEntry entry = _libraryService.GetById(soundId);
            if (entry != null && entry.HoldToPlay)
            {
                _audioEngine.StopSound(soundId);
            }
        }

        private void OnGlobalStopAllTriggered(object sender, EventArgs e)
        {
            _audioEngine.StopAll();
        }

        private void OnGlobalMuteMicTriggered(object sender, EventArgs e)
        {
            IsMicrophoneMuted = !IsMicrophoneMuted;
            StatusMessage = IsMicrophoneMuted ? "Микрофон заглушён (Mute)." : "Микрофон включён.";
        }

        private void OnGlobalToggleMicOutputTriggered(object sender, EventArgs e)
        {
            EnableVirtualOutput = !EnableVirtualOutput;
            StatusMessage = EnableVirtualOutput
                ? "Передача звуков в микрофон включена."
                : "Передача звуков в микрофон выключена.";
        }

        // --- Categories ---
        private void CreateCategoryFromInput()
        {
            if (string.IsNullOrWhiteSpace(NewCategoryName))
            {
                return;
            }
            try
            {
                SoundCategory created = _libraryService.CreateCategory(NewCategoryName);
                NewCategoryName = string.Empty;
                RefreshCategories();
                foreach (SoundCategory cat in Categories)
                {
                    if (cat.Id == created.Id)
                    {
                        SelectedCategory = cat;
                        break;
                    }
                }
                StatusMessage = string.Format("Создана категория: {0}", created.Name);
            }
            catch (Exception ex)
            {
                StatusMessage = ex.Message;
            }
        }

        private void RenameCategory(SoundCategory cat)
        {
            if (cat == null || cat.Id == SoundCategory.AllCategoryId)
            {
                return;
            }
            var dlg = new TextPromptDialog("Переименовать категорию", "Новое название категории:", cat.Name);
            dlg.Owner = System.Windows.Application.Current != null ? System.Windows.Application.Current.MainWindow : null;
            if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.ValueText))
            {
                if (_libraryService.RenameCategory(cat.Id, dlg.ValueText))
                {
                    RefreshCategories();
                    StatusMessage = string.Format("Категория переименована в «{0}».", dlg.ValueText);
                }
                else
                {
                    StatusMessage = "Не удалось переименовать категорию (возможно, имя уже занято).";
                }
            }
        }

        private void DeleteCategory(SoundCategory cat)
        {
            if (cat == null || cat.Id == SoundCategory.AllCategoryId || cat.Id == SoundCategory.DefaultCategoryId)
            {
                StatusMessage = "Системную категорию нельзя удалить.";
                return;
            }
            if (_libraryService.DeleteCategory(cat.Id))
            {
                RefreshCategories();
                RefreshSounds();
                StatusMessage = string.Format("Категория «{0}» удалена (звуки перенесены в «Основные»).", cat.Name);
            }
        }

        private void RefreshCategories()
        {
            _isUpdatingCategories = true;
            try
            {
                string targetId = _selectedCategory != null ? _selectedCategory.Id : _settings.SelectedCategoryId;
                Categories.Clear();
                EditableCategories.Clear();
                SoundCategory match = null;
                foreach (SoundCategory cat in _libraryService.GetCategories())
                {
                    if (cat.Id == SoundCategory.AllCategoryId) cat.Name = Loc.Get("Str_Cat_All");
                    else if (cat.Id == SoundCategory.FavoritesCategoryId) cat.Name = Loc.Get("Str_Cat_Favorites");
                    else if (cat.Id == SoundCategory.DefaultCategoryId && (cat.Name == "Основные" || cat.Name == "General" || cat.Name == "Основні"))
                    {
                        cat.Name = Loc.Get("Str_Cat_Default");
                    }
                    Categories.Add(cat);
                    if (cat.Id != SoundCategory.AllCategoryId && cat.Id != SoundCategory.FavoritesCategoryId)
                    {
                        EditableCategories.Add(cat);
                    }
                    if (cat.Id == targetId)
                    {
                        match = cat;
                    }
                }
                _selectedCategory = match ?? (Categories.Count > 0 ? Categories[0] : null);
                OnPropertyChanged("SelectedCategory");
                OnPropertyChanged("DropOverlayText");
            }
            finally
            {
                _isUpdatingCategories = false;
            }
        }

        private void RefreshSounds()
        {
            RefreshFilteredSoundsOnly();

            IDictionary<string, string> errors = _hotkeyManager.GetRegistrationErrors();
            AllHotkeySounds.Clear();
            bool anyMissing = false;
            int idx = 1;
            foreach (SoundEntry s in _libraryService.GetSounds(SoundCategory.AllCategoryId, null))
            {
                var card = CreateCardViewModel(s, errors, idx++, false);
                if (card.FileMissing) anyMissing = true;
                AllHotkeySounds.Add(card);
            }
            HasMissingFiles = anyMissing;
            OnPropertyChanged("HasNoHotkeySounds");
        }

        private void RefreshFilteredSoundsOnly()
        {
            string prevSelectedId = _selectedSoundCard != null ? _selectedSoundCard.Id : null;
            string catId = _selectedCategory != null ? _selectedCategory.Id : SoundCategory.AllCategoryId;
            IDictionary<string, string> errors = _hotkeyManager.GetRegistrationErrors();

            FilteredSounds.Clear();
            SoundCardViewModel matchedSelected = null;
            int idx = 1;
            foreach (SoundEntry s in _libraryService.GetSounds(catId, _searchQuery))
            {
                var card = CreateCardViewModel(s, errors, idx++, true);
                FilteredSounds.Add(card);
                if (prevSelectedId != null && string.Equals(card.Id, prevSelectedId, StringComparison.Ordinal))
                {
                    matchedSelected = card;
                }
            }
            SelectedSoundCard = matchedSelected;

            OnPropertyChanged("HasNoSounds");
            OnPropertyChanged("IsSearchEmptyState");
            OnPropertyChanged("HasNoSoundsAtAll");
        }

        private SoundCardViewModel CreateCardViewModel(SoundEntry s, IDictionary<string, string> errors, int rowIndex, bool loadCoverArt)
        {
            var card = new SoundCardViewModel(
                s,
                OnPlayOrStopCard,
                OnPreviewLocalCard,
                OnStopCard,
                OnRemoveCard,
                OnCardChanged,
                OnAssignSoundHotkey,
                OnClearSoundHotkey,
                OnRenameCard,
                OnMoveCardToCategory,
                OnOpenCardInExplorer,
                OnRelinkFileCard,
                OnNormalizeCard,
                OnOpenSoundSettingsCard,
                loadCoverArt)
            {
                RowIndex = rowIndex
            };
            string err;
            if (errors.TryGetValue(s.Id, out err))
            {
                card.RefreshHotkeyDisplay(err);
            }
            return card;
        }

        // --- Devices ---
        private void OnDevicesChanged(object sender, EventArgs e)
        {
            if (_disposed) return;
            var disp = System.Windows.Application.Current != null ? System.Windows.Application.Current.Dispatcher : null;
            if (disp == null)
            {
                return;
            }
            if (!disp.CheckAccess())
            {
                disp.BeginInvoke(new Action(RefreshDevicesAndReapply));
            }
            else
            {
                RefreshDevicesAndReapply();
            }
        }

        private void RefreshDevicesAndReapply()
        {
            if (_disposed) return;
            RefreshAudioDevices();
            RefreshApoStatus();
            _audioEngine.ApplyRoutingSettings(_settings.Routing);
            _audioEngine.RestartBusesForDeviceChange();
        }

        private void RefreshAudioDevices()
        {
            _isUpdatingDevices = true;
            try
            {
                IList<AudioDeviceInfo> renders = _deviceService.GetRenderDevices();
                IList<AudioDeviceInfo> captures = _deviceService.GetCaptureDevices();

                RenderDevices.Clear();
                VirtualOutputChoices.Clear();
                MonitorOutputChoices.Clear();
                MicrophoneChoices.Clear();

                VirtualOutputChoices.Add(new AudioDeviceInfo
                {
                    Id = string.Empty,
                    FriendlyName = "Не выбрано (отключено)",
                    Flow = AudioFlowDirection.Render,
                    IsOnline = false
                });

                MonitorOutputChoices.Add(new AudioDeviceInfo
                {
                    Id = string.Empty,
                    FriendlyName = "Системное устройство по умолчанию",
                    Flow = AudioFlowDirection.Render,
                    IsDefault = true
                });

                MicrophoneChoices.Add(new AudioDeviceInfo
                {
                    Id = string.Empty,
                    FriendlyName = "Микрофон по умолчанию в системе",
                    Flow = AudioFlowDirection.Capture,
                    IsDefault = true
                });

                AudioDeviceInfo bestVirtual = _deviceService.FindBestVirtualCableRenderDevice();
                IsVirtualCableInstalled = bestVirtual != null;

                foreach (AudioDeviceInfo dev in renders)
                {
                    RenderDevices.Add(dev);
                    VirtualOutputChoices.Add(dev);
                    if (!dev.IsVirtualCable)
                    {
                        MonitorOutputChoices.Add(dev);
                    }
                }

                foreach (AudioDeviceInfo mic in captures)
                {
                    if (!mic.IsVirtualCable)
                    {
                        MicrophoneChoices.Add(mic);
                    }
                }

                if (string.IsNullOrWhiteSpace(_settings.Routing.VirtualOutputDeviceId) && bestVirtual != null)
                {
                    _settings.Routing.VirtualOutputDeviceId = bestVirtual.Id;
                    ScheduleSettingsSave();
                }

                AudioDeviceInfo matchVirtual = VirtualOutputChoices.FirstOrDefault(
                    d => string.Equals(d.Id, _settings.Routing.VirtualOutputDeviceId, StringComparison.OrdinalIgnoreCase));
                _selectedVirtualDevice = matchVirtual ?? VirtualOutputChoices[0];
                OnPropertyChanged("SelectedVirtualDevice");

                AudioDeviceInfo matchMonitor = MonitorOutputChoices.FirstOrDefault(
                    d => string.Equals(d.Id, _settings.Routing.MonitorOutputDeviceId, StringComparison.OrdinalIgnoreCase));
                if (matchMonitor == null && !string.IsNullOrEmpty(_settings.Routing.MonitorOutputDeviceId))
                {
                    _settings.Routing.MonitorOutputDeviceId = string.Empty;
                    ScheduleSettingsSave();
                }
                _selectedMonitorDevice = matchMonitor ?? MonitorOutputChoices[0];
                OnPropertyChanged("SelectedMonitorDevice");

                AudioDeviceInfo matchMic = MicrophoneChoices.FirstOrDefault(
                    d => string.Equals(d.Id, _settings.Routing.MicrophoneDeviceId, StringComparison.OrdinalIgnoreCase));
                if (matchMic == null && !string.IsNullOrEmpty(_settings.Routing.MicrophoneDeviceId))
                {
                    _settings.Routing.MicrophoneDeviceId = string.Empty;
                    ScheduleSettingsSave();
                }
                _selectedMicrophoneDevice = matchMic ?? MicrophoneChoices[0];
                OnPropertyChanged("SelectedMicrophoneDevice");
            }
            finally
            {
                _isUpdatingDevices = false;
            }
        }

        private void OpenVbCableWebsite()
        {
            try
            {
                Process.Start(new ProcessStartInfo("https://vb-audio.com/Cable/") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                StatusMessage = "Не удалось открыть ссылку: " + ex.Message;
            }
        }

        // --- Debounced disk persistence ---
        private void ScheduleSettingsSave()
        {
            _pendingSettingsSave = true;
            if (_saveDebounceTimer != null)
            {
                _saveDebounceTimer.Stop();
                _saveDebounceTimer.Start();
            }
            else
            {
                _settingsManager.Save(_settings);
                _pendingSettingsSave = false;
            }
        }

        private void ScheduleSoundSave(SoundEntry entry)
        {
            if (entry != null)
            {
                _pendingSoundSaves.Add(entry);
            }
            if (_saveDebounceTimer != null)
            {
                _saveDebounceTimer.Stop();
                _saveDebounceTimer.Start();
            }
            else
            {
                FlushPendingSaves();
            }
        }

        private void OnSaveDebounceTick(object sender, EventArgs e)
        {
            _saveDebounceTimer.Stop();
            FlushPendingSaves();
        }

        private void FlushPendingSaves()
        {
            if (_pendingSettingsSave)
            {
                _pendingSettingsSave = false;
                try { _settingsManager.Save(_settings); } catch { }
            }
            if (_pendingSoundSaves.Count > 0)
            {
                foreach (SoundEntry entry in _pendingSoundSaves.ToList())
                {
                    try { _libraryService.UpdateSound(entry); } catch { }
                }
                _pendingSoundSaves.Clear();
            }
        }

        // --- Telemetry / Metering ---
        private void OnMeterTick(object sender, EventArgs e)
        {
            ApplySnapshot(_audioEngine.GetSnapshot());
        }

        private void OnAudioStateChanged(object sender, PlaybackStateSnapshot snap)
        {
            if (_disposed) return;
            var disp = System.Windows.Application.Current != null ? System.Windows.Application.Current.Dispatcher : null;
            if (disp == null)
            {
                return;
            }
            if (!disp.CheckAccess())
            {
                disp.BeginInvoke(new Action<PlaybackStateSnapshot>(ApplySnapshot), snap);
            }
            else
            {
                ApplySnapshot(snap);
            }
        }

        private void ApplySnapshot(PlaybackStateSnapshot snap)
        {
            if (snap == null || _disposed)
            {
                return;
            }
            ActiveVoicesCount = snap.ActiveVoicesCount;
            IsPaused = snap.IsPaused;
            MonitorPeak = Math.Min(1.0, snap.MonitorBusPeak);
            VirtualPeak = Math.Min(1.0, snap.VirtualBusPeak);
            MicrophonePeak = Math.Min(1.0, snap.MicrophonePeak);
            IsVirtualBusActive = snap.IsVirtualBusActive;
            IsMonitorBusActive = snap.IsMonitorBusActive;
            IsMicrophoneActive = snap.IsMicrophoneActive;

            if (snap.WasMicAutoDisabledByFeedback && _settings.Routing.EnableMicrophoneMix)
            {
                _settings.Routing.EnableMicrophoneMix = false;
                OnPropertyChanged("EnableMicrophoneMix");
                ScheduleSettingsSave();
            }

            bool apoInfoChanged =
                _isApoLiveConnected != snap.IsApoConnected ||
                _apoSampleRate != snap.ApoSampleRate ||
                _apoChannels != snap.ApoChannels ||
                _apoActiveInstances != snap.ApoActiveInstances ||
                _apoChildStatus != snap.ApoChildStatus ||
                _apoChildLastHr != snap.ApoChildLastHr;

            if (apoInfoChanged)
            {
                _apoSampleRate = snap.ApoSampleRate;
                _apoChannels = snap.ApoChannels;
                _apoActiveInstances = snap.ApoActiveInstances;
                _apoChildStatus = snap.ApoChildStatus;
                _apoChildLastHr = snap.ApoChildLastHr;
                IsApoLiveConnected = snap.IsApoConnected;
                OnPropertyChanged("ApoStatusBannerTitle");
                OnPropertyChanged("ApoLiveStatusText");
                OnPropertyChanged("ApoStatusPillText");
            }

            PrimarySoundTitle = snap.ActiveVoicesCount > 0 ? (snap.PrimarySoundTitle ?? string.Empty) : string.Empty;

            // Only update StatusMessage when AudioEngine actually generated a NEW status (fixes 50ms wipe bug!)
            if (snap.StatusSequence > _lastAppliedEngineStatusSeq && !string.IsNullOrEmpty(snap.StatusMessage))
            {
                _lastAppliedEngineStatusSeq = snap.StatusSequence;
                StatusMessage = snap.StatusMessage;
            }

            _primarySoundDuration = snap.PrimarySoundDuration;
            if (snap.PrimarySoundDuration > 0 && !double.IsNaN(snap.PrimarySoundDuration) && !double.IsInfinity(snap.PrimarySoundDuration))
            {
                PlaybackProgressRatio = Math.Max(0.0, Math.Min(1.0, snap.PrimarySoundProgress / snap.PrimarySoundDuration));
                PlaybackTimeText = string.Format("{0} / {1}",
                    FormatPlaybackTime(snap.PrimarySoundProgress),
                    FormatPlaybackTime(snap.PrimarySoundDuration));
            }
            else
            {
                PlaybackProgressRatio = 0.0;
                PlaybackTimeText = "00:00 / 00:00";
            }

            bool hasActive = snap.ActiveSoundIds != null && snap.ActiveSoundIds.Count > 0;
            if (hasActive || _hadActiveVoicesLastTick)
            {
                _hadActiveVoicesLastTick = hasActive;
                HashSet<string> activeSet = hasActive ? new HashSet<string>(snap.ActiveSoundIds) : null;
                for (int i = 0; i < FilteredSounds.Count; i++)
                {
                    FilteredSounds[i].IsPlaying = activeSet != null && activeSet.Contains(FilteredSounds[i].Id);
                }
                for (int i = 0; i < AllHotkeySounds.Count; i++)
                {
                    AllHotkeySounds[i].IsPlaying = activeSet != null && activeSet.Contains(AllHotkeySounds[i].Id);
                }
            }
        }

        private static string FormatPlaybackTime(double seconds)
        {
            if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds <= 0 || seconds > 3599999.0)
            {
                return "00:00";
            }
            var ts = TimeSpan.FromSeconds(seconds);
            if (ts.TotalHours >= 1.0)
            {
                return string.Format("{0:00}:{1:00}:{2:00}", (int)ts.TotalHours, ts.Minutes, ts.Seconds);
            }
            return ts.ToString(@"mm\:ss");
        }

        private void OnAudioEngineError(object sender, string msg)
        {
            if (_disposed) return;
            var disp = System.Windows.Application.Current != null ? System.Windows.Application.Current.Dispatcher : null;
            if (disp == null)
            {
                return;
            }
            if (!disp.CheckAccess())
            {
                disp.BeginInvoke(new Action<string>(m => { if (!_disposed) StatusMessage = m; }), msg);
            }
            else
            {
                StatusMessage = msg;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _meterTimer.Stop();
            _meterTimer.Tick -= OnMeterTick;
            _saveDebounceTimer.Stop();
            _saveDebounceTimer.Tick -= OnSaveDebounceTick;
            _latencyDebounceTimer.Stop();
            _latencyDebounceTimer.Tick -= OnLatencyDebounceTick;
            _searchDebounceTimer.Stop();
            _searchDebounceTimer.Tick -= OnSearchDebounceTick;
            _undoTimer.Stop();
            _undoTimer.Tick -= OnUndoTimerTick;
            _deviceService.DevicesChanged -= OnDevicesChanged;
            _audioEngine.StateChanged -= OnAudioStateChanged;
            _audioEngine.EngineError -= OnAudioEngineError;
            _hotkeyManager.HotkeyTriggered -= OnGlobalHotkeyTriggered;
            _hotkeyManager.HotkeyReleased -= OnGlobalHotkeyReleased;
            _hotkeyManager.StopAllTriggered -= OnGlobalStopAllTriggered;
            _hotkeyManager.MuteMicTriggered -= OnGlobalMuteMicTriggered;
            _hotkeyManager.ToggleMicOutputTriggered -= OnGlobalToggleMicOutputTriggered;
            SaveSettings();
        }
    }
}
