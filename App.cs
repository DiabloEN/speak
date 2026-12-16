using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Rectangle = System.Windows.Shapes.Rectangle;
using System.Windows.Threading;
using Microsoft.Win32;

[assembly: AssemblyTitle("ГОВОРИ!")]
[assembly: AssemblyDescription("Расшифровка аудио и видео")]
[assembly: AssemblyFileVersion("1.6.12.0")]

namespace Govori
{
    public sealed class Job : INotifyPropertyChanged
    {
        private UiMessage label;
        private string error;
        private bool playing;
        private Job[] transcripts = new Job[0];
        private FrameworkElement player;
        public string Id { get; set; }
        public string Name { get; set; }
        public string Path { get; set; }
        public string SourceId { get; set; }
        public string Model { get; set; }
        public decimal? Cost { get; set; }
        public bool FromMicrophone { get; set; }
        public bool? NoSpeech { get; set; }
        [ScriptIgnore] public bool IsLiveCapture { get; set; }
        [ScriptIgnore] public bool IsSavedRecording { get; internal set; }
        [ScriptIgnore] public bool IsPlaying { get { return playing; } internal set { playing = value; Changed("IsPlaying"); } }
        [ScriptIgnore] public DateTime? RecordedAt { get; internal set; }
        [ScriptIgnore] public int RecordingNumber { get; internal set; }
        [ScriptIgnore] public bool AudioRemoved { get; internal set; }
        [ScriptIgnore] public string DisplayName { get { return RecordingNumber > 0 ? "REC " + RecordingNumber.ToString("D2", CultureInfo.InvariantCulture) : Name; } }
        [ScriptIgnore] public string RecordingDate { get { return RecordedAt.HasValue ? RecordedAt.Value.ToString("dd.MM.yy · HH:mm", CultureInfo.InvariantCulture) : null; } }
        [ScriptIgnore] public bool CanPlay { get { return !IsLiveCapture && !AudioRemoved && !String.IsNullOrEmpty(Path) && File.Exists(Path); } }
        [ScriptIgnore] public bool HasTranscript { get { return transcripts.Length > 0; } }
        [ScriptIgnore] public Job[] Transcripts { get { return transcripts; } internal set { transcripts = value; Changed("Transcripts"); } }
        [ScriptIgnore] public string TranscriptDetail
        {
            get { return (Model ?? "") + (Cost.HasValue ? " · ≈ " + Desktop.CostLabel(Cost.Value) : ""); }
        }
        [ScriptIgnore] public FrameworkElement Player { get { return player; } internal set { player = value; Changed("Player"); } }
        internal void MediaChanged() { Changed("CanPlay"); Changed("Path"); Changed("AudioRemoved"); }
        public string Label { get { return label == null ? null : label.ToString(); } set { SetLabel(value); } }
        public string Error { get { return Diagnostic.Display(error); } set { error = value; Changed("Error"); } }
        internal string RawError { get { return error; } }
        internal void SetLabel(string text, params object[] args) { label = new UiMessage(text, args); Changed("Label"); }
        internal void LanguageChanged() { Changed("Label"); Changed("Error"); }
        public event PropertyChangedEventHandler PropertyChanged;
        private void Changed(string property) { if (PropertyChanged != null) PropertyChanged(this, new PropertyChangedEventArgs(property)); }
    }

    internal static class Program
    {
        [STAThread]
        public static void Main(string[] files)
        {
            if (Updates.TryRunWorker(files)) return;
            if (Updates.IsInstalling())
            {
                UiLanguage.Load(Path.Combine(Desktop.DefaultDataDirectory, "ui-language.txt"));
                MessageBox.Show(UiLanguage.Text("Обновление устанавливается. Приложение откроется автоматически."), UiLanguage.AppName);
                return;
            }

            using (var mutex = new Mutex(false, @"Local\Govori.WhisperDnd"))
            {
                bool owned;
                try { owned = mutex.WaitOne(0); }
                catch (AbandonedMutexException) { owned = true; }
                if (!owned)
                {
                    UiLanguage.Load(Path.Combine(Desktop.DefaultDataDirectory, "ui-language.txt"));
                    MessageBox.Show(UiLanguage.Text("ГОВОРИ! уже запущено. Перетащите файлы в открытое окно."), UiLanguage.AppName);
                    return;
                }
                try
                {
                    var app = new Application();
                    UpdateSession resume = Updates.ReadSession(ref files);
                    var window = new Desktop(files, resume: resume);
                    Task.Run((Action)Updates.ClearOldDownloads);
                    app.Run(window.Window);
                }
                catch (Exception error)
                {
                    var failure = error as Diagnostic ?? new Diagnostic("APP-STARTUP", "ГОВОРИ! не смогло открыть окно или продолжить работу. Перезапустите приложение. Если сбой повторится, скопируйте сообщение сочетанием Ctrl+C.", Diagnostic.Details(error));
                    MessageBox.Show(Diagnostic.Display(failure.Message), UiLanguage.AppName, MessageBoxButton.OK, MessageBoxImage.Error);
                }
                finally { mutex.ReleaseMutex(); }
            }
        }
    }

    internal sealed class LibrarySettings
    {
        public Dictionary<string, int> Numbers { get; set; }
        public string[] RemovedAudio { get; set; }
    }

    internal sealed class Desktop
    {
        private static readonly Encoding Utf8 = new UTF8Encoding(false);
        private static readonly Brush DropPaper = MakeBrush("#F1EBDB");
        private static readonly Brush Ink = MakeBrush("#181715");
        private static readonly Brush Lime = MakeBrush("#DAF85A");
        private static readonly Brush Pink = MakeBrush("#FFC2DD");
        private static readonly Brush RecordingPink = MakeBrush("#FFA3BC");
        private static readonly int[] WaveHeights = { 5, 10, 16, 27, 16, 10, 21, 15, 6 };
        private readonly ObservableCollection<Job> queue = new ObservableCollection<Job>();
        private readonly ObservableCollection<Job> history = new ObservableCollection<Job>();
        private readonly ObservableCollection<Job> recordings = new ObservableCollection<Job>();
        private readonly ObservableCollection<Job> items = new ObservableCollection<Job>();
        private readonly Dictionary<string, int> recordingNumbers = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> removedAudio = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private int nextRecordingNumber = 1;
        private bool librarySettingsReadable = true;
        private readonly FrameworkElement playbackPanel;
        private readonly JavaScriptSerializer json = new JavaScriptSerializer();
        private readonly string data;
        private readonly List<Rectangle> bars = new List<Rectangle>();
        private readonly Stopwatch motionTime = new Stopwatch();
        private readonly DispatcherTimer recordingAnimation;
        private bool renderingTranscription;
        private int transcriptionFrame;
        private readonly DispatcherTimer recordTimer;
        private readonly DispatcherTimer playbackTimer;
        private readonly Stopwatch recordClock = new Stopwatch();
        private readonly IdleMascot idleMascot;
        private readonly CassetteFilm film = new CassetteFilm();
        private CancellationTokenSource stop;
        private MicrophoneRecording microphone;
        private RecordingInput recordingInput;
        private string defaultRecordingInputName;
        private Job recordingJob;
        private MediaPlayer recordingPlayer;
        private Job playingRecording;
        private TimeSpan playbackDuration;
        private bool updatingPlaybackTimeline, draggingPlaybackTimeline;
        private bool recordingPaused, changingRecordingPause;
        private bool stoppingRecording, closeAfterRecording;
        private CloudModel[] models = new CloudModel[0];
        private bool closing;
        private bool cloudBusy;
        private bool cloudLoaded;
        private UiMessage cloudStatus;
        private UiMessage footer = new UiMessage("Временное аудио хранится только в памяти");
        private string hero = "ГОТОВ К РАБОТЕ";
        private string progressName = "Ход распознавания";
        private string statusDiagnostic;
        private string cloudDiagnostic;
        private GpuInfo gpu;
        private Task<GpuInfo> gpuTask;
        private Updates.Package availableUpdate;
        private CancellationTokenSource updateDownload;
        private bool checkingUpdate;
        private int updatePercent;
        private string resumeModel;
        private string librarySettingsPath { get { return Path.Combine(data, "recording-library.json"); } }
        private string historyPath { get { return Path.Combine(data, "history"); } }
        private string queuePath { get { return Path.Combine(data, "queue"); } }
        private string recordingsPath { get { return Path.Combine(data, "recordings"); } }
        private string keyPath { get { return Path.Combine(data, "openai.dpapi"); } }
        private string languagePath { get { return Path.Combine(data, "ui-language.txt"); } }
        internal static string DefaultDataDirectory
        { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Govori"); } }
        internal Window Window { get; private set; }

        internal Desktop(string[] files, string dataDirectory = null, UpdateSession resume = null)
        {
            data = dataDirectory ?? DefaultDataDirectory;
            UiLanguage.Load(languagePath);
            Window = (Window)Load("Main.xaml");
            UiLanguage.Apply(Window);
            Window.Icon = LogoImage(64);
            Get<ContentControl>("HeaderLogo").Content = Load("Logo.xaml");
            idleMascot = new IdleMascot(film);
            Get<ContentControl>("MascotHost").Content = new Viewbox
            { Child = film, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            foreach (int height in WaveHeights)
            {
                var bar = new Rectangle { Width = 4, Height = height, Fill = Ink, RadiusX = 1.5, RadiusY = 1.5 };
                Canvas.SetLeft(bar, bars.Count * 8 + 1);
                Canvas.SetTop(bar, (30 - bar.Height) / 2);
                Get<Canvas>("Wave").Children.Add(bar);
                bars.Add(bar);
            }
            recordingAnimation = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(42) };
            recordingAnimation.Tick += (s, e) =>
            {
                if (recordClock.IsRunning)
                    film.SetRecordingFrame((int)(recordClock.Elapsed.TotalSeconds * CassetteFilm.Fps));
            };
            recordTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            recordTimer.Tick += (s, e) => RefreshRecordingTime();
            playbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            playbackTimer.Tick += (s, e) => RefreshPlaybackPosition();
            playbackPanel = (FrameworkElement)((DataTemplate)Window.Resources["InlinePlayback"]).LoadContent();
            var playbackTimeline = Playback<Slider>("PlaybackTimeline");
            playbackTimeline.ValueChanged += (s, e) =>
            {
                if (updatingPlaybackTimeline || playbackDuration == TimeSpan.Zero) return;
                if (draggingPlaybackTimeline) SetPlaybackTimes(TimeSpan.FromSeconds(e.NewValue));
                else SeekRecordingPlayback(e.NewValue);
            };
            playbackTimeline.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((s, e) => draggingPlaybackTimeline = true));
            playbackTimeline.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((s, e) =>
            {
                draggingPlaybackTimeline = false;
                if (e.Canceled) RefreshPlaybackPosition();
                else SeekRecordingPlayback(playbackTimeline.Value);
            }));
            playbackTimeline.MouseEnter += (s, e) => ShowPlaybackPreview(playbackTimeline, e.GetPosition(playbackTimeline));
            playbackTimeline.PreviewMouseMove += (s, e) => ShowPlaybackPreview(playbackTimeline, e.GetPosition(playbackTimeline));
            playbackTimeline.MouseLeave += (s, e) => Playback<Popup>("PlaybackPreview").IsOpen = false;
            Window.Deactivated += (s, e) => Playback<Popup>("PlaybackPreview").IsOpen = false;

            var languageMenu = Get<Button>("UiLanguageButton");
            languageMenu.Click += (s, e) =>
            {
                languageMenu.ContextMenu.PlacementTarget = languageMenu;
                languageMenu.ContextMenu.IsOpen = true;
            };
            foreach (MenuItem item in languageMenu.ContextMenu.Items)
                item.Click += (s, e) => ChangeInterfaceLanguage((string)((MenuItem)s).Tag);
            RefreshLanguageMenu();
            if (dataDirectory == null && Updates.IsInstalled())
            {
                var updateButton = Get<Button>("UpdateButton");
                updateButton.Visibility = Visibility.Visible;
                updateButton.Click += async (s, e) => await UpdateClicked();
                Window.Loaded += async (s, e) => await CheckUpdate(false);
            }
            Get<Button>("MinButton").Click += (s, e) => Window.WindowState = WindowState.Minimized;
            Get<Button>("MaxButton").Click += (s, e) => Window.WindowState = Window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            Get<Button>("CloseButton").Click += (s, e) => Window.Close();
            Get<Button>("OpenButton").Click += (s, e) => PickFiles();
            Get<Grid>("DropBox").MouseLeftButtonUp += (s, e) => PickFiles();
            Get<Grid>("DropBox").KeyDown += (s, e) => { if (e.Key == Key.Space || e.Key == Key.Enter) { PickFiles(); e.Handled = true; } };
            Window.PreviewKeyDown += (s, e) =>
            {
                if (e.Key == Key.O && Keyboard.Modifiers == ModifierKeys.Control) { PickFiles(); e.Handled = true; }
            };
            Window.PreviewDragOver += OnDrag;
            Window.PreviewMouseMove += (s, e) => { if (stop == null && microphone == null) idleMascot.PointAt(e.GetPosition(film)); };
            Window.MouseLeave += (s, e) => { if (stop == null && microphone == null) idleMascot.PointAt(null); };
            Window.DragLeave += (s, e) => BrushDrop(false);
            Window.PreviewDrop += OnDrop;
            Window.Closing += OnClose;
            Window.StateChanged += (s, e) =>
            {
                UpdateTranscriptionRendering();
                if (Window.WindowState == WindowState.Minimized) idleMascot.Pause();
                else if (microphone == null && stop == null) ResumeIdle();
            };
            Get<RadioButton>("GpuMode").Checked += (s, e) => RefreshMode();
            Get<RadioButton>("ApiMode").Checked += async (s, e) => { RefreshMode(); if (!cloudLoaded) await ReloadModels(false); };
            Get<ComboBox>("LocalModels").SelectionChanged += (s, e) => RefreshMode();
            Get<Button>("GpuSetup").Click += async (s, e) => ShowGpu(await EnsureGpu());
            Window.Loaded += async (s, e) => { ResumeIdle(); await EnsureGpu(); };
            Get<ComboBox>("ApiModels").SelectionChanged += (s, e) => Refresh();
            Get<ListBox>("JobsList").SelectionChanged += (s, e) => Refresh();
            Get<Button>("SettingsButton").Click += async (s, e) => { if (EditKey()) await ReloadModels(true); };
            Get<Button>("RunButton").Click += async (s, e) => await RunQueue();
            Get<Button>("RecordButton").Click += async (s, e) => await RecordAudio();
            var inputButton = Get<Button>("RecordingInputButton");
            var inputMenu = inputButton.ContextMenu;
            inputMenu.Opened += (s, e) => PopulateRecordingInputs(inputMenu);
            inputButton.Click += (s, e) =>
            {
                inputMenu.PlacementTarget = inputButton;
                inputMenu.IsOpen = true;
            };
            Get<Button>("PauseRecordingButton").Click += async (s, e) => await ToggleRecordingPause();
            Get<Button>("StopRecordingButton").Click += (s, e) => StopRecording();
            Playback<Button>("PlaybackToggle").Click += (s, e) => TogglePlaybackPause();
            Get<ListBox>("JobsList").AddHandler(Button.ClickEvent, new RoutedEventHandler(JobButtonClicked), true);
            Get<Button>("ErrorButton").Click += (s, e) => ShowDiagnostic(Selected.RawError);
            Get<Button>("StatusError").Click += (s, e) => ShowDiagnostic(statusDiagnostic);
            try { LoadHistory(); }
            catch (Exception error)
            {
                SetFailure(Diagnostic.FileOperation("HISTORY-READ", "Не удалось прочитать историю.", error,
                    "Проверьте доступ к папке %LOCALAPPDATA%\\Govori\\history.").Message);
            }
            Clean();
            LoadQueue();
            try { LoadRecordings(); }
            catch (Exception error)
            {
                SetFailure(Diagnostic.FileOperation("MIC-LIST", "Не удалось открыть сохранённые записи.", error,
                    "Проверьте доступ к папке %LOCALAPPDATA%\\Govori\\recordings.").Message);
            }
            foreach (Job job in recordings.Concat(queue).Concat(history))
                if (!items.Any(item => SameSource(item, job))) items.Add(job);
            LoadLibrarySettings();
            foreach (Job job in items.ToArray())
            {
                job.AudioRemoved = !job.IsSavedRecording && removedAudio.Contains(AudioKey(job));
                if (!job.AudioRemoved && !job.CanPlay)
                {
                    Job relocated = history.FirstOrDefault(result => SameSource(result, job) && result.CanPlay);
                    if (relocated != null)
                    {
                        job.SourceId = relocated.SourceId;
                        job.Path = relocated.Path;
                    }
                }
                if (job.FromMicrophone && job.RecordedAt == null) job.RecordedAt = RecordingTimestamp(job.Path);
                RefreshResult(job);
                if (job.AudioRemoved && !job.HasTranscript) items.Remove(job);
            }
            AssignRecordingNumbers(items);
            Get<ListBox>("JobsList").ItemsSource = items;
            Refresh();
            AddFiles(files);
            if (resume != null) RestoreUpdateSession(resume);
        }

        private static object Load(string resource)
        {
            using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource))
                return XamlReader.Load(stream);
        }

        internal static BitmapSource LogoImage(int size)
        {
            var logo = (Viewbox)Load("Logo.xaml");
            logo.Measure(new Size(size, size));
            logo.Arrange(new Rect(0, 0, size, size));
            var bitmap = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(logo);
            return bitmap;
        }

        private T Get<T>(string name) where T : class { return (T)Window.FindName(name); }
        private Job Selected { get { return Get<ListBox>("JobsList").SelectedItem as Job; } }
        private T Playback<T>(string name) where T : class { return (T)playbackPanel.FindName(name); }
        private bool IsApi { get { return Get<RadioButton>("ApiMode").IsChecked == true; } }
        private string LocalModel
        {
            get
            {
                var selected = Get<ComboBox>("LocalModels").SelectedItem as ComboBoxItem;
                return selected == null ? "gpu" : (string)selected.Tag;
            }
        }
        private static bool SameSource(Job left, Job right)
        {
            string key = left.SourceId ?? left.Path;
            return left == right || left.Id == right.Id || (!String.IsNullOrEmpty(key) &&
                String.Equals(key, right.SourceId ?? right.Path, StringComparison.OrdinalIgnoreCase));
        }

        private Job[] TextVersions(Job job)
        {
            return job == null ? new Job[0] : history.Where(result => result.NoSpeech != true &&
                SameSource(result, job) && File.Exists(TextPath(result))).ToArray();
        }

        private void RefreshResult(Job job)
        {
            Job latest = history.FirstOrDefault(result => SameSource(result, job));
            job.Transcripts = TextVersions(job);
            if (job.AudioRemoved) job.Label = "Аудио удалено";
            else if (latest != null) job.Label = latest.NoSpeech == true ? "Речь не распознана." : null;
            else if (job.IsSavedRecording || !queue.Any(pending => SameSource(pending, job))) job.Label = null;
        }

        private static string AudioKey(Job job) { return job.SourceId ?? job.Path ?? ""; }

        private void LoadLibrarySettings()
        {
            try
            {
                if (!File.Exists(librarySettingsPath)) return;
                var stored = json.Deserialize<LibrarySettings>(File.ReadAllText(librarySettingsPath, Utf8));
                if (stored == null || stored.Numbers == null || stored.RemovedAudio == null ||
                    stored.Numbers.Values.Any(number => number < 1 || number == Int32.MaxValue) ||
                    stored.Numbers.Values.Distinct().Count() != stored.Numbers.Count)
                    throw new InvalidDataException("Invalid recording-library.json.");
                foreach (var pair in stored.Numbers) recordingNumbers.Add(pair.Key, pair.Value);
                removedAudio.UnionWith(stored.RemovedAudio);
                nextRecordingNumber = recordingNumbers.Values.DefaultIfEmpty(0).Max() + 1;
            }
            catch (Exception error)
            {
                librarySettingsReadable = false;
                ReportLibraryFailure(error);
            }
        }

        private void WriteLibrarySettings()
        {
            if (!librarySettingsReadable) throw new InvalidDataException("recording-library.json could not be loaded.");
            Store.Write(librarySettingsPath, Utf8.GetBytes(json.Serialize(
                new LibrarySettings { Numbers = recordingNumbers, RemovedAudio = removedAudio.ToArray() })));
        }

        private void ReportLibraryFailure(Exception error)
        {
            SetFailure(Diagnostic.FileOperation("RECORDING-LIBRARY", "Не удалось сохранить состояние списка записей.", error,
                "Проверьте доступ к папке %LOCALAPPDATA%\\Govori.").Message);
        }

        private void AssignRecordingNumbers(IEnumerable<Job> jobs)
        {
            bool changed = false;
            foreach (Job job in jobs.Where(item => item.FromMicrophone && item.RecordedAt.HasValue)
                .OrderBy(item => item.RecordedAt).ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
            {
                string key = AudioKey(job);
                int number;
                if (!recordingNumbers.TryGetValue(key, out number))
                {
                    number = nextRecordingNumber++;
                    recordingNumbers.Add(key, number);
                    changed = true;
                }
                job.RecordingNumber = number;
            }
            if (!changed) return;
            try { WriteLibrarySettings(); }
            catch (Exception error) { ReportLibraryFailure(error); }
        }

        private void SetAudioRemoved(Job job, bool removed)
        {
            string key = AudioKey(job);
            bool changed = removed ? removedAudio.Add(key) : removedAudio.Remove(key);
            if (!changed) return;
            try { WriteLibrarySettings(); }
            catch
            {
                if (removed) removedAudio.Remove(key);
                else removedAudio.Add(key);
                throw;
            }
        }

        private string TextPath(Job job) { return Path.Combine(historyPath, job.Id + ".txt"); }
        private string RecordPath(Job job) { return Path.Combine(historyPath, job.Id + ".json"); }
        private string QueuedJobPath(Job job) { return Path.Combine(queuePath, job.Id + ".json"); }
        private static Brush MakeBrush(string hex) { return (Brush)new BrushConverter().ConvertFromString(hex); }
        private void RefreshLanguageMenu()
        {
            var button = Get<Button>("UiLanguageButton");
            button.Content = UiLanguage.Current.ToUpperInvariant() + " ▾";
            foreach (MenuItem item in button.ContextMenu.Items)
                item.IsChecked = (string)item.Tag == UiLanguage.Current;
        }

        private void ChangeInterfaceLanguage(string language)
        {
            if (language != UiLanguage.Current)
            {
                UiLanguage.Select(language);
                UiLanguage.Apply(Window);
                foreach (Job job in items) job.LanguageChanged();
                foreach (CloudModel model in models) model.LanguageChanged();
                Refresh();
                RefreshGpuButton();
                SetHero(hero);
                SetProgressName(progressName);
                RefreshFooter();
                try { Store.Write(languagePath, Utf8.GetBytes(language)); }
                catch (Exception error)
                {
                    ShowDiagnostic(new Diagnostic("UI-LANGUAGE-SAVE", "Выбранный язык действует до закрытия приложения. Не удалось сохранить настройку Windows.", Diagnostic.Details(error)).Message);
                }
            }
            RefreshLanguageMenu();
        }

        private void SetStatus(string format, params object[] args) { SetStatus(new UiMessage(format, args)); }

        private void SetStatus(UiMessage message)
        {
            footer = message;
            statusDiagnostic = null;
            RefreshFooter();
        }

        private void SetFailure(string message)
        {
            statusDiagnostic = message;
            RefreshFooter();
        }

        private void RefreshFooter()
        {
            string display = statusDiagnostic == null ? footer.ToString() :
                Diagnostic.Display(Diagnostic.Summary(statusDiagnostic)).Replace('\n', ' ');
            Get<TextBlock>("FooterStatus").Text = display;
            Get<TextBlock>("FooterStatus").ToolTip = display;
            Get<Button>("StatusError").Visibility = statusDiagnostic == null ? Visibility.Collapsed : Visibility.Visible;
        }

        private void SetHero(string state)
        {
            hero = state;
            Get<TextBlock>("HeroStatus").Text = UiLanguage.Text(state);
        }

        private void SetProgressName(string name)
        {
            progressName = name;
            AutomationProperties.SetName(Get<ProgressBar>("Progress"), UiLanguage.Text(name));
        }

        private void Warn(string message) { MessageBox.Show(Window, UiLanguage.Text(message), UiLanguage.AppName, MessageBoxButton.OK, MessageBoxImage.Information); }

        private void ShowDiagnostic(string message, Window owner = null)
        {
            if (String.IsNullOrWhiteSpace(message)) return;
            string display = Diagnostic.Display(message);
            var panel = new DockPanel { Margin = new Thickness(16) };
            Window dialog = Dialog(UiLanguage.Text("Диагностика · ГОВОРИ!"), 635, 300, panel);
            if (owner != null) dialog.Owner = owner;
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
            DockPanel.SetDock(actions, Dock.Bottom);
            panel.Children.Add(actions);
            Button copy = null;
            copy = DialogButton("Копировать диагностику", () =>
            {
                try { Clipboard.SetText(display); copy.Content = UiLanguage.Text("Скопировано"); }
                catch (System.Runtime.InteropServices.ExternalException)
                {
                    MessageBox.Show(dialog, UiLanguage.Text("Буфер обмена занят. Повторите копирование."), UiLanguage.AppName);
                }
            }, Lime);
            actions.Children.Add(copy);
            Button close = DialogButton("Закрыть", dialog.Close);
            close.IsCancel = true;
            actions.Children.Add(close);
            panel.Children.Add(new TextBox { Text = display, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(9) });
            dialog.ShowDialog();
        }

        private void ShowFileFailure(string code, string action, Exception error, string advice, Window owner = null)
        { ShowDiagnostic(Diagnostic.FileOperation(code, action, error, advice).Message, owner); }

        private void RefreshMode()
        {
            bool gigaam = !IsApi && LocalModel == "gigaam";
            Get<ComboBox>("ApiModels").Visibility = IsApi ? Visibility.Visible : Visibility.Collapsed;
            Get<ComboBox>("LocalModels").Visibility = IsApi ? Visibility.Collapsed : Visibility.Visible;
            Get<Button>("GpuSetup").Visibility = IsApi || gigaam ? Visibility.Collapsed : Visibility.Visible;
            Get<ComboBox>("Language").Visibility = gigaam ? Visibility.Collapsed : Visibility.Visible;
            Get<TextBlock>("GigaAmLanguage").Visibility = gigaam ? Visibility.Visible : Visibility.Collapsed;
            if (microphone == null && !IsApi) SetStatus("Временное аудио хранится только в памяти");
            else if (microphone == null && cloudDiagnostic != null) SetFailure(cloudDiagnostic);
            else if (microphone == null && cloudStatus != null) SetStatus(cloudStatus);
            Refresh();
        }

        private void Refresh()
        {
            bool running = stop != null;
            Job selected = Selected;
            Get<TextBlock>("LibraryTitle").Text = UiLanguage.Format("Записи  {0}", items.Count);
            Get<StackPanel>("EmptyState").Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Get<TextBlock>("EmptyTitle").Text = UiLanguage.Text("ЗАПИСЕЙ НЕТ");
            Get<TextBlock>("EmptyDetail").Text = UiLanguage.Text("Добавьте файл или запишите звук");
            Get<ListBox>("JobsList").Tag = !running;
            Get<Button>("ErrorButton").Visibility = selected != null && selected.Error != null ? Visibility.Visible : Visibility.Collapsed;
            Get<Button>("RunButton").IsEnabled = running ? !stop.IsCancellationRequested :
                microphone == null && updateDownload == null && (selected == null || !selected.AudioRemoved);
            Get<Button>("RunButton").Content = UiLanguage.Text(running ? "■  Остановить" :
                selected == null && queue.Count > 1 ? "▶  Распознать очередь" : "▶  Распознать");
            Get<Button>("RunButton").Background = running ? Pink : Lime;
            Get<Button>("SettingsButton").IsEnabled = !running && !cloudBusy;
            Get<Button>("GpuSetup").IsEnabled = !running;
            Get<RadioButton>("ApiMode").IsEnabled = !running;
            Get<RadioButton>("GpuMode").IsEnabled = !running;
            Get<ComboBox>("Language").IsEnabled = !running;
            Get<ComboBox>("LocalModels").IsEnabled = !running;
            Get<ComboBox>("ApiModels").IsEnabled = !running && !cloudBusy && models.Length > 0;
            Get<ProgressBar>("Progress").Visibility = running ? Visibility.Visible : Visibility.Collapsed;
            RefreshRecordingPanel();
            RefreshPlaybackPanel();
            RefreshUpdateButton();
        }

        private static OpenFileDialog FilePicker()
        {
            return new OpenFileDialog {
                Filter = UiLanguage.Text("Аудио и видео") + "|*.wav;*.mp3;*.m4a;*.mp4;*.mov;*.mkv;*.aac;*.webm;*.ogg;*.opus;*.flac;*.wma;*.avi;*.m4v;*.ts;*.aiff;*.m4b|" +
                    UiLanguage.Text("Все файлы") + "|*.*" };
        }

        private void PickFiles()
        {
            var dialog = FilePicker();
            dialog.Multiselect = true;
            try { if (dialog.ShowDialog(Window) == true) AddFiles(dialog.FileNames); }
            catch (Exception error)
            { ShowFileFailure("AUDIO-PICKER", "Не удалось выбрать исходный файл.", error, "Попробуйте добавить локальный файл через перетаскивание."); }
        }

        private void OnDrag(object sender, DragEventArgs e)
        {
            if (stop == null && microphone == null) idleMascot.PointAt(e.GetPosition(film));
            bool files = e.Data.GetDataPresent(DataFormats.FileDrop);
            e.Effects = files ? DragDropEffects.Copy : DragDropEffects.None;
            BrushDrop(files);
            e.Handled = true;
        }

        private void OnDrop(object sender, DragEventArgs e)
        {
            BrushDrop(false);
            if (e.Data.GetDataPresent(DataFormats.FileDrop)) AddFiles(e.Data.GetData(DataFormats.FileDrop) as string[]);
            else if (stop == null) SetStatus("Перетащите аудио или видео из Проводника Windows.");
            e.Handled = true;
        }

        private void BrushDrop(bool hover) { Get<Grid>("DropBox").Background = hover ? Lime : DropPaper; }

        private void AddFiles(string[] files)
        {
            if (files == null || files.Length == 0) return;
            int count = 0;
            int unavailable = 0;
            bool saveFailed = false;
            foreach (string path in files)
            {
                if (!File.Exists(path)) { unavailable++; continue; }
                string full = Path.GetFullPath(path);
                Job existing = items.FirstOrDefault(j => String.Equals(j.Path, full, StringComparison.OrdinalIgnoreCase));
                if (existing != null && !existing.AudioRemoved) continue;
                if (removedAudio.Contains(existing == null ? full : AudioKey(existing)))
                {
                    try { SetAudioRemoved(existing ?? NewJob(full), false); }
                    catch (Exception error) { ReportLibraryFailure(error); saveFailed = true; continue; }
                }
                if (existing != null)
                {
                    existing.AudioRemoved = false;
                    existing.MediaChanged();
                    RefreshResult(existing);
                    count++;
                    continue;
                }
                Job job = NewJob(full);
                job.FromMicrophone = full.StartsWith(recordingsPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                if (Enqueue(job))
                {
                    items.Insert(0, job);
                    count++;
                }
                else saveFailed = true;
            }
            if (count > 0 && stop == null) Get<ListBox>("JobsList").SelectedItem = null;
            if (stop == null && !saveFailed)
            {
                if (unavailable > 0)
                    SetFailure(new Diagnostic("AUDIO-ADD", "Часть файлов недоступна. Проверьте, что выбрали аудио или видео и файлы скачаны на компьютер.",
                        "Added: " + count + " · Unavailable: " + unavailable).Message);
                else if (count == 0) SetStatus("Эти файлы уже есть в списке");
                else SetStatus("Добавлено файлов: {0}", count);
            }
            Refresh();
        }

        private static Job NewJob(string path)
        { return new Job { Id = Guid.NewGuid().ToString("N"), Path = path, Name = Path.GetFileName(path), Label = "В очереди" }; }

        private bool Enqueue(Job job)
        {
            try
            {
                var record = new Job { Id = job.Id, Path = job.Path, SourceId = job.SourceId, Name = job.Name, FromMicrophone = job.FromMicrophone };
                Store.Write(QueuedJobPath(job), Utf8.GetBytes(json.Serialize(record)));
                queue.Add(job);
                return true;
            }
            catch (Exception error)
            {
                SetFailure(Diagnostic.FileOperation("QUEUE-WRITE", "Не удалось сохранить пункт очереди.", error,
                    "Проверьте доступ к папке %LOCALAPPDATA%\\Govori\\queue.").Message);
                return false;
            }
        }

        private void LoadQueue()
        {
            try
            {
                if (!Directory.Exists(queuePath)) return;
                foreach (string file in Directory.EnumerateFiles(queuePath, "*.json").OrderBy(File.GetCreationTimeUtc))
                {
                    string id = Path.GetFileNameWithoutExtension(file);
                    Guid parsed;
                    if (!Guid.TryParseExact(id, "N", out parsed) || history.Any(job => job.Id == id)) continue;
                    try
                    {
                        Job job = json.Deserialize<Job>(File.ReadAllText(file, Utf8));
                        if (job == null || job.Id != id || String.IsNullOrEmpty(job.Name) || !Path.IsPathRooted(job.Path))
                            throw new InvalidDataException("Invalid queue entry · " + Path.GetFileName(file));
                        job.Label = "В очереди";
                        queue.Add(job);
                    }
                    catch (Exception error)
                    {
                        SetFailure(Diagnostic.FileOperation("QUEUE-READ", "Часть очереди не удалось открыть.", error,
                            "Проверьте доступ к папке %LOCALAPPDATA%\\Govori\\queue.").Message);
                    }
                }
            }
            catch (Exception error)
            {
                SetFailure(Diagnostic.FileOperation("QUEUE-READ", "Не удалось открыть очередь.", error,
                    "Проверьте доступ к папке %LOCALAPPDATA%\\Govori\\queue.").Message);
            }
        }

        private string SourceFor(Job job)
        {
            if (File.Exists(job.Path)) return job.Path;
            var dialog = FilePicker();
            dialog.FileName = job.Name;
            dialog.Title = UiLanguage.Text("Укажите исходную запись");
            SetFailure(new Diagnostic("AUDIO-MISSING", "Исходная запись перемещена или недоступна. Укажите, где она находится сейчас.", job.Name).Message);
            try { return dialog.ShowDialog(Window) == true ? dialog.FileName : null; }
            catch (Exception error)
            {
                ShowFileFailure("AUDIO-PICKER", "Не удалось выбрать исходный файл.", error, "Добавьте запись в очередь заново.");
                return null;
            }
        }

        private async Task<GpuInfo> EnsureGpu(bool force = false)
        {
            if (gpuTask != null) return await gpuTask;
            if (gpu != null && !force) return gpu;
            gpuTask = ReadGpu();
            RefreshGpuButton();
            try { gpu = await gpuTask; }
            finally { gpuTask = null; }
            RefreshGpuButton();
            return gpu;
        }

        private void RefreshGpuButton()
        {
            var button = Get<Button>("GpuSetup");
            button.Content = UiLanguage.Text(gpuTask != null ? "Проверка GPU…" : gpu != null && gpu.Ready ? "О видеокарте" : "Настроить GPU");
            button.ToolTip = gpu == null ? null : Diagnostic.Display(gpu.Reason) ?? gpu.Name;
            var whisper = (ComboBoxItem)Get<ComboBox>("LocalModels").Items[0];
            whisper.Content = gpu == null || String.IsNullOrEmpty(gpu.Name) ? "Whisper · GPU" : "Whisper · " + gpu.ButtonLabel;
            whisper.ToolTip = gpu == null ? null : gpu.Name;
        }

        private async Task<GpuInfo> ReadGpu()
        {
            try { return await new Runtime().ProbeGpu(data); }
            catch (OperationCanceledException) { return new GpuInfo(new Diagnostic("GPU-PROBE-TIMEOUT", "Проверка GPU заняла слишком много времени. Нажмите «Проверить снова».").Message); }
            catch (Exception error)
            {
                return new GpuInfo((error as Diagnostic ?? new Diagnostic("GPU-PROBE", "Не удалось проверить видеокарту. Нажмите «Проверить снова».", Diagnostic.Details(error))).Message);
            }
        }

        private void ShowGpu(GpuInfo detected)
        {
            if (closing) return;
            var stack = new StackPanel { Margin = new Thickness(18) };
            Window dialog = Dialog(UiLanguage.Text("Настройка GPU"), 660, 328, stack);
            dialog.ResizeMode = ResizeMode.NoResize;
            var name = new TextBlock { FontWeight = FontWeights.Bold, FontSize = 22, TextWrapping = TextWrapping.Wrap };
            var details = new TextBlock { TextWrapping = TextWrapping.Wrap, MinHeight = 85, Margin = new Thickness(0, 6, 0, 6) };
            stack.Children.Add(name);
            stack.Children.Add(details);
            var links = new WrapPanel { Margin = new Thickness(0, 0, 0, 9) };
            var driver = DialogButton("Драйвер NVIDIA", () => OpenLink("https://www.nvidia.com/en-us/drivers/"));
            var cuda = DialogButton("Скачать CUDA 12", () => OpenLink("https://developer.nvidia.com/cuda-12-9-1-download-archive"), Lime);
            var cudnn = DialogButton("Установить cuDNN 9", () => OpenLink("https://docs.nvidia.com/deeplearning/cudnn/installation/latest/windows.html"), Lime);
            var cards = DialogButton("Совместимые GPU", () => OpenLink("https://developer.nvidia.com/cuda/gpus"));
            foreach (var link in new[] { driver, cuda, cudnn, cards }) links.Children.Add(link);
            stack.Children.Add(links);
            string failure = null;
            var diagnostics = DialogButton("Диагностика", () => ShowDiagnostic(failure, dialog));
            Action<GpuInfo> show = status =>
            {
                name.Text = status.Name ?? "NVIDIA · GPU";
                details.Text = (status.Name == null ? "" : UiLanguage.Format("Compute Capability {0}  ·  Память {1} МБ",
                    status.Capability, status.VideoMemory) + "\n") +
                    (status.Ready ? UiLanguage.Format(status.Cached
                        ? "CUDA и cuDNN загружаются. Модель Whisper {0} уже на диске."
                        : "CUDA и cuDNN загружаются. Модель Whisper {0} скачается при первом нажатии «Распознать».", status.Model)
                        : Diagnostic.Display(status.Reason));
                cuda.Visibility = cudnn.Visibility = status.State == "missing" || status.State == "broken"
                    ? Visibility.Visible : Visibility.Collapsed;
                driver.Visibility = status.Ready ? Visibility.Collapsed : Visibility.Visible;
                failure = status.Failure;
                diagnostics.Visibility = status.Ready ? Visibility.Collapsed : Visibility.Visible;
            };
            show(detected);
            Button recheck = null;
            recheck = DialogButton("Проверить снова", async () =>
            {
                recheck.IsEnabled = false;
                details.Text = UiLanguage.Text("Проверяю драйвер и библиотеки…");
                show(await EnsureGpu(true));
                recheck.IsEnabled = true;
            });
            var tools = new StackPanel { Orientation = Orientation.Horizontal };
            tools.Children.Add(recheck);
            tools.Children.Add(diagnostics);
            stack.Children.Add(tools);
            dialog.ShowDialog();
        }

        private void OpenLink(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (Exception error)
            { ShowDiagnostic(new Diagnostic("APP-BROWSER", "Windows не смогла открыть ссылку. Проверьте браузер по умолчанию или скопируйте адрес.", url + "\n" + Diagnostic.Details(error)).Message); }
        }

        private string DefaultRecordingInputLabel()
        {
            string label = UiLanguage.Text("Устройство по умолчанию Windows");
            return String.IsNullOrEmpty(defaultRecordingInputName) ? label : label + " (" + defaultRecordingInputName + ")";
        }

        private void PopulateRecordingInputs(ContextMenu menu)
        {
            var inputs = MicrophoneRecording.GetInputs(out defaultRecordingInputName);
            menu.Items.Clear();
            AddRecordingInput(menu, null, DefaultRecordingInputLabel());
            menu.Items.Add(new Separator());
            if (inputs.Count == 0)
                menu.Items.Add(new MenuItem { Header = UiLanguage.Text("Устройства записи не найдены"), IsEnabled = false });
            foreach (var group in inputs.GroupBy(input => input.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                int index = 0;
                bool duplicate = group.Count() > 1;
                foreach (RecordingInput input in group)
                    AddRecordingInput(menu, input, duplicate ? input.Name + " (" + (++index) + ")" : input.Name);
            }
            RefreshRecordingPanel();
        }

        private void AddRecordingInput(ContextMenu menu, RecordingInput input, string label)
        {
            var item = new MenuItem { Header = label, IsCheckable = true,
                IsChecked = (input == null ? null : input.Endpoint) == (recordingInput == null ? null : recordingInput.Endpoint) };
            item.Click += (s, e) => { recordingInput = input; RefreshRecordingPanel(); };
            menu.Items.Add(item);
        }

        private void RefreshRecordingPanel()
        {
            bool recording = microphone != null;
            var startButton = Get<Button>("RecordButton");
            var inputButton = Get<Button>("RecordingInputButton");
            Get<StackPanel>("RecordControls").Visibility = recording ? Visibility.Hidden : Visibility.Visible;
            startButton.IsEnabled = stop == null && !recording && updateDownload == null;
            inputButton.IsEnabled = startButton.IsEnabled;
            string inputName = recordingInput == null ? DefaultRecordingInputLabel() : recordingInput.Name;
            string inputHelp = UiLanguage.Format("Устройство записи: {0}", inputName);
            inputButton.ToolTip = inputHelp;
            AutomationProperties.SetName(inputButton, inputHelp);
            Get<Grid>("DropBox").Visibility = recording ? Visibility.Collapsed : Visibility.Visible;
            Get<Border>("RecordingPanel").Visibility = recording ? Visibility.Visible : Visibility.Collapsed;
            Get<Grid>("MascotStatusBar").Background = recording ? RecordingPink : Lime;
            var stopButton = Get<Button>("StopRecordingButton");
            stopButton.IsEnabled = recording && !stoppingRecording;
            var pauseButton = Get<Button>("PauseRecordingButton");
            pauseButton.IsEnabled = stopButton.IsEnabled && (recordClock.IsRunning || recordingPaused);
            pauseButton.Content = UiLanguage.Text(recordingPaused ? "▶  Продолжить" : "Ⅱ  Пауза");
            if (!recording) return;

            string state = stoppingRecording ? "Сохраняю WAV…" : recordingPaused ? "ЗАПИСЬ НА ПАУЗЕ" :
                recordClock.IsRunning ? "ИДЁТ ЗАПИСЬ" : "Подключаю микрофон…";
            Get<TextBlock>("RecordingStatus").Text = UiLanguage.Text(state);
            Get<System.Windows.Shapes.Ellipse>("RecordingDot").Opacity = recordClock.IsRunning ? 1 : .35;
            RefreshRecordingTime();
        }

        private void RefreshRecordingTime()
        {
            TimeSpan elapsed = recordClock.Elapsed;
            Get<TextBlock>("RecordingTime").Text = FormatAudioTime(elapsed, elapsed.TotalHours >= 1);
        }

        private static string FormatAudioTime(TimeSpan time, bool includeHours)
        {
            return includeHours ? (int)time.TotalHours + time.ToString(@"\:mm\:ss") : time.ToString(@"mm\:ss");
        }

        private async Task RecordAudio()
        {
            if (stop != null || updateDownload != null) return;
            if (microphone != null)
            {
                StopRecording();
                return;
            }

            StopRecordingPlayback();
            var session = new MicrophoneRecording(recordingsPath, "REC", recordingInput);
            microphone = session;
            idleMascot.Pause();
            film.SetRecordingFrame(0);
            var live = new Job { Name = UiLanguage.Text("Новая запись"), Label = "Подключаю микрофон…", FromMicrophone = true, IsLiveCapture = true };
            recordingJob = live;
            items.Insert(0, live);
            var list = Get<ListBox>("JobsList");
            list.SelectedItem = live;
            list.ScrollIntoView(live);
            recordClock.Reset();
            Refresh();
            Get<Button>("StopRecordingButton").Focus();
            try
            {
                SetHero("Подключаю микрофон…");
                SetStatus("Подключаю микрофон…");
                if (await session.Started && !stoppingRecording)
                    SetRecordingPaused(false);
                RecordingResult result = await session.Completion;
                Job saved = NewRecording(result.Path);
                SetStatus("Запись сохранена: {0}", Path.GetFileName(result.Path));
                AssignRecordingNumbers(new[] { saved });
                recordings.Insert(0, saved);
                items[items.IndexOf(live)] = saved;
                Get<ListBox>("JobsList").SelectedItem = saved;
                SetHero("ЗАПИСЬ ГОТОВА");
                if (result.Warning != null) SetFailure(result.Warning.Message);
            }
            catch (Exception error)
            {
                items.Remove(live);
                closeAfterRecording = false;
                SetHero("ЕСТЬ ОШИБКА");
                SetFailure((error as Diagnostic ?? Diagnostic.FileOperation("MIC-SAVE", "Не удалось сохранить запись.", error,
                    "Проверьте свободное место и доступ к папке %LOCALAPPDATA%\\Govori\\recordings.")).Message);
            }
            finally
            {
                recordTimer.Stop();
                recordingAnimation.Stop();
                recordClock.Reset();
                microphone = null;
                recordingJob = null;
                recordingPaused = false;
                changingRecordingPause = false;
                stoppingRecording = false;
                bool restoreFocus = Get<Border>("RecordingPanel").IsKeyboardFocusWithin;
                Refresh();
                if (restoreFocus) Get<Button>("RecordButton").Focus();
                if (closeAfterRecording) Window.Close();
                else ResumeIdle();
            }
        }

        private async Task ToggleRecordingPause()
        {
            var session = microphone;
            if (session == null || stoppingRecording || changingRecordingPause || (!recordClock.IsRunning && !recordingPaused)) return;
            changingRecordingPause = true;
            bool applied = await session.TogglePause();
            if (microphone != session) return;
            changingRecordingPause = false;
            if (applied && !stoppingRecording) SetRecordingPaused(!recordingPaused);
        }

        private void SetRecordingPaused(bool paused)
        {
            recordingPaused = paused;
            if (paused)
            {
                recordClock.Stop();
                recordTimer.Stop();
                recordingAnimation.Stop();
            }
            else
            {
                recordClock.Start();
                recordTimer.Start();
                if (SystemParameters.ClientAreaAnimation) recordingAnimation.Start();
            }
            recordingJob.Label = paused ? "На паузе" : "Идёт запись…";
            SetHero(paused ? "ЗАПИСЬ НА ПАУЗЕ" : "ЗАПИСЫВАЮ ЗВУК");
            SetStatus(paused ? "Продолжите запись или остановите её, чтобы сохранить WAV." :
                "Запись с микрофона. Нажмите «Остановить запись», чтобы сохранить WAV.");
            RefreshRecordingPanel();
        }

        private void StopRecording()
        {
            if (microphone == null || stoppingRecording) return;
            stoppingRecording = true;
            recordClock.Stop();
            recordTimer.Stop();
            recordingAnimation.Stop();
            microphone.Stop();
            recordingJob.Label = "Сохраняю WAV…";
            RefreshRecordingPanel();
            SetHero("Сохраняю WAV…");
            SetStatus("Сохраняю WAV…");
        }

        private static Job NewRecording(string path)
        {
            Job job = NewJob(path);
            job.FromMicrophone = true;
            job.IsSavedRecording = true;
            job.RecordedAt = RecordingTimestamp(path);
            job.Label = null;
            return job;
        }

        private static DateTime? RecordingTimestamp(string path)
        {
            if (String.IsNullOrEmpty(path)) return null;
            string name = Path.GetFileNameWithoutExtension(path);
            var compact = System.Text.RegularExpressions.Regex.Match(name, @"^REC (\d{6} \d{6})(?: [0-9a-f]{8})?$");
            DateTime timestamp;
            if (compact.Success && DateTime.TryParseExact(compact.Groups[1].Value, "ddMMyy HHmmss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out timestamp)) return timestamp;
            var match = System.Text.RegularExpressions.Regex.Match(name, @"(\d{4}-\d{2}-\d{2} \d{2}-\d{2}-\d{2}-\d{3})");
            return match.Success && DateTime.TryParseExact(match.Value, "yyyy-MM-dd HH-mm-ss-fff",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out timestamp) ? timestamp :
                File.Exists(path) ? (DateTime?)File.GetLastWriteTime(path) : null;
        }

        private void LoadRecordings()
        {
            if (!Directory.Exists(recordingsPath)) return;
            foreach (string pending in Directory.EnumerateFiles(recordingsPath, "*.wav.pending"))
            {
                Guid id;
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(pending)), "N", out id)) continue;
                try { MicrophoneRecording.Recover(pending, UiLanguage.Text("Восстановленная запись")); }
                catch (Exception error)
                {
                    SetFailure(Diagnostic.FileOperation("MIC-RECOVER", "Не удалось восстановить прерванную запись.", error,
                        "Проверьте доступ к папке %LOCALAPPDATA%\\Govori\\recordings.").Message);
                }
            }
            foreach (string file in Directory.EnumerateFiles(recordingsPath, "*.wav")
                .Where(path => String.Equals(Path.GetExtension(path), ".wav", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(File.GetLastWriteTimeUtc)) recordings.Add(NewRecording(file));
        }

        private void ToggleRecordingPlayback(Job job)
        {
            if (playingRecording == job)
            {
                StopRecordingPlayback();
                return;
            }
            StopRecordingPlayback();

            try
            {
                if (!File.Exists(job.Path)) throw new FileNotFoundException(null, job.Path);
                var player = new MediaPlayer();
                recordingPlayer = player;
                playingRecording = job;
                job.IsPlaying = true;
                job.Player = playbackPanel;
                Get<ListBox>("JobsList").ScrollIntoView(job);
                player.MediaOpened += (s, e) => { if (recordingPlayer == player) RecordingPlaybackOpened(player); };
                player.MediaEnded += (s, e) => { if (recordingPlayer == player) RecordingPlaybackEnded(); };
                player.MediaFailed += (s, e) => { if (recordingPlayer == player) RecordingPlaybackFailed(e.ErrorException); };
                RefreshPlaybackPanel();
                player.Open(new Uri(job.Path, UriKind.Absolute));
                player.Play();
                if (statusDiagnostic != null && Diagnostic.HasCodePrefix(statusDiagnostic, "MIC-PLAY"))
                {
                    statusDiagnostic = null;
                    RefreshFooter();
                }
            }
            catch (Exception error) { RecordingPlaybackFailed(error); }
        }

        private void RecordingPlaybackOpened(MediaPlayer player)
        {
            if (!player.NaturalDuration.HasTimeSpan || player.NaturalDuration.TimeSpan <= TimeSpan.Zero)
            {
                RecordingPlaybackFailed(new InvalidDataException("WAV duration is unavailable."));
                return;
            }
            playbackDuration = player.NaturalDuration.TimeSpan;
            Playback<Slider>("PlaybackTimeline").Maximum = playbackDuration.TotalSeconds;
            RefreshPlaybackPosition();
            RefreshPlaybackPanel();
            playbackTimer.Start();
        }

        private void RecordingPlaybackEnded()
        {
            playingRecording.IsPlaying = false;
            playbackTimer.Stop();
            if (!draggingPlaybackTimeline) SetPlaybackPosition(playbackDuration);
            RefreshPlaybackPanel();
        }

        private void RefreshPlaybackPanel()
        {
            if (playingRecording == null) return;
            var timeline = Playback<Slider>("PlaybackTimeline");
            timeline.IsEnabled = playbackDuration > TimeSpan.Zero;
            var toggle = Playback<Button>("PlaybackToggle");
            toggle.IsEnabled = timeline.IsEnabled;
            toggle.Content = playingRecording.IsPlaying ? "Ⅱ" : "▶";
            string action = UiLanguage.Text(playingRecording.IsPlaying ? "Приостановить воспроизведение" : "Воспроизвести запись");
            toggle.ToolTip = action;
            AutomationProperties.SetName(toggle, action);
            SetPlaybackTimes(TimeSpan.FromSeconds(timeline.Value));
        }

        private void TogglePlaybackPause()
        {
            if (playbackDuration == TimeSpan.Zero) return;
            try
            {
                if (playingRecording.IsPlaying)
                {
                    recordingPlayer.Pause();
                    playingRecording.IsPlaying = false;
                    playbackTimer.Stop();
                    RefreshPlaybackPosition();
                }
                else
                {
                    if (Playback<Slider>("PlaybackTimeline").Value >= playbackDuration.TotalSeconds)
                    {
                        recordingPlayer.Position = TimeSpan.Zero;
                        SetPlaybackPosition(TimeSpan.Zero);
                    }
                    recordingPlayer.Play();
                    playingRecording.IsPlaying = true;
                    playbackTimer.Start();
                }
                RefreshPlaybackPanel();
            }
            catch (Exception error) { RecordingPlaybackFailed(error); }
        }

        private void RefreshPlaybackPosition()
        {
            if (playbackDuration > TimeSpan.Zero && !draggingPlaybackTimeline) SetPlaybackPosition(recordingPlayer.Position);
        }

        private void SetPlaybackPosition(TimeSpan position)
        {
            var timeline = Playback<Slider>("PlaybackTimeline");
            updatingPlaybackTimeline = true;
            try { timeline.Value = position.TotalSeconds; }
            finally { updatingPlaybackTimeline = false; }
            SetPlaybackTimes(TimeSpan.FromSeconds(timeline.Value));
        }

        private void SetPlaybackTimes(TimeSpan position)
        {
            bool longRecording = playbackDuration.TotalHours >= 1;
            string duration = playbackDuration == TimeSpan.Zero ? "—" : FormatAudioTime(playbackDuration, longRecording);
            Playback<TextBlock>("PlaybackTimes").Text = FormatAudioTime(position, longRecording) + " / " + duration;
        }

        private void SeekRecordingPlayback(double seconds)
        {
            if (playbackDuration == TimeSpan.Zero) return;
            try
            {
                var position = TimeSpan.FromSeconds(seconds);
                recordingPlayer.Position = position;
                SetPlaybackTimes(position);
            }
            catch (Exception error) { RecordingPlaybackFailed(error); }
        }

        private void ShowPlaybackPreview(Slider timeline, Point pointer)
        {
            if (!timeline.IsEnabled) return;
            var track = (Track)timeline.Template.FindName("PART_Track", timeline);
            if (track == null) return;
            double seconds = track.ValueFromPoint(timeline.TranslatePoint(pointer, track));
            if (Double.IsNaN(seconds)) return;
            Playback<TextBlock>("PlaybackPreviewTime").Text = FormatAudioTime(TimeSpan.FromSeconds(seconds), playbackDuration.TotalHours >= 1);
            var popup = Playback<Popup>("PlaybackPreview");
            double width = Playback<Border>("PlaybackPreviewBadge").Width;
            popup.HorizontalOffset = Math.Max(0, Math.Min(timeline.ActualWidth - width, pointer.X - width / 2));
            popup.IsOpen = true;
        }

        private void RecordingPlaybackFailed(Exception error)
        {
            StopRecordingPlayback();
            SetFailure(Diagnostic.FileOperation("MIC-PLAY", "Не удалось воспроизвести запись.", error,
                "Проверьте, что WAV доступен, и выберите устройство вывода звука в Windows.").Message);
        }

        private void StopRecordingPlayback()
        {
            if (recordingPlayer == null) return;
            var player = recordingPlayer;
            var job = playingRecording;
            recordingPlayer = null;
            playingRecording = null;
            playbackDuration = TimeSpan.Zero;
            draggingPlaybackTimeline = false;
            playbackTimer.Stop();
            Playback<Popup>("PlaybackPreview").IsOpen = false;
            SetPlaybackPosition(TimeSpan.Zero);
            RefreshPlaybackPanel();
            job.IsPlaying = false;
            job.Player = null;
            player.Close();
        }

        private bool ConfirmDeletion(Window owner, string title, string name, string detail)
        {
            title = UiLanguage.Text(title);
            var panel = new StackPanel();
            var header = new Border { Background = Ink, Padding = new Thickness(16, 10, 16, 10),
                Child = new TextBlock { Text = title, Foreground = Brushes.White, FontSize = 18, FontWeight = FontWeights.Bold } };
            panel.Children.Add(header);
            var body = new StackPanel { Margin = new Thickness(16) };
            panel.Children.Add(body);
            body.Children.Add(new TextBlock { Text = name, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            body.Children.Add(new TextBlock { Text = UiLanguage.Text(detail), TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 5, 0, 14) });
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            body.Children.Add(actions);

            var dialog = Dialog(title, 474, Double.NaN, new Border { Child = panel, BorderBrush = Ink, BorderThickness = new Thickness(2) });
            dialog.Owner = owner;
            dialog.WindowStyle = WindowStyle.None;
            dialog.ResizeMode = ResizeMode.NoResize;
            dialog.SizeToContent = SizeToContent.Height;
            header.MouseLeftButtonDown += (s, e) => dialog.DragMove();
            var cancel = DialogButton("Отмена", () => dialog.DialogResult = false);
            cancel.IsCancel = true;
            cancel.IsDefault = true;
            actions.Children.Add(cancel);
            var remove = DialogButton("Удалить", () => dialog.DialogResult = true, Pink);
            remove.Margin = new Thickness(0);
            actions.Children.Add(remove);
            dialog.Loaded += (s, e) => cancel.Focus();
            return dialog.ShowDialog() == true;
        }

        private void DeleteAudio(Job job)
        {
            string detail = job.IsSavedRecording ? "Файл WAV будет удалён с диска." : "Аудио будет убрано из списка. Исходный файл останется на диске.";
            if (!ConfirmDeletion(Window, "Удалить аудио", job.DisplayName, detail)) return;
            try
            {
                if (playingRecording == job) StopRecordingPlayback();
                SetAudioRemoved(job, true);
                try { if (job.IsSavedRecording) File.Delete(job.Path); }
                catch
                {
                    SetAudioRemoved(job, false);
                    throw;
                }
                recordings.Remove(job);
                job.IsSavedRecording = false;
                job.AudioRemoved = true;
                job.MediaChanged();
                RefreshResult(job);
                if (!job.HasTranscript) items.Remove(job);
                Refresh();
                RemoveQueuedSource(job);
                SetStatus("Аудио удалено");
            }
            catch (Exception error)
            {
                ShowFileFailure("MIC-DELETE", "Не удалось удалить аудио.", error, "Проверьте, не открыт ли WAV в другой программе.");
            }
        }

        private void JobButtonClicked(object sender, RoutedEventArgs e)
        {
            var button = e.OriginalSource as Button;
            Job job = button == null ? null : button.DataContext as Job;
            if (job == null || job.IsLiveCapture) return;
            if (Equals(button.Tag, "PlayRecording") && job.CanPlay)
            {
                e.Handled = true;
                Get<ListBox>("JobsList").SelectedItem = job;
                ToggleRecordingPlayback(job);
                return;
            }
            if (Equals(button.Tag, "OpenTranscript") || Equals(button.Tag, "DeleteTranscript"))
            {
                Job row = items.FirstOrDefault(item => SameSource(item, job));
                if (row == null) return;
                e.Handled = true;
                Get<ListBox>("JobsList").SelectedItem = row;
                if (Equals(button.Tag, "OpenTranscript")) ViewText(job);
                else if (stop == null) DeleteTranscript(row, job, Window);
                return;
            }
            if (!Equals(button.Tag, "TrashJob") || stop != null || job.AudioRemoved) return;
            e.Handled = true;
            DeleteAudio(job);
        }

        private void RemoveQueuedSource(Job source)
        {
            foreach (Job pending in queue.Where(job => SameSource(job, source)).ToArray())
            {
                File.Delete(QueuedJobPath(pending));
                queue.Remove(pending);
            }
        }

        private async Task RunQueue()
        {
            if (microphone != null || updateDownload != null) return;
            if (stop != null)
            {
                stop.Cancel();
                SetStatus("Останавливаю распознавание…");
                Refresh();
                return;
            }
            Job previous = Selected;
            if (previous != null && previous.AudioRemoved) return;
            if (previous == null && queue.Count == 0) PickFiles();
            if (previous == null && queue.Count == 0) return;
            if (IsApi && cloudBusy) { SetStatus("Загружаю модели OpenAI…"); return; }
            string mode = IsApi ? "api" : LocalModel;
            bool gigaam = mode == "gigaam";
            CloudModel model = null;
            string key = null;
            Runtime runtime;
            try
            {
                if (mode == "api")
                {
                    key = OpenAiKey();
                    if (!Cloud.ValidKey(key)) { if (EditKey()) await ReloadModels(true); return; }
                    model = Get<ComboBox>("ApiModels").SelectedItem as CloudModel;
                    if (model == null) { await ReloadModels(true); return; }
                }
                else if (mode == "gpu")
                {
                    // A live check catches freshly installed libraries and driver changes.
                    var detected = await EnsureGpu();
                    if (stop != null || closing || updateDownload != null || IsApi || LocalModel != mode) return;
                    if (!detected.Ready) { ShowGpu(detected); return; }
                }
                runtime = new Runtime();
            }
            catch (Exception error)
            {
                string message = (error as Diagnostic ?? new Diagnostic("JOB-PREPARE", "Не удалось подготовить распознавание. Проверьте настройки выбранного режима и повторите запуск.", Diagnostic.Details(error))).Message;
                SetFailure(message);
                ShowDiagnostic(message);
                return;
            }
            if (microphone != null) return;

            Job[] batch = previous == null ? items.Where(item => !item.AudioRemoved && queue.Any(pending => SameSource(pending, item))).ToArray()
                : new[] { previous };
            string language = Convert.ToString(((ComboBoxItem)Get<ComboBox>("Language").SelectedItem).Tag);
            var progress = Get<ProgressBar>("Progress");
            var failures = new List<Job>();
            Job last = null;
            bool lastNoSpeech = false;
            stop = new CancellationTokenSource();
            SetHero("РАСПОЗНАЮ РЕЧЬ");
            SetProgressName("Ход распознавания");
            idleMascot.Pause();
            if (SystemParameters.ClientAreaAnimation)
            {
                ShowFilmFrame(0);
                UpdateWave(0);
                transcriptionFrame = 0;
                motionTime.Restart();
                UpdateTranscriptionRendering();
            }
            Refresh();
            try
            {
                foreach (Job job in batch)
                {
                    if (stop.IsCancellationRequested || closing) break;
                    string source = SourceFor(job);
                    if (String.IsNullOrEmpty(source)) continue;
                    job.Error = null;
                    job.Label = "Распознаю…";
                    Get<ListBox>("JobsList").SelectedItem = job;
                    SetStatus("{0}  ·  Подготовка…", job.DisplayName);
                    progress.IsIndeterminate = true;
                    progress.Value = 0;
                    decimal seconds = 0;
                    string engineModel = null;
                    Refresh();
                    try
                    {
                        string transcript = await runtime.Transcribe(source, mode, language, key, model == null ? null : model.Id, data,
                            message =>
                            {
                                switch (Convert.ToString(message["kind"]))
                                {
                                    case "stage":
                                        string activity = Convert.ToString(message["activity"]);
                                        if (activity == "download")
                                        {
                                            if (!gigaam) gpu = null;
                                            job.Label = gigaam ? "Скачиваю GigaAM v4…" : "Скачиваю Whisper…";
                                            SetStatus("{0}  ·  {1}", job.DisplayName, gigaam
                                                ? new UiMessage("Скачиваю GigaAM v4…")
                                                : new UiMessage("Скачиваю Whisper {0}…", message["model"]));
                                        }
                                        else if (activity == "load")
                                            SetStatus("{0}  ·  {1}", job.Name, gigaam
                                                ? new UiMessage("Открываю GigaAM v4 на CPU…")
                                                : new UiMessage("Открываю Whisper {0} на GPU…", message["model"]));
                                        else if (activity == "chunk")
                                            SetStatus("{0}  ·  {1}", job.Name, new UiMessage("Часть {0} · {1} – {2}", message["index"], message["start"], message["end"]));
                                        SetHero(activity == "download" ? (gigaam ? "СКАЧИВАЮ GIGAAM V4" : "СКАЧИВАЮ WHISPER") : "РАСПОЗНАЮ РЕЧЬ");
                                        SetProgressName(activity == "download" ? (gigaam ? "Загрузка GigaAM v4" : "Загрузка Whisper") : "Ход распознавания");
                                        progress.IsIndeterminate = true;
                                        break;
                                    case "download":
                                        long received = Convert.ToInt64(message["received"]);
                                        long total = Convert.ToInt64(message["total"]);
                                        if (total > 0)
                                        {
                                            int downloaded = (int)Math.Min(100, received * 100.0 / total);
                                            progress.IsIndeterminate = false;
                                            progress.Value = downloaded;
                                            job.Label = (gigaam ? "GigaAM v4" : "Whisper") + " · " + downloaded + "%";
                                            SetStatus(gigaam ? "GigaAM v4  ·  {0} из {1}" : "Whisper  ·  {0} из {1}", ModelSize(received), ModelSize(total));
                                        }
                                        break;
                                    case "done":
                                        seconds = Convert.ToDecimal(message["billedSeconds"], CultureInfo.InvariantCulture);
                                        engineModel = Convert.ToString(message["model"]);
                                        break;
                                    case "progress":
                                        int percent = Convert.ToInt32(message["value"]);
                                        progress.IsIndeterminate = percent < 0;
                                        if (percent >= 0) { progress.Value = percent; job.SetLabel("Распознаю · {0}%", percent); }
                                        break;
                                }
                            }, stop.Token);

                        Job pending = queue.FirstOrDefault(item => SameSource(item, job));
                        var result = new Job
                        {
                            Id = pending == null || history.Any(entry => entry.Id == pending.Id) ? Guid.NewGuid().ToString("N") : pending.Id,
                            SourceId = job.SourceId ?? job.Path,
                            Name = job.Name, Path = source, FromMicrophone = job.FromMicrophone,
                            Model = model != null ? model.Id : (gigaam ? engineModel + " · CPU" : "Whisper " + engineModel + " · GPU"),
                            Cost = model == null ? (decimal?)null : seconds * model.PerMinute / 60
                        };
                        try { SaveResult(result, transcript); }
                        catch (Exception error)
                        {
                            throw Diagnostic.FileOperation("HISTORY-WRITE", "Речь распознана, но сохранить результат не удалось.", error,
                                "Проверьте свободное место и доступ к папке %LOCALAPPDATA%\\Govori\\history перед повторным запуском.");
                        }
                        history.Insert(0, result);
                        job.SourceId = result.SourceId;
                        job.Path = source;
                        job.Model = result.Model;
                        job.Cost = result.Cost;
                        job.MediaChanged();
                        RefreshResult(job);
                        try { RemoveQueuedSource(job); }
                        catch (Exception error)
                        { SetFailure(Diagnostic.FileOperation("QUEUE-DELETE", "Не удалось удалить пункт очереди.", error, "Проверьте доступ к папке %LOCALAPPDATA%\\Govori\\queue.").Message); }
                        last = job;
                        lastNoSpeech = result.NoSpeech == true;
                    }
                    catch (OperationCanceledException) { job.Label = "Остановлено"; break; }
                    catch (Exception error)
                    {
                        job.Error = (error as Diagnostic ?? new Diagnostic("JOB-UNEXPECTED", "Распознавание прервалось. Повторите задание. Если ошибка повторится, скопируйте диагностику для поиска.", Diagnostic.Details(error))).Message;
                        job.Label = "Ошибка";
                        failures.Add(job);
                        if (Diagnostic.HasCodePrefix(job.RawError, "ENGINE-") || Diagnostic.HasCodePrefix(job.RawError, "WHISPER-") ||
                            Diagnostic.HasCodePrefix(job.RawError, "GPU-") || Diagnostic.HasCodePrefix(job.RawError, "GIGAAM-") ||
                            Diagnostic.HasCodePrefix(job.RawError, "HISTORY-") ||
                            (model != null && !Diagnostic.HasCodePrefix(job.RawError, "AUDIO-"))) break;
                    }
                }
            }
            finally
            {
                bool cancelled = stop.IsCancellationRequested;
                stop.Dispose();
                stop = null;
                motionTime.Reset();
                UpdateTranscriptionRendering();
                UpdateWave(null);
                Clean();
                if (!closing)
                {
                    ResumeIdle();
                    if (failures.Count > 0)
                    {
                        Get<ListBox>("JobsList").SelectedItem = failures[0];
                        SetHero("ЕСТЬ ОШИБКА");
                        SetFailure(failures[0].RawError);
                    }
                    else if (cancelled)
                    {
                        SetHero("ОСТАНОВЛЕНО");
                        SetStatus("Остановлено. Задание можно запустить снова.");
                    }
                    else if (last != null)
                    {
                        Get<ListBox>("JobsList").SelectedItem = last;
                        SetHero(lastNoSpeech ? "РЕЧЬ НЕ РАСПОЗНАНА" : "ТЕКСТ ГОТОВ");
                        if (lastNoSpeech)
                        {
                            if (last.Cost.HasValue) SetStatus("Речь не распознана. Оценка {0}", CostLabel(last.Cost.Value));
                            else SetStatus("Речь не распознана.");
                        }
                        else if (last.Cost.HasValue) SetStatus("{0}  ·  оценка {1}", last.Model, CostLabel(last.Cost.Value));
                        else SetStatus("Расшифровка сохранена в записи.");
                    }
                    Refresh();
                }
            }
        }

        private void OnClose(object sender, CancelEventArgs e)
        {
            if (microphone != null)
            {
                if (closeAfterRecording || MessageBox.Show(Window, UiLanguage.Text("Остановить запись, сохранить WAV и закрыть приложение?"),
                    UiLanguage.AppName, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
                if (microphone != null)
                {
                    e.Cancel = true;
                    closeAfterRecording = true;
                    StopRecording();
                    return;
                }
            }
            if (stop != null && MessageBox.Show(Window, UiLanguage.Text("Остановить очередь и закрыть приложение?"), UiLanguage.AppName,
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) { e.Cancel = true; return; }
            closing = true;
            if (updateDownload != null) updateDownload.Cancel();
            UpdateTranscriptionRendering();
            idleMascot.Pause();
            StopRecordingPlayback();
            if (stop != null) stop.Cancel();
        }

        private void ResumeIdle()
        {
            if (Window.WindowState != WindowState.Minimized)
                idleMascot.Resume(Window.IsMouseOver ? (Point?)Mouse.GetPosition(film) : null);
        }

        private void UpdateTranscriptionRendering()
        {
            bool active = motionTime.IsRunning && !closing && Window.WindowState != WindowState.Minimized;
            if (active == renderingTranscription) return;
            renderingTranscription = active;
            if (active) CompositionTarget.Rendering += RenderTranscriptionFrame;
            else CompositionTarget.Rendering -= RenderTranscriptionFrame;
        }

        private void RenderTranscriptionFrame(object sender, EventArgs e)
        {
            if (!film.IsVisible) return;
            int frame = (int)(motionTime.Elapsed.TotalSeconds * CassetteFilm.Fps);
            if (frame == transcriptionFrame) return;

            transcriptionFrame = frame;
            ShowFilmFrame(frame);
            UpdateWave(frame);
        }

        private void UpdateWave(int? frame)
        {
            for (int index = 0; index < bars.Count; index++)
            {
                Rectangle bar = bars[index];
                bar.Height = frame.HasValue ? 4 + (WaveHeights[index] - 3) * Math.Abs(Math.Sin(frame.Value * .61 + index * .75)) : WaveHeights[index];
                Canvas.SetTop(bar, (30 - bar.Height) / 2);
            }
        }

        internal void ShowFilmFrame(int frame)
        {
            var stage = Get<Grid>("MascotStage");
            if (film.IsDescendantOf(stage))
            {
                GeneralTransform toFilm = stage.TransformToDescendant(film);
                if (toFilm != null)
                {
                    Rect bounds = toFilm.TransformBounds(new Rect(stage.RenderSize));
                    film.SetStageEdges(bounds.Left, bounds.Right);
                }
            }
            film.SetFrame(frame);
        }

        private string OpenAiKey()
        { return Cloud.ReadKey(keyPath) ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY"); }

        private async Task ReloadModels(bool forced)
        {
            if (cloudBusy || (!forced && cloudLoaded)) return;
            var selector = Get<ComboBox>("ApiModels");
            var previous = selector.SelectedItem as CloudModel;
            string previousId = previous == null ? resumeModel : previous.Id;
            cloudBusy = true;
            cloudLoaded = false;
            cloudDiagnostic = null;
            models = new CloudModel[0];
            selector.ItemsSource = models;
            Refresh();
            try
            {
                string key = OpenAiKey();
                if (!Cloud.ValidKey(key)) { cloudStatus = new UiMessage("Добавьте ключ в настройках, чтобы загрузить модели OpenAI"); return; }
                if (IsApi) SetStatus("Запрашиваю модели OpenAI…");
                models = await Cloud.Models(key);
                cloudLoaded = true;
                selector.ItemsSource = models;
                if (models.Length > 0)
                    selector.SelectedItem = models.FirstOrDefault(m => m.Id == previousId) ?? models[0];
                if (models.Length == 0)
                    throw new Diagnostic("OPENAI-NO-MODELS", "Проект OpenAI не вернул ни одной поддерживаемой модели для распознавания файлов. Проверьте доступ к транскрипции в настройках проекта.");
                resumeModel = null;
                cloudStatus = new UiMessage("OpenAI подключён  ·  моделей: {0}  ·  аудио отправляется в API при запуске", models.Length);
            }
            catch (Exception error)
            {
                cloudDiagnostic = (error as Diagnostic ?? new Diagnostic("OPENAI-MODELS", "Не удалось загрузить список моделей OpenAI. Попробуйте обновить его в настройках.", Diagnostic.Details(error))).Message;
                cloudLoaded = false;
            }
            finally
            {
                if (IsApi || forced)
                {
                    if (cloudDiagnostic != null) SetFailure(cloudDiagnostic);
                    else SetStatus(cloudStatus);
                }
                cloudBusy = false;
                Refresh();
            }
        }

        private void RefreshUpdateButton()
        {
            var button = Get<Button>("UpdateButton");
            if (button.Visibility != Visibility.Visible) return;
            bool active = stop != null || microphone != null;
            Version version = availableUpdate == null ? null : availableUpdate.Version;
            string versionLabel = version == null ? null : version.ToString(version.Revision == 0 ? 3 : 4);
            string label = updateDownload != null ? UiLanguage.Format("Загрузка · {0}%", updatePercent) :
                checkingUpdate ? UiLanguage.Text("Проверяю…") :
                version == null ? UiLanguage.Text("Обновления") : UiLanguage.Format("↑ Обновить до {0}", versionLabel);
            bool highlight = version != null && updateDownload == null;
            button.Content = label;
            button.ToolTip = active ? UiLanguage.Text("Завершите запись или распознавание перед обновлением.") : label;
            button.Background = highlight ? Lime : Ink;
            if (highlight) button.Foreground = Ink;
            else button.ClearValue(Control.ForegroundProperty);
            button.IsEnabled = !closing && !active && !checkingUpdate && updateDownload == null;
            AutomationProperties.SetName(button, label);
        }

        private async Task CheckUpdate(bool manual)
        {
            if (checkingUpdate || closing) return;
            checkingUpdate = true;
            RefreshUpdateButton();
            try
            {
                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
                    availableUpdate = await Updates.Check(timeout.Token);
                if (manual && !closing && availableUpdate == null) SetStatus("Установлена актуальная версия.");
            }
            catch (Exception error)
            {
                if (manual && !closing)
                    SetFailure(new Diagnostic("UPDATE-CHECK", "Не удалось проверить обновления. Проверьте интернет и доступ к GitHub.", Diagnostic.Details(error)).Message);
            }
            finally
            {
                checkingUpdate = false;
                if (!closing) RefreshUpdateButton();
            }
        }

        private async Task UpdateClicked()
        {
            if (closing || stop != null || microphone != null || updateDownload != null) return;
            if (availableUpdate == null) await CheckUpdate(true);
            if (availableUpdate == null || closing || stop != null || microphone != null || updateDownload != null) return;
            string directory = null;
            bool launched = false;
            using (var cancellation = new CancellationTokenSource())
            {
                updateDownload = cancellation;
                updatePercent = 0;
                Refresh();
                SetStatus("Скачиваю обновление…");
                try
                {
                    directory = Updates.CreateStagingDirectory();
                    var progress = new Progress<int>(percent =>
                    {
                        if (closing || updateDownload != cancellation) return;
                        updatePercent = percent;
                        RefreshUpdateButton();
                    });
                    await Updates.Download(availableUpdate, directory, progress, cancellation.Token);
                    if (closing) return;
                    Updates.StartInstaller(availableUpdate, directory, CaptureUpdateSession());
                    launched = true;
                    Window.Close();
                }
                catch (Exception error)
                {
                    availableUpdate = null;
                    if (!closing)
                        SetFailure(Diagnostic.FileOperation("UPDATE-DOWNLOAD", "Не удалось подготовить обновление.", error,
                            "Проверьте подключение к GitHub и попробуйте ещё раз.").Message);
                }
                finally
                {
                    updateDownload = null;
                    if (!launched) Updates.Cleanup(directory);
                    if (!closing) Refresh();
                }
            }
        }

        private UpdateSession CaptureUpdateSession()
        {
            Job selected = Selected;
            var language = (ComboBoxItem)Get<ComboBox>("Language").SelectedItem;
            var model = Get<ComboBox>("ApiModels").SelectedItem as CloudModel;
            return new UpdateSession
            {
                Source = selected == null ? null : selected.SourceId ?? selected.Path,
                Language = (string)language.Tag,
                Model = model == null ? null : model.Id,
                LocalModel = LocalModel,
                Api = IsApi,
                Maximized = Window.WindowState == WindowState.Maximized
            };
        }

        private void RestoreUpdateSession(UpdateSession session)
        {
            var localModels = Get<ComboBox>("LocalModels");
            var localModel = localModels.Items.OfType<ComboBoxItem>().FirstOrDefault(item => (string)item.Tag == session.LocalModel);
            if (localModel != null) localModels.SelectedItem = localModel;
            var languages = Get<ComboBox>("Language");
            var language = languages.Items.OfType<ComboBoxItem>().FirstOrDefault(item => (string)item.Tag == session.Language);
            if (language != null) languages.SelectedItem = language;
            var selected = session.Source == null ? null : items.FirstOrDefault(job =>
                String.Equals(job.SourceId ?? job.Path, session.Source, StringComparison.OrdinalIgnoreCase));
            if (selected != null)
            {
                var list = Get<ListBox>("JobsList");
                list.SelectedItem = selected;
                list.ScrollIntoView(selected);
            }
            if (session.Maximized) Window.WindowState = WindowState.Maximized;
            if (session.Api)
            {
                resumeModel = session.Model;
                Get<RadioButton>("ApiMode").IsChecked = true;
            }
        }

        private Window Dialog(string title, double width, double height, FrameworkElement content)
        {
            return new Window { Owner = Window, Title = title, Icon = Window.Icon, Width = width, Height = height,
                Background = MakeBrush("#FFF9EC"), FontFamily = Window.FontFamily, FontSize = 14, Foreground = Ink,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false, Content = content };
        }

        private Button DialogButton(string label, Action action, Brush background = null)
        {
            var button = new Button { Content = UiLanguage.Text(label), Style = (Style)Window.Resources["Button"], Margin = new Thickness(0, 0, 6, 0) };
            if (background != null) button.Background = background;
            button.Click += (s, e) => action();
            return button;
        }

        private bool EditKey()
        {
            var stack = new StackPanel { Margin = new Thickness(17) };
            Window dialog = Dialog(UiLanguage.Text("OpenAI · подключение"), 605, 244, stack);
            dialog.ResizeMode = ResizeMode.NoResize;
            bool saved = File.Exists(keyPath);
            stack.Children.Add(new TextBlock { Text = UiLanguage.Text("Ключ OpenAI"), FontWeight = FontWeights.Bold, FontSize = 22 });
            stack.Children.Add(new TextBlock { Text = UiLanguage.Text(saved ? "Ключ сохранён в защищённом хранилище Windows." : "Вставьте ключ проекта OpenAI."), Margin = new Thickness(0, 4, 0, 7) });
            var entry = new PasswordBox { Height = 33, VerticalContentAlignment = VerticalAlignment.Center, Padding = new Thickness(7, 0, 7, 0) };
            AutomationProperties.SetName(entry, UiLanguage.Text("Секретный ключ OpenAI"));
            stack.Children.Add(entry);
            var status = new TextBlock { Height = 24, Foreground = MakeBrush("#802B53"), Margin = new Thickness(0, 4, 0, 0) };
            stack.Children.Add(status);
            var actions = new StackPanel { Orientation = Orientation.Horizontal };
            stack.Children.Add(actions);
            var save = DialogButton("Сохранить и подключить", () =>
            {
                string key = entry.Password.Trim();
                if (!Cloud.ValidKey(key)) { status.Text = UiLanguage.Text("Проверьте формат ключа OpenAI."); return; }
                try { Cloud.SaveKey(keyPath, key); cloudLoaded = false; dialog.DialogResult = true; }
                catch (System.Security.Cryptography.CryptographicException error)
                {
                    ShowDiagnostic(new Diagnostic("OPENAI-KEY-STORE", "Windows не смогла защитить ключ OpenAI. Войдите в обычную учётную запись Windows и попробуйте снова.", Diagnostic.Details(error)).Message, dialog);
                }
                catch (Exception error)
                { ShowFileFailure("OPENAI-KEY-STORE", "Не удалось сохранить ключ OpenAI.", error, "Проверьте доступ к папке %LOCALAPPDATA%\\Govori.", dialog); }
            }, Lime);
            save.IsDefault = true;
            actions.Children.Add(save);
            var reload = DialogButton("Обновить модели", () => { cloudLoaded = false; dialog.DialogResult = true; });
            reload.IsEnabled = saved || Cloud.ValidKey(Environment.GetEnvironmentVariable("OPENAI_API_KEY"));
            actions.Children.Add(reload);
            var remove = DialogButton("Забыть ключ", () =>
            {
                try { File.Delete(keyPath); cloudLoaded = false; dialog.DialogResult = true; }
                catch (Exception error)
                { ShowFileFailure("OPENAI-KEY-DELETE", "Не удалось удалить сохранённый ключ OpenAI.", error, "Проверьте доступ к папке %LOCALAPPDATA%\\Govori.", dialog); }
            }, Pink);
            remove.IsEnabled = saved;
            actions.Children.Add(remove);
            dialog.Loaded += (s, e) => entry.Focus();
            bool changed = dialog.ShowDialog() == true;
            entry.Clear();
            return changed;
        }

        private void LoadHistory()
        {
            if (!Directory.Exists(historyPath)) return;
            int skipped = 0;
            string detail = null;
            foreach (string file in Directory.EnumerateFiles(historyPath, "*.json").OrderByDescending(File.GetLastWriteTimeUtc))
            {
                Guid parsed;
                string id = Path.GetFileNameWithoutExtension(file);
                if (!Guid.TryParseExact(id, "N", out parsed)) continue;
                try
                {
                    var record = json.Deserialize<Job>(File.ReadAllText(file, Utf8));
                    if (record == null || record.Id != id || String.IsNullOrEmpty(record.Name))
                        throw new InvalidDataException("Invalid history entry · " + Path.GetFileName(file));
                    string text = TextPath(record);
                    if (!record.NoSpeech.HasValue && File.Exists(text) && new FileInfo(text).Length <= 96)
                    {
                        string content = File.ReadAllText(text, Utf8).Trim();
                        record.NoSpeech = content.Length == 0 || content == "Речь не распознана.";
                    }
                    history.Add(record);
                }
                catch (Exception error)
                {
                    if (!(error is ArgumentException) && !(error is InvalidOperationException) &&
                        !(error is IOException) && !(error is UnauthorizedAccessException)) throw;
                    skipped++;
                    if (detail == null) detail = Diagnostic.Details(error);
                }
            }
            if (skipped > 0)
                SetFailure(new Diagnostic("HISTORY-PARTIAL", "Часть истории не открылась. Остальные задания доступны. Проверьте доступ к папке %LOCALAPPDATA%\\Govori\\history.",
                    "Skipped: " + skipped + "\n" + detail).Message);
        }

        private void SaveResult(Job job, string result)
        {
            job.NoSpeech = String.IsNullOrWhiteSpace(result);
            var record = new Job { Id = job.Id, Name = job.Name, Path = job.Path, SourceId = job.SourceId, Model = job.Model, Cost = job.Cost,
                NoSpeech = job.NoSpeech,
                FromMicrophone = job.FromMicrophone };
            string path = TextPath(job);
            if (job.NoSpeech != true) Store.Write(path, Utf8.GetBytes(result));
            try { Store.Write(RecordPath(job), Utf8.GetBytes(json.Serialize(record))); }
            catch
            {
                try { File.Delete(path); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                throw;
            }
        }

        internal static string CostLabel(decimal value)
        { return value > 0 && value < 0.0001m ? "< $0.0001" : "$" + value.ToString("0.0000", CultureInfo.InvariantCulture); }

        private static UiMessage ModelSize(long bytes)
        { return new UiMessage("{0:0.0} МБ", bytes / (1024.0 * 1024.0)); }

        private void Clean()
        {
            try
            {
                if (Directory.Exists(historyPath))
                {
                    foreach (string file in Directory.EnumerateFiles(historyPath, "*.pending"))
                    {
                        string name = Path.GetFileNameWithoutExtension(file);
                        Guid id;
                        if ((name.EndsWith(".txt") || name.EndsWith(".json")) && Guid.TryParseExact(Path.GetFileNameWithoutExtension(name), "N", out id))
                            File.Delete(file);
                    }
                    foreach (string file in Directory.EnumerateFiles(historyPath, "*.txt"))
                    {
                        Guid id;
                        if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "N", out id) && !File.Exists(Path.ChangeExtension(file, ".json")))
                            File.Delete(file);
                    }
                }
                if (Directory.Exists(queuePath))
                {
                    foreach (string pending in Directory.EnumerateFiles(queuePath, "*.json.pending"))
                    {
                        Guid id;
                        if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(pending)), "N", out id))
                            File.Delete(pending);
                    }
                    foreach (Job job in history)
                    {
                        string queued = QueuedJobPath(job);
                        if (File.Exists(queued)) File.Delete(queued);
                    }
                }
                if (File.Exists(keyPath + ".pending")) File.Delete(keyPath + ".pending");
            }
            catch (Exception error)
            {
                if (!(error is IOException) && !(error is UnauthorizedAccessException)) throw;
                SetFailure(Diagnostic.FileOperation("STORAGE-CLEAN", "Не удалось очистить временные файлы.", error,
                    "Проверьте доступ к папке %LOCALAPPDATA%\\Govori.").Message);
            }
        }

        private void ViewText(Job selectedVersion)
        {
            Job row = Selected;
            Job[] versions = TextVersions(row);
            if (versions.Length == 0) return;
            try
            {
                var panel = new DockPanel { Margin = new Thickness(14) };
                Window dialog = Dialog(row.DisplayName, 790, 570, panel);
                var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 9) };
                DockPanel.SetDock(actions, Dock.Top);
                panel.Children.Add(actions);
                int index = Math.Max(0, Array.IndexOf(versions, selectedVersion));
                var output = new TextBox { Text = ReadTranscript(versions[index]), IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new FontFamily("Consolas"), Padding = new Thickness(10) };
                actions.Children.Add(DialogButton("Копировать", () =>
                { try { Clipboard.SetText(output.Text); } catch (System.Runtime.InteropServices.ExternalException) { Warn("Буфер обмена занят. Повторите копирование."); } }, Lime));
                actions.Children.Add(DialogButton("Сохранить TXT", () => SaveText(dialog, versions[index])));
                actions.Children.Add(DialogButton("Удалить текст", () =>
                { if (DeleteTranscript(row, versions[index], dialog)) dialog.Close(); }));
                var choices = new ComboBox { MaxWidth = 290, VerticalAlignment = VerticalAlignment.Center };
                for (int i = 0; i < versions.Length; i++)
                {
                    Job version = versions[i];
                    string model = version.Model + (version.Cost.HasValue ? " · ≈ " + CostLabel(version.Cost.Value) : "");
                    choices.Items.Add(versions.Length > 1 ? (versions.Length - i) + " · " + model : model);
                }
                choices.SelectedIndex = index;
                choices.SelectionChanged += (s, e) =>
                {
                    if (choices.SelectedIndex < 0) return;
                    try { output.Text = ReadTranscript(versions[choices.SelectedIndex]); index = choices.SelectedIndex; }
                    catch (Exception error) { ShowFileFailure("HISTORY-TEXT-READ", "Не удалось открыть текст задания.", error, "Проверьте, сохранился ли TXT в истории. При необходимости распознайте исходник снова.", dialog); }
                };
                actions.Children.Add(choices);
                panel.Children.Add(output);
                dialog.ShowDialog();
            }
            catch (Exception error)
            { ShowFileFailure("HISTORY-TEXT-READ", "Не удалось открыть текст задания.", error, "Проверьте, сохранился ли TXT в истории. При необходимости распознайте исходник снова."); }
        }

        private bool DeleteTranscript(Job row, Job result, Window owner)
        {
            if (!ConfirmDeletion(owner, "Удалить текст", row.DisplayName, "Эта расшифровка будет удалена.")) return false;
            try
            {
                bool retainAudioEntry = !row.AudioRemoved && !row.IsSavedRecording &&
                    !queue.Any(pending => SameSource(pending, row)) &&
                    history.Count(entry => SameSource(entry, row)) == 1;
                File.Delete(TextPath(result));
                if (!retainAudioEntry)
                {
                    File.Delete(RecordPath(result));
                    history.Remove(result);
                }
                RefreshResult(row);
                if (row.AudioRemoved && !row.HasTranscript) items.Remove(row);
                Refresh();
                return true;
            }
            catch (Exception error)
            {
                RefreshResult(row);
                Refresh();
                ShowFileFailure("HISTORY-DELETE", "Не удалось удалить текст.", error, "Проверьте доступ к папке %LOCALAPPDATA%\\Govori\\history.", owner);
                return false;
            }
        }

        private string ReadTranscript(Job job) { return File.ReadAllText(TextPath(job), Utf8); }

        private void SaveText(Window owner = null, Job version = null)
        {
            Job row = Selected;
            Job job = version ?? TextVersions(row).FirstOrDefault();
            if (job == null) return;
            string name = Path.GetFileNameWithoutExtension(row.DisplayName);
            var dialog = new SaveFileDialog { FileName = name + UiLanguage.Text("_текст.txt"),
                Filter = UiLanguage.Text("Текст UTF-8") + "|*.txt", AddExtension = true };
            try
            {
                if (dialog.ShowDialog(owner ?? Window) != true) return;
                string target = Path.GetFullPath(dialog.FileName);
                if (target.StartsWith(historyPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    ShowDiagnostic(new Diagnostic("TXT-EXPORT-LOCATION", "Выберите папку для экспорта вне внутренней истории ГОВОРИ!.").Message, owner);
                    return;
                }
                File.WriteAllText(target, ReadTranscript(job), Utf8);
                SetStatus("Текст сохранён: {0}", target);
            }
            catch (Exception error)
            { ShowFileFailure("TXT-EXPORT", "Не удалось сохранить TXT.", error, "Выберите другую папку или имя файла.", owner); }
        }


    }
}
