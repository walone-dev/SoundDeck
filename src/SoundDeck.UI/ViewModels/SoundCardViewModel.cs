using System;
using System.IO;
using System.Windows.Input;
using System.Windows.Media;
using SoundDeck.Core.Models;
using SoundDeck.UI.Localization;

namespace SoundDeck.UI.ViewModels
{
    public class SoundCardViewModel : ViewModelBase
    {
        private readonly SoundEntry _model;
        private readonly Action<SoundCardViewModel> _playAction;
        private readonly Action<SoundCardViewModel> _previewLocalAction;
        private readonly Action<SoundCardViewModel> _stopAction;
        private readonly Action<SoundCardViewModel> _removeAction;
        private readonly Action<SoundCardViewModel> _changedAction;
        private readonly Action<SoundCardViewModel> _assignHotkeyAction;
        private readonly Action<SoundCardViewModel> _clearHotkeyAction;
        private readonly Action<SoundCardViewModel> _renameAction;
        private readonly Action<SoundCardViewModel, string> _moveToCategoryAction;
        private readonly Action<SoundCardViewModel> _openInExplorerAction;
        private readonly Action<SoundCardViewModel> _relinkFileAction;
        private readonly Action<SoundCardViewModel> _normalizeAction;
        private readonly Action<SoundCardViewModel> _openSettingsAction;

        private bool _isPlaying;
        private bool _isSelected;
        private bool _fileMissing;
        private string _hotkeyErrorText;
        private int _rowIndex;
        private ImageSource _coverArt;

        public ImageSource CoverArt
        {
            get { return _coverArt; }
            private set
            {
                if (!ReferenceEquals(_coverArt, value))
                {
                    _coverArt = value;
                    OnPropertyChanged("CoverArt");
                    OnPropertyChanged("HasCoverArt");
                    OnPropertyChanged("NoCoverArt");
                }
            }
        }

        public bool HasCoverArt
        {
            get { return _coverArt != null; }
        }

        public bool NoCoverArt
        {
            get { return _coverArt == null; }
        }

        public SoundEntry Model { get { return _model; } }
        public string Id { get { return _model.Id; } }
        public string FilePath { get { return _model.FilePath; } }
        public string CategoryId { get { return _model.CategoryId; } }
        public string FormattedDuration { get { return _model.FormattedDuration; } }

        public int RowIndex
        {
            get { return _rowIndex; }
            set { SetProperty(ref _rowIndex, value, "RowIndex"); }
        }

        public string Title
        {
            get { return _model.Title; }
            set
            {
                if (!string.IsNullOrWhiteSpace(value) && _model.Title != value.Trim())
                {
                    _model.Title = value.Trim();
                    OnPropertyChanged("Title");
                    _changedAction(this);
                }
            }
        }

        public bool IsLoopEnabled
        {
            get { return _model.IsLoopEnabled; }
            set
            {
                if (_model.IsLoopEnabled != value)
                {
                    _model.IsLoopEnabled = value;
                    OnPropertyChanged("IsLoopEnabled");
                    _changedAction(this);
                }
            }
        }

        public bool IsFavorite
        {
            get { return _model.IsFavorite; }
            set
            {
                if (_model.IsFavorite != value)
                {
                    _model.IsFavorite = value;
                    OnPropertyChanged("IsFavorite");
                    OnPropertyChanged("FavoriteGlyph");
                    _changedAction(this);
                }
            }
        }

        public string FavoriteGlyph
        {
            get { return _model.IsFavorite ? "★" : "☆"; }
        }

        public string ColorTag
        {
            get { return _model.ColorTag ?? string.Empty; }
            set
            {
                string next = value ?? string.Empty;
                if (_model.ColorTag != next)
                {
                    _model.ColorTag = next;
                    OnPropertyChanged("ColorTag");
                    OnPropertyChanged("HasColorTag");
                    OnPropertyChanged("EffectiveColorTag");
                    _changedAction(this);
                }
            }
        }

        public bool HasColorTag
        {
            get { return !string.IsNullOrWhiteSpace(_model.ColorTag); }
        }

        public string EffectiveColorTag
        {
            get { return HasColorTag ? _model.ColorTag : "Transparent"; }
        }

        public bool HasDspBadge
        {
            get
            {
                return Math.Abs(_model.NormalizationGain - 1.0f) > 0.05f
                    || _model.TrimStartSeconds > 0.01
                    || _model.TrimEndSeconds > 0.01
                    || _model.FadeInMs > 0
                    || _model.FadeOutMs > 0
                    || Math.Abs(_model.PlaybackRate - 1.0f) > 0.02f
                    || _model.HoldToPlay;
            }
        }

        public string DspTooltipText
        {
            get
            {
                string endStr = _model.TrimEndSeconds > 0
                    ? string.Format("{0:0.0}с", _model.TrimEndSeconds)
                    : "конец";
                string normPart = Math.Abs(_model.NormalizationGain - 1.0f) > 0.05f
                    ? string.Format(" | Норм: {0:0.00}x", _model.NormalizationGain)
                    : string.Empty;
                return string.Format("Скорость: {0:0.00}x | Обрезка: {1:0.0}с–{2} | Fade: {3}/{4}мс{5}{6}",
                    _model.PlaybackRate,
                    _model.TrimStartSeconds,
                    endStr,
                    _model.FadeInMs,
                    _model.FadeOutMs,
                    normPart,
                    _model.HoldToPlay ? " | Hold-to-Play" : "");
            }
        }

        public string HotkeyBadgeText
        {
            get
            {
                if (_model.Hotkey == null || _model.Hotkey.IsEmpty)
                {
                    return Loc.Get("Str_Card_HotkeyNone");
                }
                return _model.Hotkey.DisplayText;
            }
        }

        public bool HasHotkey
        {
            get { return _model.Hotkey != null && !_model.Hotkey.IsEmpty; }
        }

        public string HotkeyErrorText
        {
            get { return _hotkeyErrorText ?? string.Empty; }
            set
            {
                if (SetProperty(ref _hotkeyErrorText, value, "HotkeyErrorText"))
                {
                    OnPropertyChanged("HasHotkeyError");
                    OnPropertyChanged("HotkeyStatusText");
                }
            }
        }

        public bool HasHotkeyError
        {
            get { return !string.IsNullOrEmpty(_hotkeyErrorText); }
        }

        public string HotkeyStatusText
        {
            get
            {
                if (HasHotkeyError)
                {
                    return _hotkeyErrorText;
                }
                return HasHotkey
                    ? (_model.HoldToPlay ? Loc.Get("Str_Hk_StatusHold") : Loc.Get("Str_Hk_StatusActive"))
                    : Loc.Get("Str_Hk_StatusNone");
            }
        }

        public string ExtensionBadge
        {
            get
            {
                try
                {
                    string ext = Path.GetExtension(_model.FilePath);
                    return string.IsNullOrEmpty(ext) ? "AUDIO" : ext.TrimStart('.').ToUpperInvariant();
                }
                catch
                {
                    return "AUDIO";
                }
            }
        }

        public bool IsPlaying
        {
            get { return _isPlaying; }
            set
            {
                if (SetProperty(ref _isPlaying, value, "IsPlaying"))
                {
                    OnPropertyChanged("PlayHintText");
                    CommandManager.InvalidateRequerySuggested();
                }
            }
        }

        public bool IsSelected
        {
            get { return _isSelected; }
            set { SetProperty(ref _isSelected, value, "IsSelected"); }
        }

        public string PlayHintText
        {
            get
            {
                if (_fileMissing) return Loc.Get("Str_Card_FileMissing");
                return _isPlaying ? Loc.Get("Str_Card_Playing") : Loc.Get("Str_Card_ClickToPlay");
            }
        }

        public void RefreshLocalizedText()
        {
            OnPropertyChanged("HotkeyBadgeText");
            OnPropertyChanged("HotkeyStatusText");
            OnPropertyChanged("PlayHintText");
        }

        public bool FileMissing
        {
            get { return _fileMissing; }
            set
            {
                if (SetProperty(ref _fileMissing, value, "FileMissing"))
                {
                    OnPropertyChanged("PlayHintText");
                }
            }
        }

        public ICommand PlayOrStopCommand { get; private set; }
        public ICommand PlayLocalPreviewCommand { get; private set; }
        public ICommand StopCommand { get; private set; }
        public ICommand ToggleLoopCommand { get; private set; }
        public ICommand ToggleFavoriteCommand { get; private set; }
        public ICommand SetColorTagCommand { get; private set; }
        public ICommand RemoveCommand { get; private set; }
        public ICommand AssignHotkeyCommand { get; private set; }
        public ICommand ClearHotkeyCommand { get; private set; }
        public ICommand RenameCommand { get; private set; }
        public ICommand MoveToCategoryCommand { get; private set; }
        public ICommand OpenInExplorerCommand { get; private set; }
        public ICommand RelinkFileCommand { get; private set; }
        public ICommand NormalizeCommand { get; private set; }
        public ICommand OpenSoundSettingsCommand { get; private set; }

        public SoundCardViewModel(
            SoundEntry model,
            Action<SoundCardViewModel> playAction,
            Action<SoundCardViewModel> previewLocalAction,
            Action<SoundCardViewModel> stopAction,
            Action<SoundCardViewModel> removeAction,
            Action<SoundCardViewModel> changedAction,
            Action<SoundCardViewModel> assignHotkeyAction,
            Action<SoundCardViewModel> clearHotkeyAction,
            Action<SoundCardViewModel> renameAction,
            Action<SoundCardViewModel, string> moveToCategoryAction,
            Action<SoundCardViewModel> openInExplorerAction,
            Action<SoundCardViewModel> relinkFileAction,
            Action<SoundCardViewModel> normalizeAction,
            Action<SoundCardViewModel> openSettingsAction,
            bool loadCoverArt = true)
        {
            _model = model;
            _playAction = playAction;
            _previewLocalAction = previewLocalAction;
            _stopAction = stopAction;
            _removeAction = removeAction;
            _changedAction = changedAction;
            _assignHotkeyAction = assignHotkeyAction;
            _clearHotkeyAction = clearHotkeyAction;
            _renameAction = renameAction;
            _moveToCategoryAction = moveToCategoryAction;
            _openInExplorerAction = openInExplorerAction;
            _relinkFileAction = relinkFileAction;
            _normalizeAction = normalizeAction;
            _openSettingsAction = openSettingsAction;
            _fileMissing = string.IsNullOrWhiteSpace(model.FilePath) || !File.Exists(model.FilePath);

            PlayOrStopCommand = new RelayCommand(_ => _playAction(this));
            PlayLocalPreviewCommand = new RelayCommand(_ => { if (_previewLocalAction != null) _previewLocalAction(this); });
            StopCommand = new RelayCommand(_ => _stopAction(this), _ => IsPlaying);
            ToggleLoopCommand = new RelayCommand(_ => IsLoopEnabled = !IsLoopEnabled);
            ToggleFavoriteCommand = new RelayCommand(_ => IsFavorite = !IsFavorite);
            SetColorTagCommand = new RelayCommand(p => ColorTag = p as string ?? string.Empty);
            RemoveCommand = new RelayCommand(_ => _removeAction(this));
            AssignHotkeyCommand = new RelayCommand(_ => { if (_assignHotkeyAction != null) _assignHotkeyAction(this); });
            ClearHotkeyCommand = new RelayCommand(_ => { if (_clearHotkeyAction != null) _clearHotkeyAction(this); });
            RenameCommand = new RelayCommand(_ => { if (_renameAction != null) _renameAction(this); });
            MoveToCategoryCommand = new RelayCommand(p => { if (_moveToCategoryAction != null && p is string) _moveToCategoryAction(this, (string)p); });
            OpenInExplorerCommand = new RelayCommand(_ => { if (_openInExplorerAction != null) _openInExplorerAction(this); });
            RelinkFileCommand = new RelayCommand(_ => { if (_relinkFileAction != null) _relinkFileAction(this); });
            NormalizeCommand = new RelayCommand(_ => { if (_normalizeAction != null) _normalizeAction(this); });
            OpenSoundSettingsCommand = new RelayCommand(_ => { if (_openSettingsAction != null) _openSettingsAction(this); });

            if (loadCoverArt && !_fileMissing)
            {
                ImageSource cached;
                if (CoverArtLoader.TryGetCached(model.FilePath, out cached))
                {
                    _coverArt = cached;
                }
                else
                {
                    CoverArtLoader.LoadAsync(model.FilePath, img => CoverArt = img);
                }
            }
        }

        public void RefreshHotkeyDisplay(string error)
        {
            _hotkeyErrorText = error;
            OnPropertyChanged("HotkeyBadgeText");
            OnPropertyChanged("HasHotkey");
            OnPropertyChanged("HotkeyErrorText");
            OnPropertyChanged("HasHotkeyError");
            OnPropertyChanged("HotkeyStatusText");
        }

        public void RefreshDspDisplay()
        {
            OnPropertyChanged("HasDspBadge");
            OnPropertyChanged("DspTooltipText");
            OnPropertyChanged("HotkeyStatusText");
            OnPropertyChanged("FormattedDuration");
        }
    }
}
