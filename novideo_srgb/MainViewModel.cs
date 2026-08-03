using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Windows.Threading;
using System.Xml.Linq;
using Microsoft.Win32;
using NvAPIWrapper.Display;

namespace novideo_srgb
{
    public class MainViewModel
    {
        private const int WatchdogIntervalSeconds = 30;
        private const int MaxFailuresBeforeRestart = 6;
        private const int ResumeRefreshDelaySeconds = 5;
        private const int ResumeFollowUpDelaySeconds = 15;

        public ObservableCollection<MonitorData> Monitors { get; }

        private readonly string _configPath;
        private readonly string _restartGuardPath;

        private readonly string _startupName;
        private readonly RegistryKey _startupKey;
        private readonly string _startupValue;

        private DispatcherTimer _watchdogTimer;
        private DispatcherTimer _displayDebounceTimer;
        private DispatcherTimer _resumeRefreshTimer;
        private DispatcherTimer _resumeFollowUpTimer;
        private int _consecutiveWatchdogFailures;
        private DateTime? _lastResumeUtc;
        private int _watchdogRunning;

        public MainViewModel()
        {
            Monitors = new ObservableCollection<MonitorData>();
            _configPath = AppDomain.CurrentDomain.BaseDirectory + "config.xml";
            _restartGuardPath = AppDomain.CurrentDomain.BaseDirectory + "restart_guard.txt";

            _startupName = "novideo_srgb";
            _startupKey = Registry.CurrentUser.OpenSubKey
                ("SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run", true);
            _startupValue = Application.ExecutablePath + " -minimize";

            _displayDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _displayDebounceTimer.Tick += OnDisplayDebounceTick;

            UpdateMonitors();
        }

        public bool? RunAtStartup
        {
            get
            {
                var keyValue = _startupKey.GetValue(_startupName);

                if (keyValue == null)
                {
                    return false;
                }

                if ((string)keyValue == _startupValue)
                {
                    return true;
                }

                return null;
            }
            set
            {
                if (value == true)
                {
                    _startupKey.SetValue(_startupName, _startupValue);
                }
                else
                {
                    _startupKey.DeleteValue(_startupName);
                }
            }
        }

        public void StartWatchdog()
        {
            _watchdogTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(WatchdogIntervalSeconds) };
            _watchdogTimer.Tick += OnWatchdogTick;
            _watchdogTimer.Start();
        }

        public void StopWatchdog()
        {
            _watchdogTimer?.Stop();
            _resumeRefreshTimer?.Stop();
            _resumeFollowUpTimer?.Stop();
        }

        private void OnWatchdogTick(object sender, EventArgs e)
        {
            if (Interlocked.CompareExchange(ref _watchdogRunning, 1, 0) != 0)
            {
                return;
            }

            var monitors = Monitors.ToList();
            Task.Run(() =>
            {
                try
                {
                    var hadRecoverableFailure = RunWatchdogOnMonitors(monitors);
                    System.Windows.Application.Current.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (!hadRecoverableFailure)
                        {
                            _consecutiveWatchdogFailures = 0;
                            return;
                        }

                        _consecutiveWatchdogFailures++;
                        if (_consecutiveWatchdogFailures >= MaxFailuresBeforeRestart)
                        {
                            TryRestartApplication();
                        }
                    }));
                }
                finally
                {
                    Interlocked.Exchange(ref _watchdogRunning, 0);
                }
            });
        }

        private static bool RunWatchdogOnMonitors(IReadOnlyList<MonitorData> monitors)
        {
            var hadRecoverableFailure = false;

            foreach (var monitor in monitors)
            {
                if (monitor.IsClampInSync())
                {
                    continue;
                }

                if (!monitor.ReapplyClamp())
                {
                    if (monitor.NeedsClampRecovery())
                    {
                        hadRecoverableFailure = true;
                    }
                }
            }

            return hadRecoverableFailure;
        }

        private void TryRestartApplication()
        {
            _consecutiveWatchdogFailures = 0;

            if (!HasRecoverableClampFailure())
            {
                return;
            }

            if (!RestartGuard.TryRecordRestart(_restartGuardPath))
            {
                MessageBox.Show(
                    "Unable to restore color space clamping after multiple attempts. " +
                    "Automatic restart has been paused to avoid a restart loop. " +
                    "Please check your display configuration or restart the application manually.");
                return;
            }

            var args = Environment.GetCommandLineArgs().Skip(1).ToArray();
            var argumentString = string.Join(" ", args.Select(arg => arg.Contains(" ") ? "\"" + arg + "\"" : arg));

            Process.Start(Application.ExecutablePath, argumentString);
            System.Windows.Application.Current.Shutdown();
        }

        private bool HasRecoverableClampFailure()
        {
            return Monitors.Any(monitor => monitor.NeedsClampRecovery());
        }

        private void UpdateMonitors()
        {
            Monitors.Clear();
            List<XElement> config = null;
            if (File.Exists(_configPath))
            {
                config = XElement.Load(_configPath).Descendants("monitor").ToList();
            }

            var hdrPaths = DisplayConfigManager.GetHdrDisplayPaths();
            var activePaths = DisplayConfigManager.GetActiveDisplayPaths();

            var number = 1;
            foreach (var display in Display.GetDisplays())
            {
                var displays = WindowsDisplayAPI.Display.GetDisplays();
                var path = displays.First(x => x.DisplayName == display.Name).DevicePath;

                var hdrActive = hdrPaths.Contains(path);
                var isActive = activePaths.Contains(path);

                var settings = config?.FirstOrDefault(x =>
                    string.Equals((string)x.Attribute("path"), path, StringComparison.OrdinalIgnoreCase));
                MonitorData monitor;
                if (settings != null)
                {
                    monitor = new MonitorData(this, number++, display, path, hdrActive,
                        (bool)settings.Attribute("clamp_sdr"),
                        isActive,
                        (bool)settings.Attribute("use_icc"),
                        (string)settings.Attribute("icc_path") ?? "",
                        (bool)settings.Attribute("calibrate_gamma"),
                        (int)settings.Attribute("selected_gamma"),
                        (double)settings.Attribute("custom_gamma"),
                        (double)settings.Attribute("custom_percentage"),
                        (int)settings.Attribute("target"),
                        (bool)settings.Attribute("disable_optimization"));
                }
                else
                {
                    monitor = new MonitorData(this, number++, display, path, hdrActive, false, isActive);
                }

                Monitors.Add(monitor);
            }

            var monitorsToReapply = Monitors.ToList();
            Task.Run(() =>
            {
                foreach (var monitor in monitorsToReapply)
                {
                    monitor.ReapplyClamp();
                }
            });

            _consecutiveWatchdogFailures = 0;
        }

        public void OnDisplaySettingsChanged(object sender, EventArgs e)
        {
            var debounceMs = 500;
            if (_lastResumeUtc.HasValue &&
                DateTime.UtcNow - _lastResumeUtc.Value < TimeSpan.FromSeconds(30))
            {
                debounceMs = 5000;
            }

            _displayDebounceTimer.Interval = TimeSpan.FromMilliseconds(debounceMs);
            _displayDebounceTimer.Stop();
            _displayDebounceTimer.Start();
        }

        private void OnDisplayDebounceTick(object sender, EventArgs e)
        {
            _displayDebounceTimer.Stop();
            UpdateMonitors();
        }

        public void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode != PowerModes.Resume) return;
            ScheduleResumeRefresh();
        }

        private void ScheduleResumeRefresh()
        {
            _lastResumeUtc = DateTime.UtcNow;
            _resumeRefreshTimer?.Stop();
            _resumeFollowUpTimer?.Stop();

            _resumeRefreshTimer = new DispatcherTimer
                { Interval = TimeSpan.FromSeconds(ResumeRefreshDelaySeconds) };
            _resumeRefreshTimer.Tick += OnResumeRefreshTick;
            _resumeRefreshTimer.Start();

            _resumeFollowUpTimer = new DispatcherTimer
                { Interval = TimeSpan.FromSeconds(ResumeFollowUpDelaySeconds) };
            _resumeFollowUpTimer.Tick += OnResumeFollowUpTick;
            _resumeFollowUpTimer.Start();
        }

        private void OnResumeRefreshTick(object sender, EventArgs e)
        {
            _resumeRefreshTimer.Stop();
            UpdateMonitors();
        }

        private void OnResumeFollowUpTick(object sender, EventArgs e)
        {
            _resumeFollowUpTimer.Stop();
            UpdateMonitors();
        }

        public void SaveConfig()
        {
            try
            {
                var xElem = new XElement("monitors",
                    Monitors.Select(x =>
                        new XElement("monitor", new XAttribute("path", x.Path),
                            new XAttribute("clamp_sdr", x.ClampSdr),
                            new XAttribute("use_icc", x.UseIcc),
                            new XAttribute("icc_path", x.ProfilePath ?? ""),
                            new XAttribute("calibrate_gamma", x.CalibrateGamma),
                            new XAttribute("selected_gamma", x.SelectedGamma),
                            new XAttribute("custom_gamma", x.CustomGamma),
                            new XAttribute("custom_percentage", x.CustomPercentage),
                            new XAttribute("target", x.Target),
                            new XAttribute("disable_optimization", x.DisableOptimization))));
                xElem.Save(_configPath);
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message + "\n\nTry extracting the program elsewhere.");
                Environment.Exit(1);
            }
        }
    }
}
