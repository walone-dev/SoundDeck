using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using SoundDeck.Audio.Apo;
using SoundDeck.Audio.Engine;
using SoundDeck.Audio.Wasapi;
using SoundDeck.Core.Services;
using SoundDeck.Hotkeys;
using SoundDeck.UI.ViewModels;
using SoundDeck.UI.Views;

namespace SoundDeck.UI
{
    public partial class App : Application
    {
        private const string SingleInstanceMutexName = @"Local\SoundDeck_SingleInstance_Mutex_v1";
        private const string WakeupEventName = @"Local\SoundDeck_Wakeup_Event_v1";

        private Mutex _instanceMutex;
        private bool _ownsInstanceMutex;
        private EventWaitHandle _wakeupEvent;
        private Thread _wakeupThread;
        private volatile bool _stopWakeupListener;
        private bool _mainWindowShown;
        private MainViewModel _viewModel;
        private AudioDeviceService _deviceService;
        private AudioEngine _audioEngine;
        private GlobalHotkeyManager _hotkeyManager;
        private SettingsManager _settingsManager;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            DispatcherUnhandledException += OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;

            RegisterSmoothSliderDragHandlers();

            if (TryHandleElevatedApoArgs(e.Args))
            {
                return;
            }

            bool createdNew;
            _instanceMutex = new Mutex(true, SingleInstanceMutexName, out createdNew);
            _ownsInstanceMutex = createdNew;
            if (!createdNew)
            {
                try
                {
                    using (EventWaitHandle existingEvent = EventWaitHandle.OpenExisting(WakeupEventName))
                    {
                        existingEvent.Set();
                    }
                }
                catch
                {
                }
                try { _instanceMutex.Dispose(); } catch { }
                _instanceMutex = null;
                Shutdown(0);
                return;
            }

            _wakeupEvent = new EventWaitHandle(false, EventResetMode.AutoReset, WakeupEventName);

            _settingsManager = new SettingsManager();
            var libraryService = new SoundLibraryService(_settingsManager.DataDirectory);
            _deviceService = new AudioDeviceService();
            _audioEngine = new AudioEngine(_deviceService);
            _hotkeyManager = new GlobalHotkeyManager();

            _viewModel = new MainViewModel(_settingsManager, libraryService, _deviceService, _audioEngine, _hotkeyManager);

            bool startMinimized = false;
            if (e.Args != null)
            {
                for (int i = 0; i < e.Args.Length; i++)
                {
                    if (string.Equals(e.Args[i], "--minimized", StringComparison.OrdinalIgnoreCase))
                    {
                        startMinimized = true;
                    }
                }
            }

            var mainWindow = new MainWindow(_viewModel);
            MainWindow = mainWindow;
            SessionEnding += delegate { mainWindow.PrepareForSystemShutdown(); };
            if (startMinimized)
            {
                // Initialize HWND & hotkeys without popping up the window on Windows startup
                mainWindow.StartHiddenInTray();
            }
            else
            {
                mainWindow.Show();
            }
            _mainWindowShown = true;
            StartWakeupListener();
        }

        private static void RegisterSmoothSliderDragHandlers()
        {
            EventManager.RegisterClassHandler(typeof(Slider), UIElement.PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler(OnGlobalSliderMouseDown), true);
            EventManager.RegisterClassHandler(typeof(Slider), UIElement.PreviewMouseMoveEvent, new MouseEventHandler(OnGlobalSliderMouseMove), true);
            EventManager.RegisterClassHandler(typeof(Slider), UIElement.PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler(OnGlobalSliderMouseUp), true);
        }

        private static void OnGlobalSliderMouseDown(object sender, MouseButtonEventArgs e)
        {
            var slider = sender as Slider;
            if (slider == null || !slider.IsEnabled || slider.Orientation != Orientation.Horizontal)
            {
                return;
            }
            slider.Focus();
            slider.CaptureMouse();
            UpdateSliderValueFromMouse(slider, e);
            e.Handled = true;
        }

        private static void OnGlobalSliderMouseMove(object sender, MouseEventArgs e)
        {
            var slider = sender as Slider;
            if (slider == null || !slider.IsMouseCaptured || e.LeftButton != MouseButtonState.Pressed)
            {
                return;
            }
            UpdateSliderValueFromMouse(slider, e);
            e.Handled = true;
        }

        private static void OnGlobalSliderMouseUp(object sender, MouseButtonEventArgs e)
        {
            var slider = sender as Slider;
            if (slider != null && slider.IsMouseCaptured)
            {
                UpdateSliderValueFromMouse(slider, e);
                slider.ReleaseMouseCapture();
                e.Handled = true;
            }
        }

        private static void UpdateSliderValueFromMouse(Slider slider, MouseEventArgs e)
        {
            double min = slider.Minimum;
            double max = slider.Maximum;
            if (max <= min)
            {
                return;
            }
            double width = slider.ActualWidth;
            const double thumbHalf = 8.0;
            double usable = width - thumbHalf * 2.0;
            if (usable <= 1.0)
            {
                return;
            }
            double x = e.GetPosition(slider).X - thumbHalf;
            double ratio = Math.Max(0.0, Math.Min(1.0, x / usable));
            if (slider.IsDirectionReversed)
            {
                ratio = 1.0 - ratio;
            }
            double val = min + ratio * (max - min);
            if (slider.IsSnapToTickEnabled && slider.TickFrequency > 0.0)
            {
                double steps = Math.Round((val - min) / slider.TickFrequency);
                val = Math.Max(min, Math.Min(max, min + steps * slider.TickFrequency));
            }
            slider.Value = val;
        }

        private void StartWakeupListener()
        {
            _wakeupThread = new Thread(new ThreadStart(delegate
            {
                while (!_stopWakeupListener)
                {
                    try
                    {
                        EventWaitHandle ev = _wakeupEvent;
                        if (ev != null && ev.WaitOne(500))
                        {
                            if (_stopWakeupListener) break;
                            Dispatcher.BeginInvoke(new Action(delegate
                            {
                                var mw = MainWindow as MainWindow;
                                if (mw != null)
                                {
                                    mw.RestoreFromTray();
                                }
                            }));
                        }
                    }
                    catch
                    {
                        break;
                    }
                }
            }))
            {
                IsBackground = true,
                Name = "SoundDeck_SingleInstanceListener"
            };
            _wakeupThread.Start();
        }

        private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            LogCrash("UI Exception", e.Exception);
            if (!_mainWindowShown)
            {
                // Startup crash before UI is visible: do not leave a headless zombie holding the mutex
                e.Handled = false;
                return;
            }
            if (_viewModel != null)
            {
                _viewModel.StatusMessage = "Внутренняя ошибка UI: " + e.Exception.Message;
            }
            e.Handled = true;
        }

        private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            LogCrash("Domain Exception", e.ExceptionObject as Exception);
        }

        private void LogCrash(string kind, Exception ex)
        {
            try
            {
                string dir = _settingsManager != null
                    ? _settingsManager.DataDirectory
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SoundDeck");
                Directory.CreateDirectory(dir);
                string logPath = Path.Combine(dir, "crash.log");
                string entry = string.Format("[{0:u}] {1}: {2}{3}{3}",
                    DateTime.UtcNow, kind, ex != null ? ex.ToString() : "(null)", Environment.NewLine);
                File.AppendAllText(logPath, entry, Encoding.UTF8);
            }
            catch
            {
            }
        }

        private bool TryHandleElevatedApoArgs(string[] args)
        {
            if (args == null || args.Length == 0)
            {
                return false;
            }

            string action = null;
            string deviceId = string.Empty;
            string mode = "efx";
            string resultFile = null;

            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--apo-install", StringComparison.OrdinalIgnoreCase))
                {
                    action = "install";
                    if (i + 1 < args.Length) deviceId = args[++i];
                    if (i + 1 < args.Length && !args[i + 1].StartsWith("--")) mode = args[++i];
                }
                else if (string.Equals(args[i], "--apo-uninstall", StringComparison.OrdinalIgnoreCase))
                {
                    action = "uninstall";
                    if (i + 1 < args.Length) deviceId = args[++i];
                }
                else if (string.Equals(args[i], "--apo-result", StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 < args.Length) resultFile = args[++i];
                }
            }

            if (action == null)
            {
                return false;
            }

            ApoOperationResult res = action == "install"
                ? ApoInstaller.InstallOnMicrophoneElevated(deviceId, ApoInstaller.ParseHookModeArg(mode))
                : ApoInstaller.UninstallFromMicrophoneElevated(deviceId);

            if (!string.IsNullOrWhiteSpace(resultFile))
            {
                try
                {
                    File.WriteAllText(resultFile, res.Message ?? string.Empty, Encoding.UTF8);
                }
                catch
                {
                }
            }

            Shutdown(res.Success ? 0 : 1);
            return true;
        }

        protected override void OnExit(ExitEventArgs e)
        {
            _stopWakeupListener = true;
            if (_wakeupEvent != null)
            {
                try { _wakeupEvent.Set(); } catch { }
            }
            if (_wakeupThread != null && _wakeupThread.IsAlive)
            {
                try { _wakeupThread.Join(600); } catch { }
                _wakeupThread = null;
            }
            if (_wakeupEvent != null)
            {
                try { _wakeupEvent.Dispose(); } catch { }
                _wakeupEvent = null;
            }
            if (_viewModel != null)
            {
                _viewModel.Dispose();
            }
            if (_hotkeyManager != null)
            {
                _hotkeyManager.Dispose();
            }
            if (_audioEngine != null)
            {
                _audioEngine.Dispose();
            }
            if (_deviceService != null)
            {
                _deviceService.Dispose();
            }
            if (_instanceMutex != null)
            {
                if (_ownsInstanceMutex)
                {
                    try { _instanceMutex.ReleaseMutex(); } catch { }
                }
                try { _instanceMutex.Dispose(); } catch { }
                _instanceMutex = null;
            }
            base.OnExit(e);
        }
    }
}
