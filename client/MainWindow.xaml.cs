using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace bingbong
{
    public partial class MainWindow : Window
    {
        private const string RunKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
        private const string AppName = "bingbong";
        private const string DefaultDeviceLabel = "Windows default device";
        private static readonly string[] AudioExtensions = { ".wav", ".mp3", ".aiff", ".aif", ".wma", ".ogg" };

        private AppConfig _config;
        private readonly AudioPlayer _audioPlayer;
        private readonly WebSocketClient _wsClient;
        private readonly UpdateService _updater = new();
        private readonly ObservableCollection<SoundMapping> _mappings = new();
        private bool _isConnected;
        private System.Windows.Forms.NotifyIcon? _notifyIcon;

        /// <summary>True while code (not the user) is changing the device combo.</summary>
        private bool _suppressDeviceSave;
        /// <summary>True once LoadConfigToUI has run; TextChanged handlers are ignored before that.</summary>
        private bool _uiReady;
        /// <summary>Full path of the file waiting in the "add sound" panel.</summary>
        private string? _pendingFilePath;

        public MainWindow()
        {
            InitializeComponent();

            App.StartupStep = "loading settings";
            _config = ConfigManager.Load();
            App.StartupStep = "connecting to the Windows audio service";
            _audioPlayer = new AudioPlayer();
            _wsClient = new WebSocketClient();

            // Wire up events
            _wsClient.MessageReceived += OnMessageReceived;
            _wsClient.StateChanged += OnStateChanged;
            _wsClient.Log += OnLog;
            _wsClient.Error += OnError;
            _audioPlayer.DevicesChanged += OnAudioDevicesChanged;
            _mappings.CollectionChanged += (s, e) => OnMappingsChanged();

            // Load config into UI
            App.StartupStep = "loading sounds and settings";
            LoadConfigToUI();
            App.StartupStep = "listing audio output devices";
            RefreshAudioDevices();
            App.StartupStep = "creating the tray icon";
            SetupSystemTray();
            _uiReady = true;
            RefreshIntegrateText();

            // Auto-update from GitHub Releases
            App.StartupStep = "starting the auto-updater";
            txtVersion.Text = $"v{UpdateService.CurrentVersionText}";
            _updater.IsEnabled = () => _config.AutoUpdate;
            _updater.Log += m => Dispatcher.BeginInvoke(() => AppendLog(m));
            _updater.Restarting += _ => Dispatcher.BeginInvoke(ExitApplication);
            _updater.Checked += r => Dispatcher.BeginInvoke(() => OnUpdateChecked(r));
            RefreshUpdateInfo();
            _updater.Start();

            App.StartupStep = "connecting to the server";
            if (!string.IsNullOrEmpty(_config.WebSocketUrl))
            {
                _wsClient.Pin = _config.Pin;
                _ = _wsClient.ConnectAsync(_config.WebSocketUrl);
            }
        }

        #region Tray

        private void SetupSystemTray()
        {
            _notifyIcon = new System.Windows.Forms.NotifyIcon
            {
                Text = "bingbong",
                Icon = LoadTrayIcon(),
                Visible = true
            };

            var contextMenu = new System.Windows.Forms.ContextMenuStrip();
            contextMenu.Items.Add("Show", null, (s, e) => ShowWindow());
            contextMenu.Items.Add("Exit", null, (s, e) => ExitApplication());
            _notifyIcon.ContextMenuStrip = contextMenu;

            _notifyIcon.DoubleClick += (s, e) => ShowWindow();
        }

        /// <summary>Loads the tray icon from the embedded bingbong.ico (same art as the window and exe).</summary>
        private static System.Drawing.Icon LoadTrayIcon()
        {
            try
            {
                var res = Application.GetResourceStream(new Uri("pack://application:,,,/bingbong.ico"));
                if (res != null)
                {
                    using var stream = res.Stream;
                    return new System.Drawing.Icon(stream, new System.Drawing.Size(32, 32));
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Could not load tray icon: {ex.Message}");
            }
            return System.Drawing.SystemIcons.Application;
        }

        public void ShowWindow()
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
        }

        private void ExitApplication()
        {
            _notifyIcon?.Dispose();
            _updater.Dispose();
            _wsClient.Dispose();
            _audioPlayer.Dispose();
            Application.Current.Shutdown();
        }

        #endregion

        #region Config <-> UI

        private void LoadConfigToUI()
        {
            txtWebSocketUrl.Text = _config.WebSocketUrl;
            txtPin.Text = _config.Pin;
            txtTriggerBase.Text = _config.TriggerBaseUrl;
            chkLaunchAtStartup.IsChecked = GetLaunchAtStartup();  // Checked handler rewrites the entry (path, --minimized)
            chkAutoUpdate.IsChecked = _config.AutoUpdate;
            sldVolume.Value = _config.Volume * 100;
            txtVolumeLabel.Text = $"{(int)(sldVolume.Value)}%";

            _audioPlayer.Volume = _config.Volume;
            _audioPlayer.SelectedDeviceName = _config.SelectedAudioDeviceName;

            _wsClient.ReconnectDelayMs = _config.ReconnectDelayMs;
            _wsClient.MaxReconnectDelayMs = _config.MaxReconnectDelayMs;

            _mappings.Clear();
            foreach (var m in ConfigManager.LoadSoundMappings(_config))
            {
                _mappings.Add(m);
            }
            lstMappings.ItemsSource = _mappings;
            OnMappingsChanged();

            txtFooterHost.Text = HostLabel(_config.WebSocketUrl);
        }

        private void SaveConfig()
        {
            _config.WebSocketUrl = txtWebSocketUrl.Text.Trim();
            _config.Pin = txtPin.Text.Trim();
            _config.TriggerBaseUrl = txtTriggerBase.Text.Trim();
            _config.AutoUpdate = chkAutoUpdate.IsChecked ?? true;
            _config.Volume = (float)(sldVolume.Value / 100.0);
            _config.Volumes = _mappings.ToDictionary(m => m.Name, m => m.Volume);
            // _config.SelectedAudioDeviceName is updated directly when the user picks a device.

            ConfigManager.Save(_config);
            RefreshIntegrateText();
        }

        private void OnMappingsChanged()
        {
            txtNoSounds.Visibility = _mappings.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            RefreshExampleSounds();
        }

        #endregion

        #region Navigation

        private void Nav_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button b && b.CommandParameter is string page)
                ShowPage(page);
        }

        private void ShowPage(string page)
        {
            pageSounds.Visibility = page == "Sounds" ? Visibility.Visible : Visibility.Collapsed;
            pageOutput.Visibility = page == "Output" ? Visibility.Visible : Visibility.Collapsed;
            pageConnection.Visibility = page == "Connection" ? Visibility.Visible : Visibility.Collapsed;
            pageIntegrate.Visibility = page == "Integrate" ? Visibility.Visible : Visibility.Collapsed;
            pageActivity.Visibility = page == "Activity" ? Visibility.Visible : Visibility.Collapsed;
            pageUpdates.Visibility = page == "Updates" ? Visibility.Visible : Visibility.Collapsed;

            navSounds.Tag = page == "Sounds" ? "Active" : null;
            navOutput.Tag = page == "Output" ? "Active" : null;
            navConnection.Tag = page == "Connection" ? "Active" : null;
            navIntegrate.Tag = page == "Integrate" ? "Active" : null;
            navActivity.Tag = page == "Activity" ? "Active" : null;
            navUpdates.Tag = page == "Updates" ? "Active" : null;

            if (page == "Integrate") RefreshIntegrateText();
            if (page == "Activity") txtLog.ScrollToEnd();
            if (page == "Updates") RefreshUpdateInfo();
        }

        #endregion

        #region Audio Devices

        /// <summary>
        /// Re-enumerates devices and re-selects the saved one by name. Never saves:
        /// programmatic selection must not overwrite the user's choice.
        /// </summary>
        private void RefreshAudioDevices()
        {
            var devices = AudioPlayer.GetOutputDevices();
            var items = new System.Collections.Generic.List<AudioDevice>
            {
                new AudioDevice { Id = string.Empty, Name = DefaultDeviceLabel }
            };
            items.AddRange(devices);

            var match = AudioPlayer.FindDeviceByName(_config.SelectedAudioDeviceName, devices);

            _suppressDeviceSave = true;
            try
            {
                cboAudioDevice.ItemsSource = items;
                cboAudioDevice.SelectedItem = match.Device ?? items[0];
            }
            finally
            {
                _suppressDeviceSave = false;
            }

            ShowDeviceMatchStatus(match);
        }

        private void ShowDeviceMatchStatus(DeviceMatch match)
        {
            string saved = _config.SelectedAudioDeviceName;
            switch (match.Kind)
            {
                case DeviceMatchKind.Exact:
                    txtDeviceStatus.Text = "Matched by name.";
                    txtDeviceStatus.Foreground = (Brush)FindResource("SuccessTextBrush");
                    txtFooterDevice.Text = match.Device!.Name;
                    break;

                case DeviceMatchKind.Prefix:
                    txtDeviceStatus.Text =
                        $"Saved '{saved}' was not found exactly. Matched '{match.MatchedPrefix}' → '{match.Device!.Name}'.";
                    txtDeviceStatus.Foreground = (Brush)FindResource("SuccessTextBrush");
                    txtFooterDevice.Text = match.Device.Name;
                    break;

                default:
                    if (string.IsNullOrEmpty(saved))
                    {
                        txtDeviceStatus.Text = "Using the Windows default device.";
                        txtDeviceStatus.Foreground = (Brush)FindResource("TextDimBrush");
                    }
                    else
                    {
                        txtDeviceStatus.Text =
                            $"Saved device '{saved}' not found. Using the Windows default until it returns.";
                        txtDeviceStatus.Foreground = (Brush)FindResource("WarningBrush");
                    }
                    txtFooterDevice.Text = DefaultDeviceLabel;
                    break;
            }
        }

        private void BtnRefreshDevices_Click(object sender, RoutedEventArgs e)
        {
            RefreshAudioDevices();
            AppendLog("Audio devices refreshed.");
        }

        private void OnAudioDevicesChanged()
        {
            Dispatcher.BeginInvoke(() =>
            {
                RefreshAudioDevices();
                AppendLog($"Audio devices changed. Output is now: {txtFooterDevice.Text}");
            });
        }

        private void CboAudioDevice_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressDeviceSave) return;
            if (cboAudioDevice.SelectedItem is not AudioDevice device) return;

            // The synthetic default entry has an empty Id; store an empty name for it.
            string name = string.IsNullOrEmpty(device.Id) ? string.Empty : device.Name;
            _config.SelectedAudioDeviceName = name;
            _audioPlayer.SelectedDeviceName = name;
            SaveConfig();

            var kind = string.IsNullOrEmpty(name) ? DeviceMatchKind.Default : DeviceMatchKind.Exact;
            ShowDeviceMatchStatus(new DeviceMatch(string.IsNullOrEmpty(name) ? null : device, kind, name));
            AppendLog($"Output device set to: {device.Name}");
        }

        private void BtnTestAudio_Click(object sender, RoutedEventArgs e)
        {
            var first = _mappings.FirstOrDefault();
            if (first != null && System.IO.File.Exists(first.FilePath))
            {
                _audioPlayer.Play(first.FilePath, first.Volume);
                AppendLog($"Testing audio with: {first.Name}");
            }
            else
            {
                AppendLog("No sounds to test. Add a sound first.");
            }
        }

        private void SldVolume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (txtVolumeLabel == null) return;
            txtVolumeLabel.Text = $"{(int)sldVolume.Value}%";
            _audioPlayer.Volume = (float)(sldVolume.Value / 100.0);
            if (_uiReady) SaveConfig();
        }

        #endregion

        #region Sounds

        private static bool IsAudioFile(string path) =>
            AudioExtensions.Contains(System.IO.Path.GetExtension(path).ToLowerInvariant());

        private void BtnAddSound_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Title = "Choose an audio file",
                Filter = "Audio Files|*.wav;*.mp3;*.aiff;*.aif;*.wma;*.ogg|All Files|*.*"
            };

            if (dlg.ShowDialog() == true)
                BeginAddSound(dlg.FileName);
        }

        /// <summary>Shows the inline confirm panel with the name pre-filled from the file.</summary>
        private void BeginAddSound(string path)
        {
            pnlGenerate.Visibility = Visibility.Collapsed;
            BtnEditCancel_Click(this, new RoutedEventArgs());
            _pendingFilePath = path;
            txtNewFileName.Text = $"Adding {System.IO.Path.GetFileName(path)}";
            txtNewName.Text = System.IO.Path.GetFileNameWithoutExtension(path);
            sldNewVolume.Value = 100;
            pnlNewSound.Visibility = Visibility.Visible;
            ShowPage("Sounds");
            txtNewName.Focus();
            txtNewName.SelectAll();
        }

        private void TxtNewName_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) BtnConfirmAdd_Click(sender, e);
            else if (e.Key == Key.Escape) BtnCancelAdd_Click(sender, e);
        }

        private void BtnConfirmAdd_Click(object sender, RoutedEventArgs e)
        {
            string name = txtNewName.Text.Trim();
            string? path = _pendingFilePath;

            if (string.IsNullOrEmpty(name))
            {
                MessageBox.Show("Please enter a name for the sound.", "Missing name",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path))
            {
                MessageBox.Show("The chosen audio file no longer exists.", "Missing file",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (_mappings.Any(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                MessageBox.Show($"A sound named '{name}' already exists.", "Duplicate",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            try
            {
                string destPath = ConfigManager.AddSound(name, path);
                float volume = (float)(sldNewVolume.Value / 100.0);
                _mappings.Add(new SoundMapping { Name = name, FilePath = destPath, Volume = volume });

                BtnCancelAdd_Click(sender, e);
                SaveConfig();
                AppendLog($"Added sound: '{name}'");
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Failed to copy audio file: {ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnCancelAdd_Click(object sender, RoutedEventArgs e)
        {
            _pendingFilePath = null;
            txtNewName.Text = string.Empty;
            txtNewFileName.Text = string.Empty;
            sldNewVolume.Value = 100;
            pnlNewSound.Visibility = Visibility.Collapsed;
        }

        #region Generate sound (text-to-speech)

        /// <summary>True once the user typed their own name; until then the name follows the words.</summary>
        private bool _genNameEdited;
        private bool _settingGenName;
        private string? _previewWavPath;

        private void BtnGenerateSound_Click(object sender, RoutedEventArgs e)
        {
            BtnCancelAdd_Click(sender, e);
            BtnEditCancel_Click(sender, e);

            if (!LoadVoices(cboVoice))
            {
                MessageBox.Show("No Windows text-to-speech voices are installed.\n\nAdd one in Settings → Time & language → Speech.",
                    "No voices", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _genNameEdited = false;
            txtSpeakText.Text = string.Empty;
            SetGenName(string.Empty);
            pnlGenerate.Visibility = Visibility.Visible;
            ShowPage("Sounds");
            txtSpeakText.Focus();
        }

        private void SetGenName(string value)
        {
            _settingGenName = true;
            txtGenName.Text = value;
            _settingGenName = false;
        }

        private void TxtSpeakText_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (!_genNameEdited) SetGenName(txtSpeakText.Text.Trim());
        }

        private void TxtGenName_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_settingGenName) return;
            // Clearing the name hands it back to the words.
            _genNameEdited = txtGenName.Text.Length > 0;
        }

        private void TxtGenerate_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) BtnConfirmGenerate_Click(sender, e);
            else if (e.Key == Key.Escape) BtnCancelGenerate_Click(sender, e);
        }

        /// <summary>Fills a voice dropdown once. False when Windows has no voices.</summary>
        private static bool LoadVoices(ComboBox combo)
        {
            if (combo.Items.Count == 0)
            {
                var voices = SpeechGenerator.GetVoices();
                combo.ItemsSource = voices;
                if (voices.Count > 0) combo.SelectedIndex = 0;
            }
            return combo.Items.Count > 0;
        }

        private Task<string> SpeakToTempAsync(string text) => SpeakToTempAsync(text, cboVoice);

        private static Task<string> SpeakToTempAsync(string text, ComboBox voiceCombo)
        {
            string? voice = voiceCombo.SelectedItem as string;
            return Task.Run(() => SpeechGenerator.GenerateToTempWav(text, voice));
        }

        private async void BtnPreviewSpeech_Click(object sender, RoutedEventArgs e)
        {
            string text = txtSpeakText.Text.Trim();
            if (text.Length == 0) { txtSpeakText.Focus(); return; }

            btnPreviewSpeech.IsEnabled = false;
            try
            {
                SpeechGenerator.TryDelete(_previewWavPath);
                _previewWavPath = await SpeakToTempAsync(text);
                _audioPlayer.Play(_previewWavPath, 1.0f);
            }
            catch (Exception ex)
            {
                AppendLog($"Could not generate speech: {ex.Message}");
            }
            finally
            {
                btnPreviewSpeech.IsEnabled = true;
            }
        }

        private async void BtnConfirmGenerate_Click(object sender, RoutedEventArgs e)
        {
            string text = txtSpeakText.Text.Trim();
            string name = txtGenName.Text.Trim();

            if (text.Length == 0)
            {
                MessageBox.Show("Type the words you want spoken.", "Nothing to say",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                txtSpeakText.Focus();
                return;
            }
            if (name.Length == 0) name = text;

            if (_mappings.Any(m => m.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                MessageBox.Show($"A sound named '{name}' already exists.", "Duplicate",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            btnConfirmGenerate.IsEnabled = false;
            string? temp = null;
            try
            {
                temp = await SpeakToTempAsync(text);
                string destPath = ConfigManager.AddSound(name, temp);
                _mappings.Add(new SoundMapping { Name = name, FilePath = destPath, Volume = 1.0f });

                BtnCancelGenerate_Click(sender, e);
                SaveConfig();
                AppendLog($"Generated sound: '{name}' (\"{text}\")");
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not generate the sound: {ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                SpeechGenerator.TryDelete(temp);
                btnConfirmGenerate.IsEnabled = true;
            }
        }

        private void BtnCancelGenerate_Click(object sender, RoutedEventArgs e)
        {
            txtSpeakText.Text = string.Empty;
            SetGenName(string.Empty);
            _genNameEdited = false;
            pnlGenerate.Visibility = Visibility.Collapsed;
        }

        #endregion

        #region Edit sound

        /// <summary>The sound open in the edit panel, or null.</summary>
        private SoundMapping? _editing;
        /// <summary>A replacement file chosen in the edit panel, or null to keep the sound.</summary>
        private string? _editNewFile;
        private string? _editPreviewPath;

        private void BtnEditMapping_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not string name) return;
            var mapping = _mappings.FirstOrDefault(m => m.Name == name);
            if (mapping == null) return;

            BtnCancelAdd_Click(sender, e);
            BtnCancelGenerate_Click(sender, e);

            _editing = mapping;
            _editNewFile = null;
            LoadVoices(cboEditVoice);
            txtEditTitle.Text = $"Editing '{mapping.Name}'";
            txtEditName.Text = mapping.Name;
            txtEditSpeak.Text = string.Empty;
            RefreshEditSource();
            pnlEdit.Visibility = Visibility.Visible;
            ShowPage("Sounds");
            txtEditName.Focus();
            txtEditName.SelectAll();
        }

        private void RefreshEditSource()
        {
            if (_editing == null) return;
            string words = txtEditSpeak.Text.Trim();
            if (_editNewFile != null)
                txtEditSource.Text = $"New file: {System.IO.Path.GetFileName(_editNewFile)} (replaces the current sound)";
            else if (words.Length > 0)
                txtEditSource.Text = $"New speech: \"{words}\" (replaces the current sound)";
            else
                txtEditSource.Text = $"Current: {System.IO.Path.GetFileName(_editing.FilePath)}";
            btnEditKeep.Visibility = _editNewFile != null || words.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void BtnEditChooseFile_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Title = "Choose a new audio file",
                Filter = "Audio Files|*.wav;*.mp3;*.aiff;*.aif;*.wma;*.ogg|All Files|*.*"
            };
            if (dlg.ShowDialog() != true) return;
            _editNewFile = dlg.FileName;
            txtEditSpeak.Text = string.Empty; // a file and words are either/or
            RefreshEditSource();
        }

        private void BtnEditKeep_Click(object sender, RoutedEventArgs e)
        {
            _editNewFile = null;
            txtEditSpeak.Text = string.Empty;
            RefreshEditSource();
        }

        private void TxtEditSpeak_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (txtEditSpeak.Text.Trim().Length > 0) _editNewFile = null;
            RefreshEditSource();
        }

        private void TxtEdit_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) BtnEditSave_Click(sender, e);
            else if (e.Key == Key.Escape) BtnEditCancel_Click(sender, e);
        }

        private async void BtnEditPreview_Click(object sender, RoutedEventArgs e)
        {
            if (_editing == null) return;
            string words = txtEditSpeak.Text.Trim();
            if (_editNewFile != null) { _audioPlayer.Play(_editNewFile, _editing.Volume); return; }
            if (words.Length == 0) { _audioPlayer.Play(_editing.FilePath, _editing.Volume); return; }

            if (!LoadVoices(cboEditVoice))
            {
                AppendLog("No Windows text-to-speech voices are installed.");
                return;
            }
            btnEditPreview.IsEnabled = false;
            try
            {
                SpeechGenerator.TryDelete(_editPreviewPath);
                _editPreviewPath = await SpeakToTempAsync(words, cboEditVoice);
                _audioPlayer.Play(_editPreviewPath, _editing.Volume);
            }
            catch (Exception ex)
            {
                AppendLog($"Could not generate speech: {ex.Message}");
            }
            finally
            {
                btnEditPreview.IsEnabled = true;
            }
        }

        private static bool SamePath(string a, string b) =>
            string.Equals(System.IO.Path.GetFullPath(a), System.IO.Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

        private async void BtnEditSave_Click(object sender, RoutedEventArgs e)
        {
            var m = _editing;
            if (m == null) return;

            string newName = txtEditName.Text.Trim();
            if (newName.Length == 0)
            {
                MessageBox.Show("Please enter a name for the sound.", "Missing name",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (_mappings.Any(x => !ReferenceEquals(x, m) && x.Name.Equals(newName, StringComparison.OrdinalIgnoreCase)))
            {
                MessageBox.Show($"A sound named '{newName}' already exists.", "Duplicate",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string words = txtEditSpeak.Text.Trim();
            string? source = _editNewFile;
            string? temp = null;
            string oldPath = m.FilePath;

            btnEditSave.IsEnabled = false;
            try
            {
                if (source == null && words.Length > 0)
                {
                    if (!LoadVoices(cboEditVoice))
                        throw new InvalidOperationException("No Windows text-to-speech voices are installed.");
                    temp = await SpeakToTempAsync(words, cboEditVoice);
                    source = temp;
                }
                if (source != null && SamePath(source, oldPath)) source = null;
                if (source != null && !System.IO.File.Exists(source))
                    throw new System.IO.FileNotFoundException("The chosen audio file no longer exists.");

                string newPath;
                if (source != null)
                {
                    // Copy the new sound in first, then drop the old file if it had another name or type.
                    newPath = ConfigManager.SoundPath(newName, System.IO.Path.GetExtension(source));
                    System.IO.File.Copy(source, newPath, overwrite: true);
                    if (!SamePath(oldPath, newPath) && System.IO.File.Exists(oldPath))
                        System.IO.File.Delete(oldPath);
                }
                else if (newName != m.Name)
                {
                    newPath = ConfigManager.SoundPath(newName, System.IO.Path.GetExtension(oldPath));
                    if (!string.Equals(oldPath, newPath, StringComparison.Ordinal))
                        System.IO.File.Move(oldPath, newPath, overwrite: true);
                }
                else
                {
                    newPath = oldPath;
                }

                int index = _mappings.IndexOf(m);
                var updated = new SoundMapping { Name = newName, FilePath = newPath, Volume = m.Volume };
                if (index >= 0) _mappings[index] = updated; else _mappings.Add(updated);

                BtnEditCancel_Click(sender, e);
                SaveConfig();

                var changes = new System.Collections.Generic.List<string>();
                if (newName != m.Name) changes.Add($"renamed to '{newName}'");
                if (DescribeSoundChange(source, temp, words) is string what) changes.Add(what);
                AppendLog(changes.Count == 0
                    ? $"No changes to '{m.Name}'."
                    : $"Edited '{m.Name}': {string.Join(", ", changes)}");
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not save the sound: {ex.Message}", "Error",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                SpeechGenerator.TryDelete(temp);
                btnEditSave.IsEnabled = true;
            }
        }

        private static string? DescribeSoundChange(string? source, string? temp, string words)
        {
            if (source == null) return null;
            return temp != null ? $"now says \"{words}\"" : $"new file {System.IO.Path.GetFileName(source)}";
        }

        private void BtnEditCancel_Click(object sender, RoutedEventArgs e)
        {
            _editing = null;
            _editNewFile = null;
            SpeechGenerator.TryDelete(_editPreviewPath);
            _editPreviewPath = null;
            txtEditName.Text = string.Empty;
            txtEditSpeak.Text = string.Empty;
            pnlEdit.Visibility = Visibility.Collapsed;
        }

        #endregion

        private void BtnRemoveMapping_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string name)
            {
                var mapping = _mappings.FirstOrDefault(m => m.Name == name);
                if (mapping != null)
                {
                    if (ReferenceEquals(mapping, _editing)) BtnEditCancel_Click(sender, e);
                    ConfigManager.RemoveSound(name);
                    _mappings.Remove(mapping);
                    SaveConfig();
                    AppendLog($"Removed sound: '{name}'");
                }
            }
        }

        private void BtnPlayMapping_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string name)
                PlaySoundByName(name);
        }

        private void SldNewVolume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (txtNewVolumeLabel != null)
                txtNewVolumeLabel.Text = $"{(int)sldNewVolume.Value}%";
        }

        private void SldMappingVolume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (sender is Slider slider && slider.Tag is string name)
            {
                var mapping = _mappings.FirstOrDefault(m => m.Name == name);
                if (mapping != null)
                {
                    mapping.Volume = (float)(slider.Value / 100.0);
                    SaveConfig();
                }
            }
        }

        private void Window_DragOver(object sender, DragEventArgs e)
        {
            e.Effects = DragEventArgs_HasAudio(e) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        private void Window_Drop(object sender, DragEventArgs e)
        {
            if (!DragEventArgs_HasAudio(e)) return;
            var files = (string[])e.Data.GetData(DataFormats.FileDrop);
            var first = files.FirstOrDefault(IsAudioFile);
            if (first != null)
            {
                ShowWindow();
                BeginAddSound(first);
            }
            e.Handled = true;
        }

        private static bool DragEventArgs_HasAudio(DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return false;
            return e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Any(IsAudioFile);
        }

        #endregion

        #region WebSocket Connection

        private void ConnectionField_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_uiReady) RefreshIntegrateText();
        }

        private async void BtnConnect_Click(object sender, RoutedEventArgs e)
        {
            if (_isConnected)
            {
                await _wsClient.DisconnectAsync();
            }
            else
            {
                string url = txtWebSocketUrl.Text.Trim();
                if (string.IsNullOrEmpty(url))
                {
                    MessageBox.Show("Please enter a WebSocket URL.", "Missing URL",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                SaveConfig();
                txtFooterHost.Text = HostLabel(url);
                _wsClient.Pin = _config.Pin;
                await _wsClient.ConnectAsync(url);
            }
        }

        private void OnMessageReceived(string message)
        {
            Dispatcher.BeginInvoke(() => ProcessMessage(message));
        }

        private void ProcessMessage(string message)
        {
            // Supported formats:
            //   "Play <name>"
            //   Just "<name>" (direct match)
            //   JSON: { "sound": "<name>" } / { "name": ... } / { "play": ... }

            string? soundName = null;

            if (message.StartsWith("Play ", StringComparison.OrdinalIgnoreCase))
            {
                soundName = message.Substring(5).Trim();
            }
            else if (message.TrimStart().StartsWith("{"))
            {
                try
                {
                    var obj = Newtonsoft.Json.Linq.JObject.Parse(message);
                    soundName = obj["sound"]?.ToString()
                             ?? obj["name"]?.ToString()
                             ?? obj["play"]?.ToString();
                }
                catch { /* Not valid JSON, fall through */ }
            }

            if (string.IsNullOrEmpty(soundName))
                soundName = message.Trim();

            // "den/n97z3pa2": the part after the last '/' is a channel (PIN). Play
            // "den" only when that channel is the one this app is on. Sound names
            // are file names, so they can never contain '/' themselves.
            int slash = soundName.LastIndexOf('/');
            if (slash >= 0)
            {
                string channel = soundName[(slash + 1)..].Trim();
                soundName = soundName[..slash].Trim();
                string myChannel = (_config.Pin ?? string.Empty).Trim();
                if (!channel.Equals(myChannel, StringComparison.OrdinalIgnoreCase))
                {
                    AppendLog($"⚠ Ignored '{soundName}': it was for channel {channel}, this app is on {(myChannel.Length > 0 ? myChannel : "no channel")}");
                    return;
                }
            }

            PlaySoundByName(soundName);
        }

        private void PlaySoundByName(string name)
        {
            var mapping = _mappings.FirstOrDefault(m =>
                m.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

            if (mapping != null)
            {
                AppendLog($"▶ Playing: {mapping.Name}");
                _audioPlayer.Play(mapping.FilePath, mapping.Volume);
            }
            else
            {
                AppendLog($"⚠ No sound named: '{name}'");
            }
        }

        private void OnStateChanged(ConnectionState state)
        {
            Dispatcher.BeginInvoke(() =>
            {
                Brush dot;
                string text;

                switch (state)
                {
                    case ConnectionState.Connected:
                        dot = (Brush)FindResource("SuccessBrush");
                        text = "Connected";
                        btnConnect.Content = "Disconnect";
                        _isConnected = true;
                        break;

                    case ConnectionState.Connecting:
                        dot = (Brush)FindResource("WarningBrush");
                        text = "Connecting...";
                        btnConnect.Content = "Cancel";
                        _isConnected = true;
                        break;

                    case ConnectionState.Reconnecting:
                        dot = (Brush)FindResource("WarningBrush");
                        text = "Reconnecting...";
                        btnConnect.Content = "Cancel";
                        _isConnected = true;
                        break;

                    default:
                        dot = (Brush)FindResource("ErrorBrush");
                        text = "Disconnected";
                        btnConnect.Content = "Connect";
                        _isConnected = false;
                        break;
                }

                StatusDot.Fill = dot;
                StatusText.Text = text;
                ConnDot.Fill = dot;
                txtConnStatus.Text = text;
                txtWebSocketUrl.IsEnabled = !_isConnected;
                txtPin.IsEnabled = !_isConnected;
            });
        }

        private void OnError(string error)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (!IsVisible && _notifyIcon != null)
                {
                    _notifyIcon.ShowBalloonTip(
                        3000,
                        "bingbong - Connection Error",
                        error,
                        System.Windows.Forms.ToolTipIcon.Warning
                    );
                }
            });
        }

        private void OnLog(string message)
        {
            Dispatcher.BeginInvoke(() => AppendLog(message));
        }

        private static string HostLabel(string wsUrl)
        {
            if (Uri.TryCreate(wsUrl, UriKind.Absolute, out var uri))
                return uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
            return wsUrl;
        }

        #endregion

        #region Integrate

        private void RefreshExampleSounds()
        {
            if (cboExampleSound == null) return;

            var current = cboExampleSound.SelectedItem as string;
            var names = _mappings.Select(m => m.Name).ToList();
            cboExampleSound.ItemsSource = names;
            cboExampleSound.SelectedItem = current != null && names.Contains(current)
                ? current
                : names.FirstOrDefault();
        }

        private void CboExampleSound_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_uiReady) RefreshIntegrateText();
        }

        private void TxtTriggerBase_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_uiReady) RefreshIntegrateText();
        }

        private string CurrentHttpBase() =>
            string.IsNullOrWhiteSpace(txtTriggerBase.Text)
                ? DeriveHttpBase(txtWebSocketUrl.Text.Trim())
                : txtTriggerBase.Text.Trim().TrimEnd('/');

        private static readonly System.Net.Http.HttpClient PinHttp = new() { Timeout = TimeSpan.FromSeconds(15) };

        /// <summary>
        /// Asks the server for a new PIN (POST /bingbong/new-pin), switches this app to it
        /// and reconnects, so triggers ending in that PIN reach this computer only.
        /// </summary>
        private async void BtnGeneratePin_Click(object sender, RoutedEventArgs e)
        {
            string oldPin = txtPin.Text.Trim();
            if (!string.IsNullOrEmpty(oldPin) &&
                MessageBox.Show(
                    $"Switch this computer from PIN {oldPin} to a new PIN?\n\n" +
                    "Webhooks that use the old PIN will stop reaching this computer until you update them.",
                    "Generate PIN", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
                return;

            string url = $"{CurrentHttpBase()}/bingbong/new-pin";
            btnGeneratePin.IsEnabled = false;
            try
            {
                using var response = await PinHttp.PostAsync(url, null);
                string body = await response.Content.ReadAsStringAsync();
                if (!response.IsSuccessStatusCode)
                    throw new Exception($"{(int)response.StatusCode} {response.ReasonPhrase}");

                string? pin = Newtonsoft.Json.Linq.JObject.Parse(body)["pin"]?.ToString();
                if (string.IsNullOrEmpty(pin))
                    throw new Exception("the server did not return a PIN (is it older than this app?)");

                txtPin.Text = pin;
                SaveConfig();
                AppendLog($"New PIN {pin} saved. Update your webhooks to end in /{pin}.");

                if (_isConnected)
                {
                    await _wsClient.DisconnectAsync();
                    _wsClient.Pin = _config.Pin;
                    await _wsClient.ConnectAsync(_config.WebSocketUrl);
                }
            }
            catch (Exception ex)
            {
                AppendLog($"Could not generate a PIN from {url}: {ex.Message}");
                MessageBox.Show($"Could not get a PIN from {url}:\n\n{ex.Message}", "Generate PIN",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                btnGeneratePin.IsEnabled = true;
            }
        }

        // Ports from the shipped server/.env; the vhost proxies to these.
        private const int ServerHttpPort = 3260;
        private const int ServerWsPort = 3261;

        /// <summary>
        /// Guess the HTTP trigger address from the WebSocket URL. A real host is expected
        /// to sit behind nginx (see the vhost card), so the trigger URL has no port.
        /// Only a loopback address talks to the server directly on its HTTP port.
        /// </summary>
        private static string DeriveHttpBase(string wsUrl)
        {
            if (!Uri.TryCreate(wsUrl, UriKind.Absolute, out var uri))
                return $"http://localhost:{ServerHttpPort}";

            string scheme = uri.Scheme.Equals("wss", StringComparison.OrdinalIgnoreCase) ? "https" : "http";
            if (uri.IsLoopback)
                return $"{scheme}://{uri.Host}:{(uri.Port == 8080 ? 3000 : ServerHttpPort)}";
            return $"{scheme}://{uri.Host}";
        }

        /// <summary>
        /// The nginx server block that routes /bingbong/ (and the WebSocket, when the app
        /// connects through nginx rather than straight to the WS port) to the server.
        /// </summary>
        private static string BuildVhost(string httpBase, string wsUrl)
        {
            Uri.TryCreate(httpBase, UriKind.Absolute, out var http);
            Uri.TryCreate(wsUrl, UriKind.Absolute, out var ws);
            string host = http?.Host ?? "bingbong.example.com";
            bool https = http?.Scheme == Uri.UriSchemeHttps;

            var sb = new System.Text.StringBuilder();
            sb.Append("server {\n");
            if (https)
            {
                sb.Append("    listen 443 ssl;\n");
                sb.Append($"    server_name {host};\n");
                sb.Append($"    ssl_certificate     /etc/letsencrypt/live/{host}/fullchain.pem;\n");
                sb.Append($"    ssl_certificate_key /etc/letsencrypt/live/{host}/privkey.pem;\n");
            }
            else
            {
                sb.Append("    listen 80;\n");
                sb.Append($"    server_name {host};\n");
            }
            sb.Append('\n');
            sb.Append("    # Trigger URL: /bingbong/<sound>\n");
            sb.Append("    location /bingbong/ {\n");
            sb.Append($"        proxy_pass http://127.0.0.1:{ServerHttpPort};\n");
            sb.Append("        proxy_set_header Host $host;\n");
            sb.Append("        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;\n");
            sb.Append("    }\n");

            if (ws != null && ws.IsDefaultPort)
            {
                string path = ws.AbsolutePath;
                sb.Append('\n');
                sb.Append("    # WebSocket the desktop app connects to\n");
                sb.Append(path == "/" ? "    location / {\n" : $"    location = {path} {{\n");
                sb.Append($"        proxy_pass http://127.0.0.1:{ServerWsPort};\n");
                sb.Append("        proxy_http_version 1.1;\n");
                sb.Append("        proxy_set_header Upgrade $http_upgrade;\n");
                sb.Append("        proxy_set_header Connection \"upgrade\";\n");
                sb.Append("        proxy_set_header Host $host;\n");
                sb.Append("        proxy_read_timeout 1h;\n");
                sb.Append("    }\n");
            }
            else if (ws != null)
            {
                sb.Append('\n');
                sb.Append($"    # The app connects straight to port {ws.Port}, so nginx does not route the WebSocket.\n");
            }
            sb.Append('}');
            return sb.ToString();
        }

        private void RefreshIntegrateText()
        {
            if (!_uiReady || txtSnipUrl == null) return;

            string wsUrl = txtWebSocketUrl.Text.Trim();
            string pin = txtPin.Text.Trim();
            string httpBase = CurrentHttpBase();
            string sound = cboExampleSound.SelectedItem as string
                           ?? _mappings.FirstOrDefault()?.Name
                           ?? "bing_bong";

            string wsWithPin = string.IsNullOrEmpty(pin)
                ? wsUrl
                : $"{wsUrl}{(wsUrl.Contains('?') ? '&' : '?')}pin={Uri.EscapeDataString(pin)}";

            string triggerUrl = string.IsNullOrEmpty(pin)
                ? $"{httpBase}/bingbong/{sound}"
                : $"{httpBase}/bingbong/{sound}/{Uri.EscapeDataString(pin)}";

            txtPinStatus.Text = string.IsNullOrEmpty(pin)
                ? "No PIN set. Generate one so only triggers that include it reach this computer."
                : $"{pin}: triggers ending in this PIN reach every bingbong connected with it.";

            txtSnipUrl.Text = triggerUrl;
            txtSnipCurl.Text = $"curl {triggerUrl}";
            txtSnipFetch.Text = $"await fetch('{triggerUrl}');";
            txtSnipListen.Text =
                "const WebSocket = require('ws');\n" +
                "\n" +
                "// Same address and PIN as this app uses\n" +
                $"const ws = new WebSocket('{wsWithPin}');\n" +
                "\n" +
                "ws.on('open', () => console.log('Connected to bingbong'));\n" +
                "\n" +
                "ws.on('message', (data) => {\n" +
                $"  const msg = String(data);        // e.g. \"Play {sound}\"\n" +
                "  if (msg.startsWith('Play ')) {\n" +
                $"    const sound = msg.slice(5);    // \"{sound}\"\n" +
                "    console.log('Play sound:', sound);\n" +
                "  }\n" +
                "});";

            txtSnipVhost.Text = BuildVhost(httpBase, wsUrl);

            txtPlain1.Text = "1. Your shop, script, or automation hits the trigger URL when something happens.";
            txtPlain2.Text = string.IsNullOrEmpty(pin)
                ? $"2. The bingbong server tells every connected computer \"Play {sound}\"."
                : $"2. The bingbong server tells every computer connected with PIN {pin} \"Play {sound}\".";
            txtPlain3.Text = $"3. Each computer plays the file named {sound} on its chosen speakers.";

            if (string.IsNullOrWhiteSpace(txtTriggerBase.Text))
                txtTriggerBase.ToolTip = $"Derived from the WebSocket URL: {httpBase}. Type an address here if your server is reached differently.";
        }

        private void BtnCopy_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn) return;

            TextBox? source = (btn.Tag as string) switch
            {
                "url" => txtSnipUrl,
                "curl" => txtSnipCurl,
                "fetch" => txtSnipFetch,
                "listen" => txtSnipListen,
                "vhost" => txtSnipVhost,
                _ => null
            };
            if (source == null) return;

            try
            {
                Clipboard.SetText(source.Text);
            }
            catch (Exception ex)
            {
                AppendLog($"Could not copy to clipboard: {ex.Message}");
                return;
            }

            var original = btn.Content;
            btn.Content = "Copied";
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
            timer.Tick += (s, args) =>
            {
                btn.Content = original;
                timer.Stop();
            };
            timer.Start();
        }

        #endregion

        #region Log

        private void AppendLog(string message)
        {
            string timestamped = message.StartsWith("[")
                ? message
                : $"[{DateTime.Now:HH:mm:ss}] {message}";

            txtLog.AppendText(timestamped + Environment.NewLine);
            txtLog.ScrollToEnd();

            // Keep log from growing unbounded
            if (txtLog.Text.Length > 50000)
            {
                txtLog.Text = txtLog.Text.Substring(txtLog.Text.Length - 30000);
            }
        }

        private void BtnClearLog_Click(object sender, RoutedEventArgs e)
        {
            txtLog.Clear();
        }

        #endregion

        #region Updates

        private void ChkAutoUpdate_Changed(object sender, RoutedEventArgs e)
        {
            if (!_uiReady) return;
            SaveConfig();
            AppendLog(_config.AutoUpdate ? "Automatic updates turned on." : "Automatic updates turned off.");
        }

        private void OnUpdateChecked(UpdateCheckResult r)
        {
            _config.LastUpdateCheck = r.At;
            _config.LastUpdateError = r.Error ?? string.Empty;
            if (r.Error == null) _config.LatestReleaseTag = r.Latest?.Tag ?? string.Empty;
            ConfigManager.Save(_config);
            RefreshUpdateInfo();
        }

        private void RefreshUpdateInfo()
        {
            txtCurrentVersion.Text = $"v{UpdateService.CurrentVersionText}";

            string tag = _config.LatestReleaseTag;
            if (string.IsNullOrEmpty(tag))
            {
                txtLatestVersion.Text = "Not known yet";
                txtLatestVersion.Foreground = (Brush)FindResource("TextDimBrush");
            }
            else
            {
                bool newer = Version.TryParse(tag.TrimStart('v', 'V'), out var v) &&
                             new Version(v.Major, v.Minor, Math.Max(v.Build, 0)) > UpdateService.CurrentVersion;
                txtLatestVersion.Text = newer ? $"{tag}  (newer than this one)" : $"{tag}  (you're up to date)";
                txtLatestVersion.Foreground = (Brush)FindResource(newer ? "WarningBrush" : "SuccessTextBrush");
            }

            if (_config.LastUpdateCheck is not DateTime at)
            {
                txtLastChecked.Text = "Never";
            }
            else
            {
                txtLastChecked.Text = at.ToString("ddd MMM d, yyyy 'at' h:mm tt") +
                    (string.IsNullOrEmpty(_config.LastUpdateError) ? "" : $"  (failed: {_config.LastUpdateError})");
            }
            txtLastChecked.Foreground = (Brush)FindResource(
                string.IsNullOrEmpty(_config.LastUpdateError) ? "TextBrush" : "WarningBrush");
        }

        private async void BtnCheckUpdate_Click(object sender, RoutedEventArgs e)
        {
            btnCheckUpdate.IsEnabled = false;
            txtUpdateStatus.Text = "Checking GitHub…";
            try
            {
                var msg = await _updater.CheckAndInstallAsync(force: true) ?? "No update needed.";
                txtUpdateStatus.Text = msg;
                AppendLog(msg);
            }
            finally
            {
                btnCheckUpdate.IsEnabled = true;
            }
        }

        #endregion

        #region Launch at Startup

        private static bool GetLaunchAtStartup()
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
            return key?.GetValue(AppName) != null;
        }

        private static void SetLaunchAtStartup(bool enable)
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key == null) return;
            if (enable)
                key.SetValue(AppName, $"\"{Environment.ProcessPath}\" {App.MinimizedArg}");
            else
                key.DeleteValue(AppName, throwOnMissingValue: false);
        }

        private void ChkLaunchAtStartup_Changed(object sender, RoutedEventArgs e)
        {
            SetLaunchAtStartup(chkLaunchAtStartup.IsChecked ?? false);
        }

        #endregion

        #region Window Events

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            e.Cancel = true;
            Hide();
        }

        private void Window_StateChanged(object sender, EventArgs e)
        {
            if (WindowState == WindowState.Minimized)
            {
                Hide();
            }
        }

        #endregion
    }
}
